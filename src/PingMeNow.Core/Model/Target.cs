using System.Net;
using PingMeNow.Core.Net;

namespace PingMeNow.Core.Model;

public enum TargetState { Starting, Resolving, Running, Paused, ResolveFailed, Excluded }

public sealed record RouteChange(DateTime TimeUtc, int Hop, IPAddress? OldAddress, IPAddress NewAddress);

public sealed class Comment
{
    public DateTime TimeUtc { get; set; }
    public string Text { get; set; } = "";
}

/// <summary>Everything recorded for one TTL / hop number on the way to a target.</summary>
public sealed class HopData
{
    public HopData(int ttl, long startIndex)
    {
        Ttl = ttl;
        Samples = new ChunkedBuffer<float>(Sample.None, startIndex);
    }

    public int Ttl { get; }
    public ChunkedBuffer<float> Samples { get; }
    /// <summary>The router that most recently answered at this hop.</summary>
    public IPAddress? Address { get; internal set; }
    public ProbeStatus LastStatus { get; internal set; } = ProbeStatus.TimedOut;
    /// <summary>Every address change at this hop, oldest first (cycle index at which it was first seen).</summary>
    public List<(long Index, IPAddress Address)> AddressHistory { get; } = new();
    public HashSet<IPAddress> SeenAddresses { get; } = new();
    /// <summary>Cycles in a row in which this hop's sample was borrowed from another target.</summary>
    internal int ShareStreak;

    /// <summary>The address that was answering at this hop at the given cycle index.</summary>
    public IPAddress? AddressAt(long index)
    {
        IPAddress? result = null;
        foreach (var (i, a) in AddressHistory)
        {
            if (i > index) break;
            result = a;
        }
        return result ?? (AddressHistory.Count > 0 ? AddressHistory[0].Address : null);
    }
}

/// <summary>
/// One monitored device. Holds its configuration plus all measurements. Everything below
/// "guarded by Sync" must only be touched while holding <see cref="Sync"/>.
/// </summary>
public sealed class Target
{
    public Target(string host, Guid? id = null)
    {
        Endpoint = Endpoint.Parse(host);
        // A port check is always stored in the one standard spelling, so the same check is the same text.
        Host = Endpoint.IsPort ? Endpoint.ToString() : host.Trim();
        Id = id ?? Guid.NewGuid();
    }

    public Guid Id { get; }
    /// <summary>
    /// What is measured, as text: the host name or address as the user entered it, or a port on it
    /// ("10.0.0.5:5080", "udp://10.0.0.5:5080"). This is the device's identity: the ping of a host
    /// and each port check on that host are separate devices.
    /// </summary>
    public string Host { get; }
    /// <summary>The same, taken apart: host, kind of check, port.</summary>
    public Endpoint Endpoint { get; }
    /// <summary>The host alone, without a port: what is looked up and what the never-ping list judges.</summary>
    public string HostName => Endpoint.Host;
    public ProbeKind Probe => Endpoint.Kind;
    public int Port => Endpoint.Port;
    /// <summary>True for a TCP or UDP port check. Those measure the port only; there is no route to trace.</summary>
    public bool IsPortCheck => Endpoint.IsPort;
    public string Label { get; set; } = "";
    public string DisplayName => string.IsNullOrWhiteSpace(Label) ? Host : Label;

    public volatile int IntervalMs = 2500;
    private volatile bool _finalHopOnly;

    /// <summary>When set, only the destination is measured; the route is not traced. Always the case for a port check.</summary>
    public bool FinalHopOnly
    {
        get => _finalHopOnly || Endpoint.IsPort;
        set => _finalHopOnly = value;
    }

    private volatile bool _paused;
    private readonly object _pauseGate = new();
    private TaskCompletionSource<bool>? _resumed;

    /// <summary>While set, nothing is sent to this device.</summary>
    public bool Paused
    {
        get => _paused;
        set
        {
            TaskCompletionSource<bool>? waiting = null;
            lock (_pauseGate)
            {
                _paused = value;
                if (!value) { waiting = _resumed; _resumed = null; }
            }
            waiting?.TrySetResult(true);
        }
    }

    private volatile bool _excluded;

    /// <summary>
    /// True while the device is on the never-ping list (by what was typed, or by the address the name
    /// turned out to have). Nothing is sent to it and its name is not looked up, paused or not.
    /// </summary>
    public bool Excluded
    {
        get => _excluded;
        internal set => _excluded = value;
    }

    /// <summary>True when the device is really being measured: not paused and not excluded.</summary>
    public bool IsActive => !_paused && !_excluded;

    /// <summary>Completes when the device is no longer paused, so a paused device costs nothing while it waits.</summary>
    internal Task WhenResumed()
    {
        lock (_pauseGate)
        {
            if (!_paused) return Task.CompletedTask;
            return (_resumed ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    public readonly object Sync = new();

    // ---- guarded by Sync ----
    public IPAddress? Address { get; internal set; }
    public TargetState State { get; internal set; } = TargetState.Starting;
    public string? Error { get; internal set; }
    /// <summary>What the latest port check found (port checks only).</summary>
    public PortState LastPortState { get; internal set; }
    /// <summary>
    /// True once the port has answered at least once. It decides what silence from a UDP port means:
    /// from a port that has never answered it says nothing (the service may simply ignore the
    /// request), but from one that used to answer it is a failure.
    /// </summary>
    public bool HasAnswered { get; set; }

    /// <summary>UTC ticks at which each measurement cycle started.</summary>
    public ChunkedBuffer<long> Times { get; } = new(0);
    /// <summary>The destination's result for each cycle, whatever hop number it sits at.</summary>
    public ChunkedBuffer<float> Final { get; } = new(Sample.None);
    /// <summary>Per-hop series, index = TTL - 1.</summary>
    public List<HopData> Hops { get; } = new();
    /// <summary>Hop number at which the destination answers; 0 while unknown.</summary>
    public int DestinationHop { get; internal set; }
    /// <summary>Highest hop number that has answered recently (used when the destination itself is silent).</summary>
    public int LastRespondingHop { get; internal set; }
    public List<RouteChange> RouteChanges { get; } = new();
    public List<Comment> Comments { get; } = new();
    /// <summary>Hop numbers whose timeline the user pinned open.</summary>
    public SortedSet<int> PinnedHops { get; } = new();
    /// <summary>Increments whenever data changes; lets the UI skip redundant work.</summary>
    public int Version { get; internal set; }

    // engine bookkeeping (guarded by Sync)
    internal int SweepsWithoutReply;
    internal int ConsecutiveFinalLost;
    internal int CyclesSinceSweep;
    internal bool ForceSweep = true;
    internal long LastResolveTicks;
    internal CancellationTokenSource? Cancellation;

    /// <summary>
    /// Number of hop rows worth showing: up to the destination, or the last router that answers.
    /// None while the target is ping-only, whatever was traced before.
    /// </summary>
    public int VisibleHopCount =>
        FinalHopOnly ? 0 : DestinationHop > 0 ? Math.Min(DestinationHop, Hops.Count) : Math.Min(LastRespondingHop, Hops.Count);

    /// <summary>
    /// Converts a time span to the half-open range of cycle indexes whose start time falls inside it.
    /// Call while holding <see cref="Sync"/>.
    /// </summary>
    public (long From, long To) IndexRange(long fromTicks, long toTicks)
    {
        return (LowerBound(fromTicks), LowerBound(toTicks));
    }

    /// <summary>First index whose time is &gt;= <paramref name="ticks"/> (or End).</summary>
    public long LowerBound(long ticks)
    {
        long lo = Times.First, hi = Times.End;
        // Skip the unfilled lead-in of the first chunk (time 0).
        while (lo < hi)
        {
            long mid = lo + (hi - lo) / 2;
            if (Times.Get(mid) < ticks) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    /// <summary>Drops samples older than the cut-off. Call while holding <see cref="Sync"/>.</summary>
    public void TrimBefore(long ticks)
    {
        long index = LowerBound(ticks);
        if (index - Times.First < ChunkedBuffer<long>.ChunkSize) return;
        Times.TrimBefore(index);
        Final.TrimBefore(index);
        foreach (var hop in Hops)
        {
            hop.Samples.TrimBefore(index);
            while (hop.AddressHistory.Count > 1 && hop.AddressHistory[1].Index <= Times.First) hop.AddressHistory.RemoveAt(0);
        }
        long first = Times.Get(Times.First);
        RouteChanges.RemoveAll(r => r.TimeUtc.Ticks < first && RouteChanges.Count > 200);
    }

    public long ApproximateBytes()
    {
        lock (Sync)
        {
            long bytes = Times.ApproximateBytes(8) + Final.ApproximateBytes(4);
            foreach (var hop in Hops) bytes += hop.Samples.ApproximateBytes(4);
            return bytes;
        }
    }
}
