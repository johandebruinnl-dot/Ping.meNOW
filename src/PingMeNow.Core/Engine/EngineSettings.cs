using System.Net;

namespace PingMeNow.Core.Engine;

/// <summary>Probe settings shared by every target.</summary>
public sealed class EngineSettings
{
    /// <summary>How long to wait for a reply before counting the packet as lost.</summary>
    public int TimeoutMs { get; set; } = 3000;
    /// <summary>ICMP payload size in bytes.</summary>
    public int PacketSize { get; set; } = 56;
    /// <summary>Highest hop number probed while looking for the destination.</summary>
    public int MaxHops { get; set; } = 30;
    /// <summary>Gap between the packets of one cycle, so a trace is not sent as a single burst.</summary>
    public int SendDelayMs { get; set; } = 15;
    /// <summary>Set the IPv4 "don't fragment" flag (useful with a large packet size to find the path MTU).</summary>
    public bool DontFragment { get; set; }
    /// <summary>Use the IPv6 address when a host name has both.</summary>
    public bool PreferIPv6 { get; set; }
    /// <summary>Look up host names for the routers along the path.</summary>
    public bool ReverseDns { get; set; } = true;
    /// <summary>
    /// Let targets that share the first hops of their routes reuse one measurement of those routers,
    /// instead of every target probing them separately.
    /// </summary>
    public bool ShareCommonHops { get; set; } = true;
    /// <summary>Local IPv4 address to send from; empty lets Windows choose.</summary>
    public string SourceAddress { get; set; } = "";
    /// <summary>How long measurements are kept in memory.</summary>
    public int HistoryHours { get; set; } = 24;

    public IPAddress? ParsedSource =>
        !string.IsNullOrWhiteSpace(SourceAddress) && IPAddress.TryParse(SourceAddress.Trim(), out var ip) ? ip : null;

    public void Normalize()
    {
        TimeoutMs = Math.Clamp(TimeoutMs, 100, 30000);
        PacketSize = Math.Clamp(PacketSize, 0, 65000);
        MaxHops = Math.Clamp(MaxHops, 2, 64);
        SendDelayMs = Math.Clamp(SendDelayMs, 0, 500);
        HistoryHours = Math.Clamp(HistoryHours, 1, 24 * 30);
    }
}
