using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PingMeNow.Core.Net;

public enum ProbeStatus : byte
{
    /// <summary>Echo reply from the destination itself.</summary>
    Reply,
    /// <summary>A router on the path answered "time exceeded" (the probe's TTL ran out there).</summary>
    TtlExpired,
    TimedOut,
    /// <summary>A router answered "destination unreachable", or there is no local route.</summary>
    Unreachable,
    PacketTooBig,
    Error,
    /// <summary>Nothing was sent: the destination is on the never-ping list.</summary>
    Blocked,
}

/// <summary>Outcome of one probe packet. <see cref="RttMs"/> is NaN unless something answered.</summary>
public readonly record struct ProbeResult(ProbeStatus Status, IPAddress? Address, double RttMs, uint NativeStatus)
{
    public bool Responded => Status is ProbeStatus.Reply or ProbeStatus.TtlExpired;
}

public interface IProber
{
    /// <summary>Sends one probe with the given TTL / hop limit and completes when it is answered or times out.</summary>
    Task<ProbeResult> SendAsync(IPAddress destination, int ttl, int timeoutMs, int payloadSize, bool dontFragment, IPAddress? source);
}

/// <summary>
/// ICMP echo prober built on the Windows ICMP API (iphlpapi). It needs no administrator rights,
/// supports TTL-limited probes for IPv4 and IPv6, and never blocks a thread while waiting for a reply.
/// </summary>
public sealed class IcmpProber : IProber
{
    public static IcmpProber Shared { get; } = new();

    public Task<ProbeResult> SendAsync(IPAddress destination, int ttl, int timeoutMs, int payloadSize, bool dontFragment, IPAddress? source)
        // The last line of defence: whoever asks, no packet leaves for a host on the never-ping list.
        => ExclusionList.Current.Contains(destination)
            ? Task.FromResult(GuardedProber.BlockedResult)
            : IcmpOperation.Start(destination, ttl, timeoutMs, payloadSize, dontFragment, source);
}

/// <summary>
/// One in-flight echo request: an ICMP handle, an event the kernel signals on completion, and the
/// unmanaged request / reply buffers. Instances are pooled, so steady-state probing allocates almost nothing.
/// </summary>
internal sealed unsafe class IcmpOperation
{
    private const int ErrorIoPending = 997;
    private const int ReplySlack = 256;      // reply header + ICMP error payload + IO_STATUS_BLOCK
    private const int SafetyMarginMs = 5000; // how long past the timeout we wait before giving up on the kernel

    private const int Idle = 0, Pending = 1, Completing = 2;

    private static readonly ConcurrentBag<IcmpOperation> Pool4 = new();
    private static readonly ConcurrentBag<IcmpOperation> Pool6 = new();
    private static readonly WaitOrTimerCallback SignalCallback =
        static (state, timedOut) => ((IcmpOperation)state!).OnSignaled(timedOut);

    private readonly bool _v6;
    private readonly nint _handle;
    private readonly AutoResetEvent _event = new(false);
    private byte* _request;
    private int _requestCapacity;
    private byte* _reply;
    private int _replyCapacity;
    private RegisteredWaitHandle? _wait;
    private TaskCompletionSource<ProbeResult>? _tcs;
    private int _state;

    private IcmpOperation(bool v6)
    {
        _v6 = v6;
        _handle = v6 ? IcmpNative.Icmp6CreateFile() : IcmpNative.IcmpCreateFile();
        if (_handle == 0 || _handle == -1)
            throw new InvalidOperationException("Could not open the Windows ICMP service (error " + Marshal.GetLastPInvokeError() + ").");
    }

    internal static Task<ProbeResult> Start(IPAddress destination, int ttl, int timeoutMs, int payloadSize, bool dontFragment, IPAddress? source)
    {
        bool v6 = destination.AddressFamily == AddressFamily.InterNetworkV6;
        if (!v6 && destination.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("Only IPv4 and IPv6 destinations are supported.", nameof(destination));

        IcmpOperation? op;
        try
        {
            if (!(v6 ? Pool6 : Pool4).TryTake(out op)) op = new IcmpOperation(v6);
        }
        catch (Exception)
        {
            return Task.FromResult(new ProbeResult(ProbeStatus.Error, null, double.NaN, 0));
        }
        return op.Send(destination, ttl, Math.Clamp(timeoutMs, 50, 60000), Math.Clamp(payloadSize, 0, 65000), dontFragment, source);
    }

    private Task<ProbeResult> Send(IPAddress destination, int ttl, int timeoutMs, int payloadSize, bool dontFragment, IPAddress? source)
    {
        EnsureBuffers(payloadSize);

        var tcs = new TaskCompletionSource<ProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _tcs = tcs;
        Volatile.Write(ref _state, Pending);
        // Register before sending so the completion can never be missed.
        _wait = ThreadPool.UnsafeRegisterWaitForSingleObject(_event, SignalCallback, this, timeoutMs + SafetyMarginMs, executeOnlyOnce: true);

        var options = new IcmpNative.IpOptionInformation
        {
            Ttl = (byte)Math.Clamp(ttl, 1, 255),
            Flags = dontFragment && !_v6 ? IcmpNative.IpFlagDontFragment : (byte)0,
        };
        nint evt = _event.SafeWaitHandle.DangerousGetHandle();
        uint ret;

        if (!_v6)
        {
            uint src = source is { AddressFamily: AddressFamily.InterNetwork } ? ToIPv4(source) : 0;
            ret = IcmpNative.IcmpSendEcho2Ex(_handle, evt, 0, 0, src, ToIPv4(destination),
                _request, (ushort)payloadSize, &options, _reply, (uint)_replyCapacity, (uint)timeoutMs);
        }
        else
        {
            byte* src = stackalloc byte[IcmpNative.SockAddrIn6Size];
            byte* dst = stackalloc byte[IcmpNative.SockAddrIn6Size];
            WriteSockAddr6(src, source is { AddressFamily: AddressFamily.InterNetworkV6 } ? source : IPAddress.IPv6Any);
            WriteSockAddr6(dst, destination);
            ret = IcmpNative.Icmp6SendEcho2(_handle, evt, 0, 0, src, dst,
                _request, (ushort)payloadSize, &options, _reply, (uint)_replyCapacity, (uint)timeoutMs);
        }
        int error = Marshal.GetLastPInvokeError();

        if (ret == 0 && error == ErrorIoPending)
            return tcs.Task; // normal path: the kernel signals _event when the reply (or timeout) arrives

        // Finished or failed before returning.
        if (Interlocked.CompareExchange(ref _state, Completing, Pending) == Pending)
        {
            if (ret != 0)
            {
                // Completed synchronously; the event may also be signalled, so do not reuse this instance.
                Complete(ParseReply(), reusable: false);
            }
            else
            {
                uint code = (uint)error;
                Complete(new ProbeResult(MapStatus(code, sendFailure: true), null, double.NaN, code), reusable: true);
            }
        }
        return tcs.Task;
    }

    private void OnSignaled(bool waitTimedOut)
    {
        if (Interlocked.CompareExchange(ref _state, Completing, Pending) != Pending) return;

        if (waitTimedOut)
        {
            // The kernel never signalled us. Abandon the request; closing the handle cancels it.
            Complete(new ProbeResult(ProbeStatus.TimedOut, null, double.NaN, IcmpNative.IpReqTimedOut), reusable: false);
            return;
        }
        Complete(ParseReply(), reusable: true);
    }

    private void Complete(ProbeResult result, bool reusable)
    {
        var tcs = _tcs!;
        _tcs = null;
        _wait?.Unregister(null);
        _wait = null;

        if (reusable)
        {
            Volatile.Write(ref _state, Idle);
            (_v6 ? Pool6 : Pool4).Add(this);
        }
        else
        {
            Release();
        }
        tcs.TrySetResult(result);
    }

    private ProbeResult ParseReply()
    {
        uint status;
        uint kernelRtt;
        IPAddress? address = null;

        if (!_v6)
        {
            uint count = IcmpNative.IcmpParseReplies(_reply, (uint)_replyCapacity);
            int parseError = Marshal.GetLastPInvokeError();
            var reply = (IcmpNative.IcmpEchoReply*)_reply;
            status = reply->Status;
            kernelRtt = reply->RoundTripTime;
            if (count == 0 && status == 0) status = parseError != 0 ? (uint)parseError : IcmpNative.IpReqTimedOut;
            if (reply->Address != 0) address = new IPAddress(reply->Address);
        }
        else
        {
            uint count = IcmpNative.Icmp6ParseReplies(_reply, (uint)_replyCapacity);
            int parseError = Marshal.GetLastPInvokeError();
            var reply = (IcmpNative.Icmp6EchoReply*)_reply;
            status = reply->Status;
            kernelRtt = reply->RoundTripTime;
            if (count == 0 && status == 0) status = parseError != 0 ? (uint)parseError : IcmpNative.IpReqTimedOut;
            var bytes = new ReadOnlySpan<byte>(reply->Address, 16);
            if (bytes.IndexOfAnyExcept((byte)0) >= 0) address = new IPAddress(bytes, reply->ScopeId);
        }

        ProbeStatus mapped = MapStatus(status, sendFailure: false);
        if (mapped == ProbeStatus.TimedOut) return new ProbeResult(mapped, null, double.NaN, status);

        // Round-trip time comes from the Windows network stack, which reports whole milliseconds.
        // Timing the API call ourselves would be finer-grained but adds 0.5-1.5 ms of user-mode
        // overhead per probe (measured against loopback), so the kernel figure is the honest one.
        double rtt = mapped is ProbeStatus.Reply or ProbeStatus.TtlExpired ? kernelRtt : double.NaN;
        return new ProbeResult(mapped, address, rtt, status);
    }

    private static ProbeStatus MapStatus(uint status, bool sendFailure) => status switch
    {
        0 => sendFailure ? ProbeStatus.Error : ProbeStatus.Reply,
        IcmpNative.IpTtlExpiredTransit or IcmpNative.IpTtlExpiredReassem or IcmpNative.IpTimeExceeded => ProbeStatus.TtlExpired,
        IcmpNative.IpReqTimedOut => ProbeStatus.TimedOut,
        IcmpNative.IpPacketTooBig => ProbeStatus.PacketTooBig,
        >= 11002 and <= 11005 => ProbeStatus.Unreachable,
        IcmpNative.IpBadDestination or IcmpNative.IpDestUnreachable or IcmpNative.IpBadRoute => ProbeStatus.Unreachable,
        1231 or 1232 => ProbeStatus.Unreachable, // ERROR_NETWORK_UNREACHABLE / ERROR_HOST_UNREACHABLE
        _ => ProbeStatus.Error,
    };

    private void EnsureBuffers(int payloadSize)
    {
        if (_request == null || payloadSize > _requestCapacity)
        {
            if (_request != null) NativeMemory.Free(_request);
            _requestCapacity = Math.Max(payloadSize, 64);
            _request = (byte*)NativeMemory.Alloc((nuint)_requestCapacity);
            for (int i = 0; i < _requestCapacity; i++) _request[i] = (byte)('a' + i % 23);
        }
        int needed = payloadSize + ReplySlack;
        if (_reply == null || needed > _replyCapacity)
        {
            if (_reply != null) NativeMemory.Free(_reply);
            _replyCapacity = needed;
            _reply = (byte*)NativeMemory.AllocZeroed((nuint)_replyCapacity);
        }
    }

    private void Release()
    {
        IcmpNative.IcmpCloseHandle(_handle); // cancels anything still pending before the buffers go away
        if (_request != null) { NativeMemory.Free(_request); _request = null; }
        if (_reply != null) { NativeMemory.Free(_reply); _reply = null; }
        _event.Dispose();
    }

    private static uint ToIPv4(IPAddress address)
    {
        Span<byte> b = stackalloc byte[4];
        address.TryWriteBytes(b, out _);
        return BitConverter.ToUInt32(b);
    }

    private static void WriteSockAddr6(byte* p, IPAddress address)
    {
        new Span<byte>(p, IcmpNative.SockAddrIn6Size).Clear();
        *(ushort*)p = (ushort)AddressFamily.InterNetworkV6; // sin6_family
        address.TryWriteBytes(new Span<byte>(p + 8, 16), out _); // sin6_addr
        *(uint*)(p + 24) = address.IsIPv6LinkLocal || address.IsIPv6SiteLocal ? (uint)address.ScopeId : 0; // sin6_scope_id
    }
}

internal static unsafe partial class IcmpNative
{
    internal const byte IpFlagDontFragment = 0x2;
    internal const int SockAddrIn6Size = 28;

    internal const uint IpPacketTooBig = 11009;
    internal const uint IpReqTimedOut = 11010;
    internal const uint IpBadRoute = 11012;
    internal const uint IpTtlExpiredTransit = 11013;
    internal const uint IpTtlExpiredReassem = 11014;
    internal const uint IpBadDestination = 11018;
    internal const uint IpDestUnreachable = 11040;
    internal const uint IpTimeExceeded = 11041;

    [StructLayout(LayoutKind.Sequential)]
    internal struct IpOptionInformation
    {
        public byte Ttl;
        public byte Tos;
        public byte Flags;
        public byte OptionsSize;
        public nint OptionsData;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IcmpEchoReply
    {
        public uint Address;
        public uint Status;
        public uint RoundTripTime;
        public ushort DataSize;
        public ushort Reserved;
        public nint Data;
        public IpOptionInformation Options;
    }

    /// <summary>ICMPV6_ECHO_REPLY: a byte-packed IPV6_ADDRESS_EX (26 bytes) followed by two aligned ULONGs.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 36)]
    internal struct Icmp6EchoReply
    {
        [FieldOffset(0)] public ushort Port;
        [FieldOffset(2)] public uint FlowInfo;
        [FieldOffset(6)] public fixed byte Address[16];
        [FieldOffset(22)] public uint ScopeId;
        [FieldOffset(28)] public uint Status;
        [FieldOffset(32)] public uint RoundTripTime;
    }

    [LibraryImport("iphlpapi.dll", SetLastError = true)]
    internal static partial nint IcmpCreateFile();

    [LibraryImport("iphlpapi.dll", SetLastError = true)]
    internal static partial nint Icmp6CreateFile();

    [LibraryImport("iphlpapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IcmpCloseHandle(nint icmpHandle);

    [LibraryImport("iphlpapi.dll", SetLastError = true)]
    internal static partial uint IcmpSendEcho2Ex(nint icmpHandle, nint eventHandle, nint apcRoutine, nint apcContext,
        uint sourceAddress, uint destinationAddress, byte* requestData, ushort requestSize,
        IpOptionInformation* requestOptions, byte* replyBuffer, uint replySize, uint timeout);

    [LibraryImport("iphlpapi.dll", SetLastError = true)]
    internal static partial uint Icmp6SendEcho2(nint icmpHandle, nint eventHandle, nint apcRoutine, nint apcContext,
        byte* sourceAddress, byte* destinationAddress, byte* requestData, ushort requestSize,
        IpOptionInformation* requestOptions, byte* replyBuffer, uint replySize, uint timeout);

    [LibraryImport("iphlpapi.dll", SetLastError = true)]
    internal static partial uint IcmpParseReplies(byte* replyBuffer, uint replySize);

    [LibraryImport("iphlpapi.dll", SetLastError = true)]
    internal static partial uint Icmp6ParseReplies(byte* replyBuffer, uint replySize);
}
