using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace PingMeNow.Core.Net;

/// <summary>
/// The "never ping" list: hosts the app must not contact at all, whatever folder, list or scan they
/// turn up in (honeypots, for example). One entry per line:
///
/// <code>
/// 10.0.5.20                 one address (IPv4 or IPv6)
/// 10.0.5.20-40              a range, also written 10.0.5.20-10.0.5.40
/// 10.0.9.0/24               a subnet (IPv4 or IPv6)
/// hp01.example.net          a host name
/// *.honeynet.example        every name under a domain
/// 10.0.5.99   DMZ decoy     text after the entry is a note; a line starting with # is a comment
/// </code>
///
/// An instance never changes. The one in force is <see cref="Current"/>; it is replaced as a whole
/// when the user saves the settings, so the measuring threads always see a complete list.
/// </summary>
public sealed partial class ExclusionList
{
    /// <summary>A line that could not be used, with the reason (shown to the user).</summary>
    public sealed record Problem(int Line, string Text, string Reason);

    public static ExclusionList Empty { get; } = new(Array.Empty<string>());

    private static volatile ExclusionList _current = Empty;

    /// <summary>The list in force for the whole app.</summary>
    public static ExclusionList Current
    {
        get => _current;
        set => _current = value ?? Empty;
    }

    private readonly List<(uint From, uint To, string Entry)> _v4 = new();
    private readonly List<(byte[] Prefix, int Bits, string Entry)> _v6 = new();
    private readonly List<(string Name, bool Wildcard, string Entry)> _names = new();
    private readonly List<Problem> _problems = new();

    /// <summary>The lines exactly as they were given, notes and comments included.</summary>
    public IReadOnlyList<string> Lines { get; }
    /// <summary>Lines that are not an address, range, subnet or host name. They exclude nothing.</summary>
    public IReadOnlyList<Problem> Problems => _problems;
    public int AddressCount { get; private set; }
    public int RangeCount { get; private set; }
    public int NameCount { get; private set; }
    public int EntryCount => AddressCount + RangeCount + NameCount;
    public bool IsEmpty => EntryCount == 0;

    [GeneratedRegex(@"^(\d{1,3}(?:\.\d{1,3}){3})\s*-\s*(\d{1,3}(?:\.\d{1,3}){3}|\d{1,3})(?=$|[\s,;])")]
    private static partial Regex RangePattern();

    private ExclusionList(IReadOnlyList<string> lines)
    {
        Lines = lines;
        for (int i = 0; i < lines.Count; i++) Add(lines[i], i + 1);
    }

    public static ExclusionList Parse(IEnumerable<string>? lines) =>
        new((lines ?? Array.Empty<string>()).Select(l => (l ?? "").TrimEnd('\r')).ToArray());

    public static ExclusionList Parse(string? text) => Parse((text ?? "").Split('\n'));

    // ------------------------------------------------------------------ reading the lines

    private void Add(string raw, int lineNumber)
    {
        string line = raw;
        int comment = line.IndexOf('#');
        if (comment >= 0) line = line[..comment];
        line = line.Trim();
        if (line.Length == 0) return;

        // A line holds one entry, optionally followed by a note. It may also list several hosts:
        // "10.0.5.20, 10.0.5.21" names two, and quietly keeping only the first would leave the second
        // unprotected. So the line is read part by part (parts are separated by commas or semicolons):
        // the first word of a part is an entry when it looks like one, and any address, range or
        // subnet further on counts as well. Plain words stay a note.
        var segments = line.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i].Trim();
            if (segment.Length == 0) continue;

            // a range may be written with spaces around the dash
            var range = RangePattern().Match(segment);
            string first, rest;
            if (range.Success)
            {
                first = range.Groups[1].Value + "-" + range.Groups[2].Value;
                rest = segment[range.Length..];
            }
            else
            {
                var parts = segment.Split(Blanks, 2, StringSplitOptions.RemoveEmptyEntries);
                first = Clean(parts[0]);
                rest = parts.Length > 1 ? parts[1] : "";
            }

            // The line must start with an entry; a later part may also just be a note.
            if (i == 0 || LooksLikeEntry(first, namesToo: true)) Use(first, lineNumber);
            foreach (string word in rest.Split(Blanks, StringSplitOptions.RemoveEmptyEntries))
            {
                string token = Clean(word);
                if (LooksLikeEntry(token, namesToo: false)) Use(token, lineNumber);
            }
        }
    }

    private static readonly char[] Blanks = { ' ', '\t' };

    /// <summary>
    /// A word without the things around it. An entry copied with a port ("10.10.0.1:22",
    /// "udp://10.10.0.1:53") stands for its host: it is the host that must not be contacted.
    /// </summary>
    private static string Clean(string word)
    {
        string trimmed = word.Trim('(', ')', '"', '\'');
        if (Endpoint.TryParse(trimmed, out var endpoint) && endpoint.IsPort) return endpoint.Host;
        return trimmed.Trim('[', ']');
    }

    private void Use(string entry, int lineNumber)
    {
        string? reason = TryAdd(entry);
        if (reason is not null) _problems.Add(new Problem(lineNumber, entry.Length > 60 ? entry[..60] + "…" : entry, reason));
    }

    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}([-/].+)?$")]
    private static partial Regex AddressLikePattern();

    /// <summary>
    /// True for a word that is another host rather than part of a note: an address, range or subnet
    /// (also a mistyped one, so that it is reported), an IPv6 address, or a *.domain. With
    /// <paramref name="namesToo"/> a full host name such as hp02.example.net counts as well; that is
    /// only asked for the first word after a comma, where a list of names would have it.
    /// </summary>
    private static bool LooksLikeEntry(string token, bool namesToo)
    {
        if (token.Length < 3) return false;
        if (AddressLikePattern().IsMatch(token)) return true;
        if (token.StartsWith("*.", StringComparison.Ordinal)) return true;
        if (token.Count(c => c == ':') >= 2)
        {
            string bare = token.Contains('/') ? token[..token.IndexOf('/')] : token;
            return IPAddress.TryParse(bare, out var v6) && v6.AddressFamily == AddressFamily.InterNetworkV6;
        }
        if (!namesToo) return false;
        string name = token.TrimEnd('.');
        int dot = name.LastIndexOf('.');
        if (dot <= 0) return false;
        string last = name[(dot + 1)..];
        return last.Length >= 2 && last.All(char.IsAsciiLetter) && TargetParser.IsBareHost(name);
    }

    /// <summary>Adds one entry; returns why not when it cannot be used.</summary>
    private string? TryAdd(string entry)
    {
        int slash = entry.IndexOf('/');
        if (slash > 0)
        {
            string left = entry[..slash];
            if (!int.TryParse(entry[(slash + 1)..], out int bits)) return "the part after / must be a number";
            if (TryIPv4(left, out uint network))
            {
                if (bits is < 0 or > 32) return "an IPv4 subnet is /0 to /32";
                uint mask = bits == 0 ? 0 : uint.MaxValue << (32 - bits);
                _v4.Add((network & mask, network | ~mask, entry));
                RangeCount++;
                return null;
            }
            if (left.Contains(':') && IPAddress.TryParse(left, out var v6) && v6.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (bits is < 0 or > 128) return "an IPv6 subnet is /0 to /128";
                _v6.Add((v6.GetAddressBytes(), bits, entry));
                RangeCount++;
                return null;
            }
            return "not a subnet (write it as 10.0.9.0/24)";
        }

        int dash = entry.IndexOf('-');
        if (dash > 0 && TryIPv4(entry[..dash], out uint from))
        {
            string right = entry[(dash + 1)..];
            uint to;
            if (right.Contains('.')) { if (!TryIPv4(right, out to)) return "the end of the range is not an address"; }
            else if (uint.TryParse(right, out uint last) && last <= 255) to = (from & 0xFFFFFF00) | last;
            else return "the end of the range is not an address";
            if (to < from) return "the range runs backwards";
            _v4.Add((from, to, entry));
            RangeCount++;
            return null;
        }

        if (TryIPv4(entry, out uint single))
        {
            _v4.Add((single, single, entry));
            AddressCount++;
            return null;
        }

        if (entry.Contains(':'))
        {
            string bare = entry.Contains('%') ? entry[..entry.IndexOf('%')] : entry; // without a zone such as %eth0
            if (!IPAddress.TryParse(bare, out var address) || address.AddressFamily != AddressFamily.InterNetworkV6) return "not an IPv6 address";
            if (address.IsIPv4MappedToIPv6)
            {
                uint mapped = ToUInt(address.MapToIPv4());
                _v4.Add((mapped, mapped, entry));
            }
            else _v6.Add((address.GetAddressBytes(), 128, entry));
            AddressCount++;
            return null;
        }

        // What is left has to be a host name. Something that merely looks like an address (10.0.0.300,
        // 10.0.5) is refused: read as a name it would silently exclude nothing.
        bool wildcard = entry.StartsWith("*.", StringComparison.Ordinal);
        string name = (wildcard ? entry[2..] : entry).TrimEnd('.').ToLowerInvariant();
        if (name.Length == 0 || name.Contains('*')) return "a * is only allowed at the start, as in *.example.net";
        if (name.All(c => char.IsAsciiDigit(c) || c == '.')) return "not a complete address: write all four numbers, without leading zeros";
        if (!wildcard && IPAddress.TryParse(entry, out var unusual) && unusual.AddressFamily == AddressFamily.InterNetwork)
        {
            // an address in another notation (hexadecimal, for instance): excluded as the address it stands for
            uint value = ToUInt(unusual);
            _v4.Add((value, value, entry));
            AddressCount++;
            return null;
        }
        if (!TargetParser.IsBareHost(name)) return "not an address, range, subnet or host name";
        _names.Add((name, wildcard, entry));
        NameCount++;
        return null;
    }

    /// <summary>A strict dotted quad: four decimal numbers from 0 to 255, nothing else.</summary>
    private static bool TryIPv4(string s, out uint value)
    {
        value = 0;
        var parts = s.Split('.');
        if (parts.Length != 4) return false;
        foreach (string p in parts)
        {
            // no leading zeros: the system reads 010 as octal 8, which is not what anyone typing it means
            if (p.Length is 0 or > 3 || (p.Length > 1 && p[0] == '0') || !p.All(char.IsAsciiDigit) || !uint.TryParse(p, out uint octet) || octet > 255) return false;
            value = value << 8 | octet;
        }
        return true;
    }

    private static uint ToUInt(IPAddress v4)
    {
        Span<byte> b = stackalloc byte[4];
        v4.TryWriteBytes(b, out _);
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    // ------------------------------------------------------------------ asking

    public bool Contains(IPAddress address) => Match(address) is not null;

    /// <summary>The entry that covers this address, or null. Decided on the address itself, never on how it was written.</summary>
    public string? Match(IPAddress? address)
    {
        if (address is null || (_v4.Count == 0 && _v6.Count == 0)) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            uint value = ToUInt(address);
            foreach (var (from, to, entry) in _v4)
                if (value >= from && value <= to) return entry;
            return null;
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return null;

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out int written) || written != 16) return null;
        foreach (var (prefix, bits, entry) in _v6)
        {
            int whole = bits / 8, rest = bits % 8;
            if (!bytes[..whole].SequenceEqual(prefix.AsSpan(0, whole))) continue;
            if (rest == 0 || (bytes[whole] >> (8 - rest)) == (prefix[whole] >> (8 - rest))) return entry;
        }
        return null;
    }

    /// <summary>
    /// The entry that covers a host as the user typed it, or null. Text that is an address (in any
    /// notation the system accepts) is judged as that address; anything else is compared with the
    /// names on the list. Nothing is looked up.
    /// </summary>
    public string? MatchHost(string? host)
    {
        if (IsEmpty || string.IsNullOrWhiteSpace(host)) return null;
        string text = Endpoint.HostOf(host); // "10.0.5.20:5080" is a port on 10.0.5.20: the host decides
        if (IPAddress.TryParse(text, out var literal)) return Match(literal);
        if (_names.Count == 0) return null;
        string name = text.TrimEnd('.').ToLowerInvariant();
        foreach (var (listed, wildcard, entry) in _names)
        {
            if (wildcard ? name.EndsWith("." + listed, StringComparison.Ordinal) : name == listed) return entry;
        }
        return null;
    }

    public bool ContainsHost(string? host) => MatchHost(host) is not null;

    /// <summary>The entry that covers a device: by what was typed, or by the address it turned out to have.</summary>
    public string? Match(string? host, IPAddress? address) => IsEmpty ? null : MatchHost(host) ?? Match(address);

    /// <summary>"2 addresses, 1 range or subnet, 1 host name", or "nothing".</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (AddressCount > 0) parts.Add(AddressCount == 1 ? "1 address" : $"{AddressCount} addresses");
        if (RangeCount > 0) parts.Add(RangeCount == 1 ? "1 range or subnet" : $"{RangeCount} ranges or subnets");
        if (NameCount > 0) parts.Add(NameCount == 1 ? "1 host name" : $"{NameCount} host names");
        return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
    }
}

/// <summary>
/// Stands between the app and whatever really sends the packets, and refuses every destination on
/// the never-ping list. All probes go through it, pings and port checks alike, so no feature can
/// reach an excluded host by a path that forgot to ask.
/// </summary>
public sealed class GuardedProber : IProber, IPortProber
{
    private readonly IProber _inner;
    private readonly IPortProber _ports;
    private long _blocked;

    /// <param name="ports">What checks ports; by default the same object as <paramref name="inner"/> when it can, else real sockets.</param>
    public GuardedProber(IProber inner, IPortProber? ports = null)
    {
        _inner = inner;
        _ports = ports ?? inner as IPortProber ?? SocketPortProber.Shared;
    }

    /// <summary>What the guard stands in front of (the demo and the check run reach the simulated network through it).</summary>
    public IProber Inner => _inner;

    public Task<PortResult> ProbePortAsync(IPAddress address, int port, bool udp, int timeoutMs, IPAddress? source)
    {
        if (ExclusionList.Current.Contains(address))
        {
            Interlocked.Increment(ref _blocked);
            return Task.FromResult(PortResult.Of(PortState.Blocked));
        }
        return _ports.ProbePortAsync(address, port, udp, timeoutMs, source);
    }

    /// <summary>How many probes were refused since the app started.</summary>
    public long Blocked => Interlocked.Read(ref _blocked);

    public static ProbeResult BlockedResult { get; } = new(ProbeStatus.Blocked, null, double.NaN, 0);

    public Task<ProbeResult> SendAsync(IPAddress destination, int ttl, int timeoutMs, int payloadSize, bool dontFragment, IPAddress? source)
    {
        if (ExclusionList.Current.Contains(destination))
        {
            Interlocked.Increment(ref _blocked);
            return Task.FromResult(BlockedResult);
        }
        return _inner.SendAsync(destination, ttl, timeoutMs, payloadSize, dontFragment, source);
    }
}
