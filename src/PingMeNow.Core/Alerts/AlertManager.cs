using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using PingMeNow.Core.Engine;
using PingMeNow.Core.Model;

namespace PingMeNow.Core.Alerts;

/// <summary>
/// Evaluates the alert rules after every measurement cycle, tracks which alerts are active and
/// carries out the actions that do not need a UI (log file, command, webhook, timeline comment).
/// </summary>
public sealed class AlertManager : IDisposable
{
    private const int MaxEvents = 2000;

    private readonly TraceEngine _engine;
    private readonly Func<IReadOnlyList<AlertRule>> _rules;
    private readonly object _gate = new();
    private readonly Dictionary<(Guid Rule, Guid Target), ActiveState> _active = new();
    private readonly List<AlertEvent> _events = new();
    private readonly Dictionary<(Guid Rule, Guid Target), long> _lastRouteEvent = new();
    private readonly Lazy<HttpClient> _http = new(() => new HttpClient { Timeout = TimeSpan.FromSeconds(10) });

    private sealed class ActiveState
    {
        public DateTime SinceUtc;
        public DateTime LastNotifiedUtc;
    }

    public AlertManager(TraceEngine engine, Func<IReadOnlyList<AlertRule>> rules)
    {
        _engine = engine;
        _rules = rules;
        _engine.CycleCompleted += OnCycleCompleted;
        _engine.RouteChanged += OnRouteChanged;
    }

    /// <summary>Raised on a pool thread for every event, after the non-UI actions were started.</summary>
    public event Action<AlertEvent, AlertRule>? Fired;

    private string? _logPath;

    /// <summary>Where alert events are logged. Defaults to alerts.csv in the data folder (resolved on first use).</summary>
    public string LogPath
    {
        get => _logPath ??= Path.Combine(AppInfo.DataDirectory, "alerts.csv");
        set => _logPath = value;
    }
    /// <summary>Set to false to keep alerts out of the log file altogether (demo mode).</summary>
    public bool LogEnabled { get; set; } = true;

    public IReadOnlyList<AlertEvent> Events
    {
        get { lock (_gate) return _events.ToArray(); }
    }

    public int ActiveCount
    {
        get { lock (_gate) return _active.Count; }
    }

    public bool IsActive(Guid targetId)
    {
        lock (_gate)
        {
            foreach (var key in _active.Keys)
                if (key.Target == targetId) return true;
            return false;
        }
    }

    public void ClearEvents()
    {
        lock (_gate) _events.Clear();
    }

    /// <summary>Forgets active alerts for rules or targets that no longer exist, and for devices that are now on the never-ping list.</summary>
    public void Prune()
    {
        var rules = _rules().Where(r => r.Enabled).Select(r => r.Id).ToHashSet();
        var targets = _engine.Targets.Where(t => !t.Excluded).Select(t => t.Id).ToHashSet();
        lock (_gate)
        {
            foreach (var key in _active.Keys.Where(k => !rules.Contains(k.Rule) || !targets.Contains(k.Target)).ToList())
                _active.Remove(key);
        }
    }

    public void Dispose()
    {
        _engine.CycleCompleted -= OnCycleCompleted;
        _engine.RouteChanged -= OnRouteChanged;
        if (_http.IsValueCreated) _http.Value.Dispose();
    }

    // ------------------------------------------------------------------ evaluation

    private void OnCycleCompleted(Target t, long index)
    {
        if (t.Excluded) return; // on the never-ping list: nothing is measured, so nothing is judged
        var rules = _rules();
        if (rules.Count == 0) return;

        foreach (var rule in rules)
        {
            if (!rule.Enabled || rule.Condition == AlertCondition.RouteChanged || !rule.AppliesTo(t.Host)) continue;
            bool? met = Evaluate(rule, t, out string detail);
            if (met is null) continue; // not enough data yet

            AlertEvent? ev = null;
            var key = (rule.Id, t.Id);
            var now = DateTime.UtcNow;
            lock (_gate)
            {
                bool wasActive = _active.TryGetValue(key, out var state);
                if (met.Value && !wasActive)
                {
                    _active[key] = new ActiveState { SinceUtc = now, LastNotifiedUtc = now };
                    if (rule.NotifyOnStart) ev = NewEvent(AlertEventKind.Started, rule, t, detail);
                }
                else if (!met.Value && wasActive)
                {
                    _active.Remove(key);
                    if (rule.NotifyOnEnd)
                        ev = NewEvent(AlertEventKind.Ended, rule, t, $"back to normal after {FormatDuration(now - state!.SinceUtc)}");
                }
                else if (met.Value && wasActive && rule.RepeatMinutes > 0 && now - state!.LastNotifiedUtc >= TimeSpan.FromMinutes(rule.RepeatMinutes))
                {
                    state.LastNotifiedUtc = now;
                    ev = NewEvent(AlertEventKind.Repeated, rule, t, $"{detail} (for {FormatDuration(now - state.SinceUtc)})");
                }
            }
            if (ev is not null) Dispatch(ev, rule, t);
        }
    }

    private void OnRouteChanged(Target t, RouteChange change)
    {
        if (t.Excluded) return;
        foreach (var rule in _rules())
        {
            if (!rule.Enabled || rule.Condition != AlertCondition.RouteChanged || !rule.AppliesTo(t.Host)) continue;
            long now = Environment.TickCount64;
            lock (_gate)
            {
                // Load-balanced paths flip constantly; do not report one target more than once a minute.
                if (_lastRouteEvent.TryGetValue((rule.Id, t.Id), out long last) && now - last < 60_000) continue;
                _lastRouteEvent[(rule.Id, t.Id)] = now;
            }
            var ev = NewEvent(AlertEventKind.RouteChange, rule, t, $"hop {change.Hop} changed from {change.OldAddress} to {change.NewAddress}");
            Dispatch(ev, rule, t);
        }
    }

    /// <summary>Returns whether the rule's condition holds for the target, or null when there is too little data.</summary>
    public static bool? Evaluate(AlertRule rule, Target t, out string detail)
    {
        detail = "";
        int want = rule.Condition == AlertCondition.Down ? rule.Count : rule.Samples;
        Span<float> recent = want <= 256 ? stackalloc float[want] : new float[want];
        int n = 0;
        lock (t.Sync)
        {
            for (long i = t.Final.End - 1; i >= t.Final.First && n < want; i--)
            {
                float v = t.Final.Get(i);
                if (Sample.IsResult(v)) recent[n++] = v; // newest first
            }
        }
        if (n < want) return null;

        int lost = 0, replies = 0;
        double sum = 0, jitterSum = 0, prev = double.NaN;
        int jitterN = 0;
        for (int i = n - 1; i >= 0; i--) // oldest to newest
        {
            float v = recent[i];
            if (float.IsNaN(v)) { lost++; continue; }
            replies++;
            sum += v;
            if (!double.IsNaN(prev)) { jitterSum += Math.Abs(v - prev); jitterN++; }
            prev = v;
        }
        double lossPct = 100.0 * lost / n;
        double avg = replies > 0 ? sum / replies : double.NaN;
        double jitter = jitterN > 0 ? jitterSum / jitterN : 0;

        switch (rule.Condition)
        {
            case AlertCondition.Down:
                detail = $"no reply to the last {n} packets";
                return lost == n;

            case AlertCondition.PacketLossOver:
                detail = $"{lossPct:0.#}% packet loss over the last {n} samples";
                return lossPct >= rule.Threshold;

            case AlertCondition.LatencyOver:
            {
                int over = 0;
                for (int i = 0; i < n; i++)
                    if (float.IsNaN(recent[i]) || recent[i] > rule.Threshold) over++;
                detail = replies > 0
                    ? $"{over} of the last {n} samples over {rule.Threshold:0.#} ms (average {avg:0.#} ms)"
                    : $"{over} of the last {n} samples lost";
                return over >= rule.Count;
            }

            case AlertCondition.JitterOver:
                if (replies < 2) return null;
                detail = $"jitter {jitter:0.#} ms over the last {n} samples";
                return jitter > rule.Threshold;

            case AlertCondition.MosBelow:
            {
                double mos = replies > 0 ? Quality.EstimateMos(avg, jitter, lossPct) : 1.0;
                detail = $"estimated MOS {mos:0.00} over the last {n} samples";
                return mos < rule.Threshold;
            }
        }
        return null;
    }

    private static AlertEvent NewEvent(AlertEventKind kind, AlertRule rule, Target t, string message)
    {
        string address;
        lock (t.Sync) address = t.Address?.ToString() ?? "";
        return new AlertEvent(DateTime.UtcNow, kind, rule.Id, rule.Name, t.Id, t.DisplayName, address, message);
    }

    private static string FormatDuration(TimeSpan d) =>
        d.TotalHours >= 1 ? $"{(int)d.TotalHours} h {d.Minutes} min" : d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes} min {d.Seconds} s" : $"{Math.Max(1, (int)d.TotalSeconds)} s";

    // ------------------------------------------------------------------ actions

    private void Dispatch(AlertEvent ev, AlertRule rule, Target t)
    {
        lock (_gate)
        {
            _events.Add(ev);
            if (_events.Count > MaxEvents) _events.RemoveRange(0, MaxEvents / 10);
        }

        if (rule.AddComment)
        {
            lock (t.Sync)
            {
                t.Comments.Add(new Comment { TimeUtc = ev.TimeUtc, Text = $"{ev.KindText}: {rule.Name} - {ev.Message}" });
                t.Version++;
            }
        }
        if (rule.WriteLog && LogEnabled) WriteLog(ev);
        if (!string.IsNullOrWhiteSpace(rule.RunCommand)) RunCommand(rule.RunCommand, ev);
        if (!string.IsNullOrWhiteSpace(rule.WebhookUrl)) _ = PostWebhookAsync(rule.WebhookUrl.Trim(), ev);

        Fired?.Invoke(ev, rule);
    }

    private static readonly object LogGate = new();

    private void WriteLog(AlertEvent ev)
    {
        try
        {
            lock (LogGate)
            {
                bool exists = File.Exists(LogPath);
                using var w = new StreamWriter(LogPath, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: !exists));
                if (!exists) w.WriteLine("Time,Event,Alert,Target,Address,Details");
                w.WriteLine(string.Join(",", Csv(ev.TimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")), Csv(ev.KindText),
                    Csv(ev.RuleName), Csv(ev.TargetName), Csv(ev.Address), Csv(ev.Message)));
            }
        }
        catch (Exception)
        {
            // a locked or unwritable log must never disturb monitoring
        }
    }

    private static string Csv(string s) => s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private static void RunCommand(string command, AlertEvent ev)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", "/c " + command)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppInfo.DataDirectory,
            };
            // Details go in environment variables, so nothing from a target name is ever parsed as shell syntax.
            // Both the current names (PINGMENOW_TARGET, ...) and the ones commands written for the
            // earlier versions expect.
            foreach (string prefix in new[] { AppInfo.AlertVariablePrefix, AppInfo.Legacy.AlertVariablePrefix })
            {
                psi.Environment[prefix + "EVENT"] = ev.KindText;
                psi.Environment[prefix + "ALERT"] = ev.RuleName;
                psi.Environment[prefix + "TARGET"] = ev.TargetName;
                psi.Environment[prefix + "ADDRESS"] = ev.Address;
                psi.Environment[prefix + "MESSAGE"] = ev.Message;
                psi.Environment[prefix + "TIME"] = ev.TimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            }
            using var p = Process.Start(psi);
        }
        catch (Exception)
        {
        }
    }

    private async Task PostWebhookAsync(string url, AlertEvent ev)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return;
            string text = $"{ev.KindText}: {ev.RuleName} - {ev.TargetName}" + (ev.Address.Length > 0 ? $" ({ev.Address})" : "") + $" - {ev.Message}";
            // "text" makes the same payload readable by Slack- and Teams-style incoming webhooks.
            string json = JsonSerializer.Serialize(new
            {
                text,
                @event = ev.KindText,
                alert = ev.RuleName,
                target = ev.TargetName,
                address = ev.Address,
                message = ev.Message,
                time = ev.TimeUtc.ToString("o"),
                source = AppInfo.ProductName,
            });
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await _http.Value.PostAsync(uri, content).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }
}
