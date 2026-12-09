namespace PingMeNow.Core.Alerts;

public enum AlertCondition
{
    /// <summary>At least Count of the last Samples results were slower than Threshold ms (lost packets count as slow).</summary>
    LatencyOver,
    /// <summary>Packet loss over the last Samples results is at least Threshold percent.</summary>
    PacketLossOver,
    /// <summary>The last Count results were all lost.</summary>
    Down,
    /// <summary>Jitter over the last Samples results exceeds Threshold ms.</summary>
    JitterOver,
    /// <summary>Estimated MOS over the last Samples results is below Threshold.</summary>
    MosBelow,
    /// <summary>A different router started answering at some hop.</summary>
    RouteChanged,
}

public sealed class AlertRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public AlertCondition Condition { get; set; } = AlertCondition.LatencyOver;
    public double Threshold { get; set; } = 250;
    /// <summary>How many of the most recent results are examined.</summary>
    public int Samples { get; set; } = 10;
    /// <summary>How many of them must match (LatencyOver) or be lost in a row (Down).</summary>
    public int Count { get; set; } = 5;
    /// <summary>
    /// Devices this rule watches, by host (name or address as entered); empty means every target. Hosts
    /// rather than internal ids, so the scope survives switching profiles or re-adding a device.
    /// </summary>
    public List<string> TargetHosts { get; set; } = new();
    /// <summary>
    /// Version 1.0 scoped rules by an internal target id, which did not survive removing and re-adding a
    /// device. Only read from old workspace files; converted to <see cref="TargetHosts"/> on load.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<Guid>? TargetIds { get; set; }

    public bool NotifyOnStart { get; set; } = true;
    public bool NotifyOnEnd { get; set; } = true;
    /// <summary>Repeat the notification this often while the condition persists; 0 = never.</summary>
    public int RepeatMinutes { get; set; }

    public bool ShowNotification { get; set; } = true;
    public bool PlaySound { get; set; }
    public bool WriteLog { get; set; } = true;
    public bool AddComment { get; set; }
    /// <summary>Optional command line run through cmd.exe; event details are passed as PINGMENOW_* environment variables.</summary>
    public string RunCommand { get; set; } = "";
    /// <summary>Optional URL that receives a JSON POST for every event.</summary>
    public string WebhookUrl { get; set; } = "";

    /// <summary>Whether the rule watches the device with this host (the name or address it was added with).</summary>
    public bool AppliesTo(string host) => TargetHosts.Count == 0 || TargetHosts.Contains(host, StringComparer.OrdinalIgnoreCase);

    public string Describe() => Condition switch
    {
        AlertCondition.LatencyOver => $"{Count} of the last {Samples} samples over {Threshold:0.#} ms",
        AlertCondition.PacketLossOver => $"packet loss of {Threshold:0.#}% or more over the last {Samples} samples",
        AlertCondition.Down => $"{Count} lost samples in a row",
        AlertCondition.JitterOver => $"jitter over {Threshold:0.#} ms across the last {Samples} samples",
        AlertCondition.MosBelow => $"estimated MOS below {Threshold:0.0#} across the last {Samples} samples",
        AlertCondition.RouteChanged => "route changed",
        _ => Condition.ToString(),
    };

    public void Normalize()
    {
        Samples = Math.Clamp(Samples, 1, 10000);
        Count = Math.Clamp(Count, 1, Condition == AlertCondition.Down ? 10000 : Samples);
        RepeatMinutes = Math.Clamp(RepeatMinutes, 0, 24 * 60);
        if (string.IsNullOrWhiteSpace(Name)) Name = Describe();
    }

    public AlertRule Clone()
    {
        var copy = (AlertRule)MemberwiseClone();
        copy.TargetHosts = new List<string>(TargetHosts);
        copy.TargetIds = null;
        return copy;
    }

    /// <summary>The rules a fresh installation starts with.</summary>
    public static List<AlertRule> Defaults() => new()
    {
        new AlertRule { Name = "Target down", Condition = AlertCondition.Down, Count = 5, Samples = 5, Threshold = 0 },
        new AlertRule { Name = "High packet loss", Condition = AlertCondition.PacketLossOver, Threshold = 20, Samples = 20, Count = 1, Enabled = false },
        new AlertRule { Name = "High latency", Condition = AlertCondition.LatencyOver, Threshold = 250, Samples = 10, Count = 8, Enabled = false },
    };
}

public enum AlertEventKind { Started, Ended, Repeated, RouteChange }

public sealed record AlertEvent(
    DateTime TimeUtc, AlertEventKind Kind, Guid RuleId, string RuleName,
    Guid TargetId, string TargetName, string Address, string Message)
{
    public string KindText => Kind switch
    {
        AlertEventKind.Started => "Alert",
        AlertEventKind.Ended => "Recovered",
        AlertEventKind.Repeated => "Still active",
        _ => "Route change",
    };
}
