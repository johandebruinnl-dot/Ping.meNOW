using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PingMeNow.Core.Net;

/// <summary>How a device is measured: an ICMP echo ("ping"), or a check of one TCP or UDP port.</summary>
public enum ProbeKind : byte { Icmp, Tcp, Udp }

/// <summary>
/// What the user asked to measure, as one piece of text: a host, or a port on a host.
///
/// <code>
/// core-sw1.example.net        ping (ICMP)
/// 10.0.0.5:5080               TCP port 5080        (also tcp://10.0.0.5:5080)
/// udp://10.0.0.5:5080         UDP port 5080
/// [2001:db8::1]:443           TCP port on an IPv6 address
/// </code>
///
/// <see cref="ToString"/> gives the one spelling the app stores and compares, so "the same check"
/// is always the same text. The ping of a host and each port check on it are different devices.
/// </summary>
public readonly record struct Endpoint(string Host, ProbeKind Kind, int Port)
{
    public bool IsPort => Kind != ProbeKind.Icmp;

    private string HostText => Host.Contains(':') ? $"[{Host}]" : Host;

    public override string ToString() => Kind switch
    {
        ProbeKind.Tcp => $"{HostText}:{Port}",
        ProbeKind.Udp => $"udp://{HostText}:{Port}",
        _ => Host,
    };

    /// <summary>"TCP 5080", "UDP 53", or "ping".</summary>
    public string Describe() => Kind switch { ProbeKind.Tcp => $"TCP {Port}", ProbeKind.Udp => $"UDP {Port}", _ => "ping" };

    /// <summary>
    /// Reads a host or a port on a host. Things people paste along are dropped: a URL scheme other
    /// than tcp:// or udp://, a path, quotes. False when the text is neither.
    /// </summary>
    public static bool TryParse(string? text, out Endpoint endpoint)
    {
        endpoint = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim().Trim('"', '\'', '<', '>');

        ProbeKind? kind = null;
        int scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0)
        {
            string name = s[..scheme];
            if (name.Equals("tcp", StringComparison.OrdinalIgnoreCase)) kind = ProbeKind.Tcp;
            else if (name.Equals("udp", StringComparison.OrdinalIgnoreCase)) kind = ProbeKind.Udp;
            s = s[(scheme + 3)..];
        }
        int slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash]; // a path, or the slash that ends a URL

        string host;
        string? portText = null;
        if (s.StartsWith('['))
        {
            int end = s.IndexOf(']');
            if (end < 0) return false;
            host = s[1..end];
            string rest = s[(end + 1)..];
            if (rest.StartsWith(':')) portText = rest[1..];
            else if (rest.Length > 0) return false;
        }
        else if (s.Count(c => c == ':') == 1)
        {
            int colon = s.IndexOf(':');
            host = s[..colon];
            portText = s[(colon + 1)..];
        }
        else host = s; // no colon, or a bare IPv6 address

        host = host.Trim().TrimEnd('.');
        if (!TargetParser.IsBareHost(host)) return false;

        int port = 0;
        if (portText is not null)
        {
            if (!int.TryParse(portText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535) return false;
            kind ??= ProbeKind.Tcp; // host:port without saying which means TCP, as in a URL
        }
        else if (kind is not null) return false; // tcp:// or udp:// needs a port

        endpoint = new Endpoint(host, kind ?? ProbeKind.Icmp, port);
        return true;
    }

    /// <summary>Like <see cref="TryParse"/>, but text that is not understood counts as a host to ping, as it always did.</summary>
    public static Endpoint Parse(string text) => TryParse(text, out var e) ? e : new Endpoint(text.Trim(), ProbeKind.Icmp, 0);

    /// <summary>
    /// Reads a port the way it is typed on its own: "5080" (TCP), "tcp/5080", "5080/tcp", "udp/53",
    /// "53/udp", also with a colon instead of the slash.
    /// </summary>
    public static bool TryParsePort(string? text, out ProbeKind kind, out int port)
    {
        kind = ProbeKind.Tcp;
        port = 0;
        string s = (text ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return false;
        string number = s;
        foreach (var (name, k) in new[] { ("tcp", ProbeKind.Tcp), ("udp", ProbeKind.Udp) })
        {
            if (s.StartsWith(name + "/") || s.StartsWith(name + ":")) { kind = k; number = s[(name.Length + 1)..]; break; }
            if (s.EndsWith("/" + name)) { kind = k; number = s[..^(name.Length + 1)]; break; }
        }
        return int.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;
    }

    /// <summary>The host in a piece of text, whether it names a port or not.</summary>
    public static string HostOf(string? text) => TryParse(text, out var e) ? e.Host : (text ?? "").Trim();
}

/// <summary>What a port check found.</summary>
public enum PortState : byte
{
    Unknown,
    /// <summary>TCP: the connection was accepted. UDP: something answered.</summary>
    Open,
    /// <summary>The host answered that nothing listens there (TCP reset, or ICMP "port unreachable" for UDP).</summary>
    Closed,
    /// <summary>Nothing came back in time. For TCP that is a failure; for UDP it cannot be told apart from a service that simply stays silent.</summary>
    NoAnswer,
    /// <summary>No route to the host.</summary>
    Unreachable,
    Error,
    /// <summary>Nothing was sent: the host is on the never-ping list.</summary>
    Blocked,
}

/// <summary>Outcome of one port check. <see cref="RttMs"/> is NaN unless the port is open.</summary>
public readonly record struct PortResult(PortState State, double RttMs)
{
    public static PortResult Of(PortState state) => new(state, double.NaN);
}

public interface IPortProber
{
    /// <summary>Checks one port once and completes when it is answered, refused, or the time is up.</summary>
    Task<PortResult> ProbePortAsync(IPAddress address, int port, bool udp, int timeoutMs, IPAddress? source);
}

/// <summary>
/// Port checks with ordinary sockets, so no administrator rights are needed.
///
/// TCP: one connection attempt; the time until it is accepted is the latency. No data is sent, and
/// the connection is closed with a reset, so nothing lingers on either side however many checks run.
///
/// UDP has no handshake. A datagram is sent, and then one of three things happens: something answers
/// (open, with a latency), the host answers "port unreachable" (closed), or nothing comes back, which
/// is what both a filtered port and a service that ignores the datagram look like. For DNS, NTP and
/// SIP a proper request is sent, so those services do answer.
/// </summary>
public sealed class SocketPortProber : IPortProber
{
    public static SocketPortProber Shared { get; } = new();

    public Task<PortResult> ProbePortAsync(IPAddress address, int port, bool udp, int timeoutMs, IPAddress? source)
    {
        // The last line of defence, as in the ICMP prober: nothing goes to a host on the never-ping list.
        if (ExclusionList.Current.Contains(address)) return Task.FromResult(PortResult.Of(PortState.Blocked));
        return udp ? UdpAsync(address, port, timeoutMs, source) : TcpAsync(address, port, timeoutMs, source);
    }

    private static async Task<PortResult> TcpAsync(IPAddress address, int port, int timeoutMs, IPAddress? source)
    {
        Socket? socket = null;
        try
        {
            socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            socket.LingerState = new LingerOption(true, 0); // closing resets the connection: no waiting state, no used-up local port
            SingleAttempt(socket, timeoutMs);
            if (source is not null && source.AddressFamily == address.AddressFamily) socket.Bind(new IPEndPoint(source, 0));

            using var cts = new CancellationTokenSource(Math.Max(timeoutMs, 50));
            long start = Stopwatch.GetTimestamp();
            await socket.ConnectAsync(new IPEndPoint(address, port), cts.Token).ConfigureAwait(false);
            return new PortResult(PortState.Open, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        catch (OperationCanceledException)
        {
            return PortResult.Of(PortState.NoAnswer);
        }
        catch (SocketException ex)
        {
            return PortResult.Of(Classify(ex.SocketErrorCode));
        }
        catch (Exception)
        {
            return PortResult.Of(PortState.Error);
        }
        finally
        {
            try { socket?.Dispose(); } catch (Exception) { }
        }
    }

    /// <summary>
    /// Tells Windows not to repeat the connection request. By default it quietly tries again when
    /// the first request is lost or refused, which would hide a lost packet behind a "latency" of a
    /// second or more, and makes a refused port take two seconds to report. One check is one request:
    /// refused is known at once, and a lost request is a lost sample, as with a ping.
    /// </summary>
    private static void SingleAttempt(Socket socket, int timeoutMs)
    {
        try
        {
            // SIO_TCP_INITIAL_RTO with TCP_INITIAL_RTO_PARAMETERS { Rtt, MaxSynRetransmissions = none }.
            // Rtt is how long Windows waits for the answer to the first request; it is set to the time
            // limit of the check, so a slow answer within the limit still counts.
            const int SioTcpInitialRto = unchecked((int)0x98000011);
            ushort wait = (ushort)Math.Clamp(timeoutMs, 300, 60000);
            socket.IOControl(SioTcpInitialRto, new byte[] { (byte)wait, (byte)(wait >> 8), 0xFE, 0x00 }, null);
        }
        catch (Exception)
        {
            // not offered by this Windows version: the check still works, a refusal just takes longer to arrive
        }
    }

    private static async Task<PortResult> UdpAsync(IPAddress address, int port, int timeoutMs, IPAddress? source)
    {
        Socket? socket = null;
        try
        {
            socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            if (source is not null && source.AddressFamily == address.AddressFamily) socket.Bind(new IPEndPoint(source, 0));
            // "Connecting" a UDP socket sends nothing. It makes the socket accept answers from this
            // host and port only, and lets Windows report an ICMP "port unreachable" as an error.
            socket.Connect(new IPEndPoint(address, port));
            byte[] payload = UdpPayload.For(port, address, socket.LocalEndPoint as IPEndPoint);
            var buffer = new byte[2048];

            using var cts = new CancellationTokenSource(Math.Max(timeoutMs, 50));
            long start = Stopwatch.GetTimestamp();
            await socket.SendAsync(payload, SocketFlags.None, cts.Token).ConfigureAwait(false);
            try
            {
                await socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token).ConfigureAwait(false);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
            {
                // an answer longer than the buffer is still an answer
            }
            return new PortResult(PortState.Open, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        catch (OperationCanceledException)
        {
            return PortResult.Of(PortState.NoAnswer);
        }
        catch (SocketException ex)
        {
            // "connection reset" on a UDP socket is how Windows passes on "port unreachable"
            return PortResult.Of(ex.SocketErrorCode == SocketError.ConnectionReset ? PortState.Closed : Classify(ex.SocketErrorCode));
        }
        catch (Exception)
        {
            return PortResult.Of(PortState.Error);
        }
        finally
        {
            try { socket?.Dispose(); } catch (Exception) { }
        }
    }

    private static PortState Classify(SocketError error) => error switch
    {
        SocketError.ConnectionRefused => PortState.Closed,
        SocketError.TimedOut => PortState.NoAnswer,
        SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.HostDown or SocketError.NetworkDown
            or SocketError.AddressNotAvailable => PortState.Unreachable,
        _ => PortState.Error,
    };
}

/// <summary>
/// What is sent to a UDP port. Most UDP services ignore a datagram they do not understand, so for
/// the common ones a small, valid request of their own protocol is sent: they answer it, which gives
/// a latency. Any other port gets an empty datagram.
/// </summary>
public static class UdpPayload
{
    public static byte[] For(int port, IPAddress address, IPEndPoint? local) => port switch
    {
        53 => Dns(),
        123 => Ntp(),
        5060 or 5080 => Sip(address, port, local),
        _ => Array.Empty<byte>(),
    };

    /// <summary>What kind of request a port gets, for the user ("a DNS query", …), or null for an empty datagram.</summary>
    public static string? Describe(int port) => port switch
    {
        53 => "a DNS query",
        123 => "an NTP request",
        5060 or 5080 => "a SIP OPTIONS request",
        _ => null,
    };

    /// <summary>A standard query for the name servers of the root: every DNS server answers it, if only to refuse.</summary>
    private static byte[] Dns()
    {
        ushort id = (ushort)Random.Shared.Next(1, 65535);
        return new byte[] { (byte)(id >> 8), (byte)id, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x01 };
    }

    /// <summary>An NTP client request (version 4, mode 3).</summary>
    private static byte[] Ntp()
    {
        var packet = new byte[48];
        packet[0] = 0x23;
        return packet;
    }

    /// <summary>A SIP OPTIONS request, the usual "are you there" of SIP. Any reply, even an error, shows the service is up.</summary>
    private static byte[] Sip(IPAddress address, int port, IPEndPoint? local)
    {
        string host = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
        string me = local is null ? "127.0.0.1" : local.Address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{local.Address}]" : local.Address.ToString();
        int myPort = local?.Port ?? 5060;
        string tag = Random.Shared.Next(0x100000, 0xFFFFFF).ToString("x");
        string text =
            $"OPTIONS sip:{host}:{port} SIP/2.0\r\n" +
            $"Via: SIP/2.0/UDP {me}:{myPort};branch=z9hG4bK{tag}{Random.Shared.Next(1000, 9999)};rport\r\n" +
            "Max-Forwards: 70\r\n" +
            $"From: <sip:ping@{me}>;tag={tag}\r\n" +
            $"To: <sip:{host}:{port}>\r\n" +
            $"Call-ID: {Guid.NewGuid():N}@{me}\r\n" +
            "CSeq: 1 OPTIONS\r\n" +
            $"Contact: <sip:ping@{me}:{myPort}>\r\n" +
            "Accept: application/sdp\r\n" +
            $"User-Agent: {AppInfo.CodeName}\r\n" +
            "Content-Length: 0\r\n\r\n";
        return Encoding.ASCII.GetBytes(text);
    }
}
