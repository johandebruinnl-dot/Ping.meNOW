using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace PingMeNow.Core.Net;

public sealed record ParsedTarget(string Host, string Label);

/// <summary>Turns what a user types or pastes into a list of hosts: names, addresses, CIDR blocks and ranges.</summary>
public static partial class TargetParser
{
    public const int MaxRangeSize = 4096;

    [GeneratedRegex(@"^(?=.{1,253}\.?$)[A-Za-z0-9_]([A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?(\.[A-Za-z0-9_]([A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?)*\.?$")]
    private static partial Regex HostNamePattern();

    /// <summary>A host name or an address, without a port.</summary>
    public static bool IsBareHost(string host) =>
        host.Length > 0 && (IPAddress.TryParse(host, out _) || HostNamePattern().IsMatch(host));

    /// <summary>Something that can be monitored: a host to ping, or a port on a host (see <see cref="Endpoint"/>).</summary>
    public static bool IsValidHost(string host) => Endpoint.TryParse(host, out _);

    /// <summary>
    /// Brings what was typed or pasted into the one spelling the app uses: a bare host for a ping,
    /// host:port for a TCP port, udp://host:port for a UDP port. A URL scheme (other than tcp or udp),
    /// a path, quotes and brackets are dropped; a port that is given is kept, because it now means
    /// "check this port". A block of addresses (10.0.0.0/28) is returned as it is, to be expanded.
    /// </summary>
    public static string CleanHost(string text)
    {
        string s = text.Trim().Trim('"', '\'', '<', '>');
        if (LooksLikeCidr(s)) return s;
        return Endpoint.TryParse(s, out var endpoint) ? endpoint.ToString() : s;
    }

    private static bool LooksLikeCidr(string s)
    {
        int slash = s.IndexOf('/');
        return slash > 0 && IPAddress.TryParse(s[..slash], out _) && int.TryParse(s[(slash + 1)..], out _);
    }

    /// <summary>
    /// Quick-add box: any mix of hosts separated by spaces, commas or semicolons. No labels.
    /// </summary>
    public static List<ParsedTarget> ParseList(string text, List<string> rejected)
    {
        var result = new List<ParsedTarget>();
        foreach (string token in text.Split(new[] { ' ', '\t', ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            AddToken(token, "", result, rejected);
        return Distinct(result);
    }

    /// <summary>
    /// Bulk list: one target per line as "host", "host label", "host,label" or "host&lt;tab&gt;label".
    /// Lines starting with # are ignored. A line may also be a CIDR block or an address range.
    /// </summary>
    public static List<ParsedTarget> ParseLines(string text, List<string> rejected)
    {
        var result = new List<ParsedTarget>();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim().TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            int cut = line.IndexOfAny(new[] { ',', ';', '\t' });
            if (cut < 0) cut = line.IndexOf(' ');
            string host = cut < 0 ? line : line[..cut];
            string label = cut < 0 ? "" : line[(cut + 1)..].Trim().Trim('"');
            AddToken(host, label, result, rejected);
        }
        return Distinct(result);
    }

    private static void AddToken(string token, string label, List<ParsedTarget> result, List<string> rejected)
    {
        string cleaned = CleanHost(token);
        if (cleaned.Length == 0) return;

        // a block (10.0.0.0/28) or a range (10.0.0.1-20) is expanded; "udp://host:port" has slashes but is neither
        bool block = !cleaned.Contains("://") &&
                     (cleaned.Contains('/') || (cleaned.Contains('-') && char.IsDigit(cleaned[0]) && cleaned.Count(c => c == '.') >= 3));
        if (block)
        {
            if (TryExpandRange(cleaned, out var addresses, out _))
            {
                foreach (var a in addresses) result.Add(new ParsedTarget(a.ToString(), label));
                return;
            }
            if (cleaned.Contains('/')) { rejected.Add(token.Trim()); return; }
        }
        if (IsValidHost(cleaned)) result.Add(new ParsedTarget(cleaned.TrimEnd('.'), label));
        else rejected.Add(token.Trim());
    }

    private static List<ParsedTarget> Distinct(List<ParsedTarget> items)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return items.Where(i => seen.Add(i.Host)).ToList();
    }

    /// <summary>
    /// Expands "192.168.1.0/24", "192.168.1.10-192.168.1.40", "192.168.1.10-40" or a single IPv4 address.
    /// For a CIDR block of /30 or larger the network and broadcast addresses are left out.
    /// </summary>
    public static bool TryExpandRange(string text, out List<IPAddress> addresses, out string error)
    {
        addresses = new List<IPAddress>();
        error = "";
        string s = text.Trim();
        uint first, last;

        int slash = s.IndexOf('/');
        int dash = s.IndexOf('-');
        if (slash > 0)
        {
            if (!TryIPv4(s[..slash], out uint baseAddress) || !int.TryParse(s[(slash + 1)..], out int prefix) || prefix < 0 || prefix > 32)
            {
                error = "Use the form 192.168.1.0/24.";
                return false;
            }
            uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
            first = baseAddress & mask;
            last = first | ~mask;
            if (prefix <= 30) { first++; last--; }
        }
        else if (dash > 0)
        {
            string left = s[..dash].Trim(), right = s[(dash + 1)..].Trim();
            if (!TryIPv4(left, out first)) { error = "The start of the range is not an IPv4 address."; return false; }
            if (TryIPv4(right, out last)) { }
            else if (byte.TryParse(right, out byte lastOctet)) last = (first & 0xFFFFFF00) | lastOctet;
            else { error = "The end of the range is not an IPv4 address."; return false; }
        }
        else
        {
            if (!TryIPv4(s, out first)) { error = "Not an IPv4 address or range."; return false; }
            last = first;
        }

        if (last < first) { error = "The range ends before it starts."; return false; }
        if ((ulong)last - first + 1 > MaxRangeSize) { error = $"That is more than {MaxRangeSize} addresses; use a smaller range."; return false; }
        for (uint a = first; ; a++)
        {
            addresses.Add(FromUInt(a));
            if (a == last) break;
        }
        return true;
    }

    /// <summary>How many addresses one scan may cover in total.</summary>
    public const int MaxScanSize = 8192;

    /// <summary>
    /// Expands one or more subnets or ranges, separated by commas, semicolons or line breaks, for
    /// example "192.168.1.0/24, 10.20.30.0/24" or "10.0.5.10-80". Any subnet will do, also one that is
    /// reached through a router. Addresses named twice are scanned once.
    /// </summary>
    public static bool TryExpandRanges(string text, out List<IPAddress> addresses, out List<string> ranges, out string error)
    {
        addresses = new List<IPAddress>();
        ranges = new List<string>();
        error = "";
        var seen = new HashSet<IPAddress>();
        foreach (string part in (text ?? "").Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string range = part.Trim();
            if (range.Length == 0) continue;
            if (!TryExpandRange(range, out var some, out string problem))
            {
                error = ranges.Count == 0 && !text!.Contains(',') ? problem : $"“{range}”: {problem}";
                return false;
            }
            ranges.Add(range);
            foreach (var a in some)
                if (seen.Add(a)) addresses.Add(a);
            if (addresses.Count > MaxScanSize)
            {
                error = $"That is more than {MaxScanSize} addresses in one scan; scan fewer subnets at a time.";
                return false;
            }
        }
        if (addresses.Count == 0) { error = "Type a subnet such as 192.168.1.0/24, or a range such as 192.168.1.10-80."; return false; }
        return true;
    }

    private static bool TryIPv4(string s, out uint value)
    {
        value = 0;
        if (s.Count(c => c == '.') != 3 || !IPAddress.TryParse(s, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        value = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        return true;
    }

    private static IPAddress FromUInt(uint v) => new(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });
}
