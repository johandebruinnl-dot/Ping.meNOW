using System.Text.Json;
using System.Text.Json.Serialization;
using PingMeNow.Core.Alerts;
using PingMeNow.Core.Engine;
using PingMeNow.Core.Model;

namespace PingMeNow.Core.Storage;

public sealed class DisplaySettings
{
    /// <summary>Latency at or above this is drawn as "warning".</summary>
    public double WarnMs { get; set; } = 100;
    /// <summary>Latency at or above this is drawn as "bad".</summary>
    public double BadMs { get; set; } = 250;
    /// <summary>"Dark" or "Light".</summary>
    public string Theme { get; set; } = "Dark";
    /// <summary>Width of the timeline graphs, in seconds.</summary>
    public int TimelineSeconds { get; set; } = 600;
    /// <summary>Statistics window: 0 = same as the timeline, -1 = everything, otherwise seconds.</summary>
    public int FocusSeconds { get; set; }
}

public sealed class AppSettings
{
    public EngineSettings Engine { get; set; } = new();
    public DisplaySettings Display { get; set; } = new();
    public int DefaultIntervalMs { get; set; } = 2500;
    /// <summary>Targets added in bulk (lists, discovery) start as plain pings without route tracing.</summary>
    public bool BulkFinalHopOnly { get; set; } = true;
    public bool CloseToTray { get; set; }
    public bool KeepHistoryBetweenRuns { get; set; } = true;
}

public sealed class TargetConfig
{
    public Guid Id { get; set; }
    public string Host { get; set; } = "";
    public string Label { get; set; } = "";
    public int IntervalMs { get; set; } = 2500;
    public bool FinalHopOnly { get; set; }
    public bool Paused { get; set; }
    public List<int> PinnedHops { get; set; } = new();
    public List<Comment> Comments { get; set; } = new();

    public static TargetConfig From(Target t)
    {
        lock (t.Sync)
        {
            return new TargetConfig
            {
                Id = t.Id, Host = t.Host, Label = t.Label, IntervalMs = t.IntervalMs, FinalHopOnly = t.FinalHopOnly,
                Paused = t.Paused, PinnedHops = t.PinnedHops.ToList(),
                Comments = t.Comments.Select(c => new Comment { TimeUtc = c.TimeUtc, Text = c.Text }).ToList(),
            };
        }
    }

    public Target ToTarget()
    {
        var t = new Target(Host, Id == Guid.Empty ? null : Id)
        {
            Label = Label ?? "",
            IntervalMs = Math.Clamp(IntervalMs, 100, 3_600_000),
            FinalHopOnly = FinalHopOnly,
            Paused = Paused,
        };
        foreach (int hop in PinnedHops) t.PinnedHops.Add(hop);
        t.Comments.AddRange(Comments);
        return t;
    }
}

public sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
}

/// <summary>Everything that is remembered between runs (except the measurements themselves).</summary>
public sealed class Workspace
{
    public int FormatVersion { get; set; } = 1;
    public AppSettings Settings { get; set; } = new();
    public List<TargetConfig> Targets { get; set; } = new();
    public List<AlertRule> Alerts { get; set; } = new();
    public WindowPlacement? Window { get; set; }
    /// <summary>Name of the device profile that was last loaded or saved (offered again when saving).</summary>
    public string ProfileName { get; set; } = "";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string DefaultPath => Path.Combine(AppInfo.DataDirectory, "workspace.json");

    public static Workspace Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var ws = JsonSerializer.Deserialize<Workspace>(File.ReadAllText(path), Json);
                if (ws is not null)
                {
                    ws.Settings ??= new AppSettings();
                    ws.Settings.Engine ??= new EngineSettings();
                    ws.Settings.Display ??= new DisplaySettings();
                    ws.Targets ??= new();
                    ws.Alerts ??= new();
                    ws.ProfileName ??= "";
                    MigrateAlertScopes(ws);
                    ws.Settings.Engine.Normalize();
                    return ws;
                }
            }
        }
        catch (Exception)
        {
            // A damaged file must not stop the app from starting; keep it for inspection.
            try { File.Copy(path, path + ".damaged", overwrite: true); } catch { }
        }
        return new Workspace { Alerts = AlertRule.Defaults() };
    }

    /// <summary>Converts rule scopes written by version 1.0 (target ids) to hosts.</summary>
    private static void MigrateAlertScopes(Workspace ws)
    {
        foreach (var rule in ws.Alerts)
        {
            rule.TargetHosts ??= new();
            if (rule.TargetIds is { Count: > 0 } ids && rule.TargetHosts.Count == 0)
            {
                rule.TargetHosts = ws.Targets.Where(t => ids.Contains(t.Id)).Select(t => t.Host).ToList();
                // None of its devices exist any more: it matched nothing before, so do not let it
                // suddenly apply to everything.
                if (rule.TargetHosts.Count == 0) rule.Enabled = false;
            }
            rule.TargetIds = null;
        }
    }

    public void Save(string path)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, overwrite: true);
    }
}
