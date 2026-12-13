using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;
using PingMeNow.Core.Storage;
using PingMeNow.Theme;

namespace PingMeNow;

/// <summary>A target's condition in one word, with the reserved status colour that goes with it.</summary>
public readonly record struct TargetStatus(string Text, Brush Fill, Brush Stroke, int Rank, string? Tip = null)
{
    /// <summary>Works out the live status. Call while holding the target's lock.</summary>
    public static TargetStatus Evaluate(Target t, SeriesStats stats, DisplaySettings display)
    {
        if (t.Excluded) return new("Excluded", Brushes.Transparent, Palette.IdleBrush, 9, "On the never-ping list (Settings): nothing is sent to this device, paused or not.");
        if (t.Paused) return new("Paused", Brushes.Transparent, Palette.IdleBrush, 8);
        if (t.State == TargetState.ResolveFailed) return new("No address", Palette.BadBrush, Palette.BadBrush, 1);
        if (t.Times.End == 0 || t.State is TargetState.Starting or TargetState.Resolving)
            return new("Starting", Brushes.Transparent, Palette.IdleBrush, 7);
        if (Stats.TrailingLost(t.Final, 3) >= 3)
        {
            // a port check tells "nothing listens there" apart from "no answer at all"
            return t.IsPortCheck && t.LastPortState == PortState.Closed
                ? new("Closed", Palette.BadBrush, Palette.BadBrush, 0, $"The host answers, but nothing is listening on {t.Endpoint.Describe()}.")
                : new("Down", Palette.BadBrush, Palette.BadBrush, 0, !t.IsPortCheck ? null
                    : t.Probe == ProbeKind.Udp ? $"{t.Endpoint.Describe()} used to answer and has gone silent."
                    : $"No answer from {t.Endpoint.Describe()}: the connection is not accepted in time.");
        }
        if (!stats.HasData)
        {
            if (t.Probe == ProbeKind.Udp && t.LastPortState == PortState.NoAnswer)
                return new("No reply", Brushes.Transparent, Palette.IdleBrush, 6,
                    "Nothing has ever come back from this UDP port. A service that ignores the request and a blocked port look the same, so this is not counted as loss. Once it has answered, silence counts as Down; a refusal shows as Closed.");
            return t.Times.End <= 3 ? new("Starting", Brushes.Transparent, Palette.IdleBrush, 7) : new("No data", Brushes.Transparent, Palette.IdleBrush, 6);
        }
        if (stats.LossPct >= 5) return new("Loss", Palette.SeriousBrush, Palette.SeriousBrush, 2);
        if (stats.Avg >= display.BadMs) return new("Slow", Palette.SeriousBrush, Palette.SeriousBrush, 3);
        if (stats.Avg >= display.WarnMs || stats.LossPct >= 1) return new("Fair", Palette.WarnBrush, Palette.WarnBrush, 4);
        return new("OK", Palette.GoodBrush, Palette.GoodBrush, 5);
    }
}

/// <summary>One line of the summary table. Values are refreshed by the main window's timer.</summary>
public sealed class SummaryRow : INotifyPropertyChanged
{
    public SummaryRow(Target target) => Target = target;

    public Target Target { get; }
    public event PropertyChangedEventHandler? PropertyChanged;

    private string? _statusTip;
    /// <summary>A sentence about the status, where the word alone does not say enough; otherwise null.</summary>
    public string? StatusTip { get => _statusTip; private set => Set(ref _statusTip, value); }

    private string _folderName = "";
    public string FolderName { get => _folderName; set => Set(ref _folderName, value); }

    private string _name = "", _address = "", _statusText = "", _hopsText = "", _sentText = "", _lossText = "", _avgText = "", _minText = "";
    private string _maxText = "", _lastText = "", _jitterText = "", _mosText = "", _intervalText = "";
    private Brush _statusBrush = Brushes.Transparent, _statusStroke = Brushes.Transparent;
    private Visibility _alertVisibility = Visibility.Collapsed;
    private int _statusRank, _hops, _intervalMs;
    private long _sent;
    private double _loss, _avg, _min, _max, _last, _jitter, _mos;

    public string Name { get => _name; private set => Set(ref _name, value); }
    public string Address { get => _address; private set => Set(ref _address, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public Brush StatusBrush { get => _statusBrush; private set => Set(ref _statusBrush, value); }
    public Brush StatusStroke { get => _statusStroke; private set => Set(ref _statusStroke, value); }
    public Visibility AlertVisibility { get => _alertVisibility; private set => Set(ref _alertVisibility, value); }
    public string HopsText { get => _hopsText; private set => Set(ref _hopsText, value); }
    public string SentText { get => _sentText; private set => Set(ref _sentText, value); }
    public string LossText { get => _lossText; private set => Set(ref _lossText, value); }
    public string AvgText { get => _avgText; private set => Set(ref _avgText, value); }
    public string MinText { get => _minText; private set => Set(ref _minText, value); }
    public string MaxText { get => _maxText; private set => Set(ref _maxText, value); }
    public string LastText { get => _lastText; private set => Set(ref _lastText, value); }
    public string JitterText { get => _jitterText; private set => Set(ref _jitterText, value); }
    public string MosText { get => _mosText; private set => Set(ref _mosText, value); }
    public string IntervalText { get => _intervalText; private set => Set(ref _intervalText, value); }

    // sort keys
    public int StatusRank { get => _statusRank; private set => Set(ref _statusRank, value); }
    public int Hops { get => _hops; private set => Set(ref _hops, value); }
    public long Sent { get => _sent; private set => Set(ref _sent, value); }
    public double Loss { get => _loss; private set => Set(ref _loss, value); }
    public double Avg { get => _avg; private set => Set(ref _avg, value); }
    public double Min { get => _min; private set => Set(ref _min, value); }
    public double Max { get => _max; private set => Set(ref _max, value); }
    public double Last { get => _last; private set => Set(ref _last, value); }
    public double Jitter { get => _jitter; private set => Set(ref _jitter, value); }
    public double Mos { get => _mos; private set => Set(ref _mos, value); }
    public int IntervalMs { get => _intervalMs; private set => Set(ref _intervalMs, value); }

    public void Update(long fromTicks, long toTicks, DisplaySettings display, bool alertActive)
    {
        var t = Target;
        SeriesStats s;
        TargetStatus status;
        string address;
        int hops;
        bool finalOnly = t.FinalHopOnly;
        lock (t.Sync)
        {
            var (from, to) = t.IndexRange(fromTicks, toTicks);
            s = Stats.Compute(t.Final, from, to);
            status = TargetStatus.Evaluate(t, s, display);
            address = t.Address?.ToString() ?? (t.State == TargetState.ResolveFailed ? t.Error ?? ""
                : System.Net.IPAddress.TryParse(t.HostName, out _) ? t.HostName : ""); // not measured yet: the address as it was typed
            // a port check shows the port with the address
            if (t.IsPortCheck && address.Length > 0 && (t.Address is not null || t.State != TargetState.ResolveFailed))
                address = (address.Contains(':') ? $"[{address}]" : address) + ":" + t.Port;
            hops = t.DestinationHop;
        }

        Name = t.DisplayName;
        Address = address;
        StatusText = status.Text;
        StatusTip = status.Tip;
        StatusBrush = status.Fill;
        StatusStroke = status.Stroke;
        StatusRank = status.Rank;
        AlertVisibility = alertActive ? Visibility.Visible : Visibility.Collapsed;
        Hops = hops;
        HopsText = t.Probe switch { ProbeKind.Tcp => "tcp", ProbeKind.Udp => "udp", _ => finalOnly ? "ping" : hops > 0 ? hops.ToString() : "–" };
        Sent = s.Count;
        SentText = s.HasData ? Fmt.Count(s.Count) : "–";
        Loss = s.HasData ? s.LossPct : -1;
        LossText = s.HasData ? Fmt.Pct(s.LossPct) : "–";
        Avg = Key(s.Avg);
        AvgText = Fmt.MsAvg(s.Avg);
        Min = Key(s.Min);
        MinText = Fmt.Ms(s.Min);
        Max = Key(s.Max);
        MaxText = Fmt.Ms(s.Max);
        Last = s.CurLost ? double.MaxValue : Key(s.Cur);
        LastText = s.CurLost ? "lost" : Fmt.Ms(s.Cur);
        Jitter = Key(s.Jitter);
        JitterText = double.IsNaN(s.Jitter) ? "–" : Fmt.MsAvg(s.Jitter);
        Mos = Key(s.Mos);
        MosText = Fmt.Mos(s.Mos);
        IntervalMs = t.IntervalMs;
        IntervalText = Fmt.Interval(t.IntervalMs);
    }

    /// <summary>NaN would sort unpredictably; -1 keeps "no value" rows together at one end.</summary>
    private static double Key(double v) => double.IsNaN(v) ? -1 : v;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
