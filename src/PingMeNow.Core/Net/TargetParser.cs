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

    public static bool IsValidHost(string host) =>
        host.Length > 0 && (IPAddress.TryParse(host, out _) || HostNamePattern().IsMatch(host));

    /// <summary>Strips things people paste along with a host: URL scheme, path, port, brackets.</summary>
    public static string CleanHost(string text)
    {
        string s = text.Trim().Trim('"', '\'', '<', '>');
        int scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0) s = s[(scheme + 3)..];
        int slash = s.IndexOf('/');
        if (slash > 0 && !LooksLikeCidr(s)) s = s[..slash];
        if (s.StartsWith('[')) // [v6]:port
        {
            int end = s.IndexOf(']');
            if (end > 0) s = s[1..end];
        }
        else if (s.Count(c => c == ':') == 1) // host:port
        {
            s = s[..s.IndexOf(':')];
        }
        return s.Trim();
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

        if (cleaned.Contains('/') || (cleaned.Contains('-') && char.IsDigit(cleaned[0]) && cleaned.Count(c => c == '.') >= 3))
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
