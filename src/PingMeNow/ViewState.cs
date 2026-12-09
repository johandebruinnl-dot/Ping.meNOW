namespace PingMeNow;

/// <summary>
/// What part of the history the graphs show and which samples the statistics cover. Shared by every
/// view so the summary, the hop table and the timelines always agree.
/// </summary>
public sealed class ViewState
{
    public static readonly int[] WindowPresets = { 60, 300, 600, 1800, 3600, 3 * 3600, 6 * 3600, 12 * 3600, 24 * 3600, 48 * 3600, 7 * 24 * 3600 };
    /// <summary>0 = follow the graph, -1 = everything, otherwise seconds.</summary>
    public static readonly int[] FocusPresets = { 0, 30, 60, 300, 600, 1800, 3600, -1 };

    private int _windowSeconds = 600;
    private int _focusSeconds;
    private DateTime? _endUtc;
    private (DateTime From, DateTime To)? _focusPeriod;

    /// <summary>Raised when the visible range or focus changes.</summary>
    public event Action? Changed;
    /// <summary>Raised a few times a second so live views can repaint.</summary>
    public event Action? Tick;

    public void RaiseTick() => Tick?.Invoke();

    /// <summary>Width of the timeline graphs in seconds.</summary>
    public int WindowSeconds
    {
        get => _windowSeconds;
        set { value = Math.Clamp(value, 10, 31 * 24 * 3600); if (_windowSeconds != value) { _windowSeconds = value; Changed?.Invoke(); } }
    }

    public int FocusSeconds
    {
        get => _focusSeconds;
        set { if (_focusSeconds != value) { _focusSeconds = value; _focusPeriod = null; Changed?.Invoke(); } }
    }

    /// <summary>Right edge of the graphs; null means "now" (live).</summary>
    public DateTime? EndUtc
    {
        get => _endUtc;
        set { if (_endUtc != value) { _endUtc = value; Changed?.Invoke(); } }
    }

    public bool IsLive => _endUtc is null;

    /// <summary>A period the user picked on a timeline; the statistics cover it until it is cleared.</summary>
    public (DateTime From, DateTime To)? FocusPeriod
    {
        get => _focusPeriod;
        set { if (_focusPeriod != value) { _focusPeriod = value; Changed?.Invoke(); } }
    }

    public void BackToLive()
    {
        _endUtc = null;
        _focusPeriod = null;
        Changed?.Invoke();
    }

    public long EndTicks(DateTime nowUtc) => (_endUtc ?? nowUtc).Ticks;

    public (long From, long To) VisibleTicks(DateTime nowUtc)
    {
        long end = EndTicks(nowUtc);
        return (end - _windowSeconds * TimeSpan.TicksPerSecond, end);
    }

    /// <summary>The time range the statistics are computed over.</summary>
    public (long From, long To) FocusTicks(DateTime nowUtc)
    {
        if (_focusPeriod is { } p) return (p.From.Ticks, p.To.Ticks);
        long end = EndTicks(nowUtc);
        if (_focusSeconds < 0) return (0, IsLive ? long.MaxValue : end);
        int seconds = _focusSeconds > 0 ? _focusSeconds : _windowSeconds;
        return (end - seconds * TimeSpan.TicksPerSecond, IsLive ? long.MaxValue : end);
    }

    public string FocusDescription
    {
        get
        {
            if (_focusPeriod is { } p)
                return $"{p.From.ToLocalTime():HH:mm:ss} – {p.To.ToLocalTime():HH:mm:ss}";
            if (_focusSeconds < 0) return IsLive ? "everything recorded" : "everything up to the graph's end";
            string span = Fmt.Span(_focusSeconds > 0 ? _focusSeconds : _windowSeconds);
            return IsLive ? "last " + span : span + " up to the graph's end";
        }
    }
}

public static class Fmt
{
    public static string Span(int seconds)
    {
        if (seconds < 60) return seconds + " s";
        if (seconds < 3600) return seconds % 60 == 0 ? seconds / 60 + " min" : $"{seconds / 60.0:0.#} min";
        if (seconds < 48 * 3600) return seconds % 3600 == 0 ? seconds / 3600 + " h" : $"{seconds / 3600.0:0.#} h";
        return seconds / 86400 + " days";
    }

    public static string Interval(int ms)
    {
        if (ms < 1000) return $"{ms / 1000.0:0.##} s";
        if (ms < 60000) return $"{ms / 1000.0:0.#} s";
        return ms % 60000 == 0 ? ms / 60000 + " min" : $"{ms / 60000.0:0.#} min";
    }

    /// <summary>A single latency sample. The Windows ICMP service reports whole milliseconds, so 0 means "under 1".</summary>
    public static string Ms(double v)
    {
        if (double.IsNaN(v)) return "–";
        if (v < 0.5) return "<1";
        return v.ToString(v < 10 && v != Math.Floor(v) ? "0.0" : "0");
    }

    /// <summary>An averaged latency.</summary>
    public static string MsAvg(double v)
    {
        if (double.IsNaN(v)) return "–";
        if (v < 0.05) return "<1";
        return v.ToString(v < 100 ? "0.0" : "0");
    }

    public static string Pct(double v)
    {
        if (double.IsNaN(v)) return "–";
        if (v <= 0) return "0";
        if (v >= 99.95) return "100";
        return v.ToString(v < 10 ? "0.0" : "0");
    }

    public static string Mos(double v) => double.IsNaN(v) ? "–" : v.ToString("0.00");

    public static string Count(long n) => n.ToString("N0");

    public static string Bytes(long bytes) =>
        bytes < 1024 * 1024 ? $"{bytes / 1024.0:0} KB" : $"{bytes / (1024.0 * 1024):0.#} MB";
}
