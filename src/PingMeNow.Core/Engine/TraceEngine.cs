using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;

namespace PingMeNow.Core.Engine;

/// <summary>
/// Runs the measurements. Each target gets a fixed-clock loop; every cycle sends one probe per hop
/// (TTL 1..destination), so a cycle is both a traceroute and one latency sample for every hop.
/// Replies are written into the cycle's slot whenever they arrive, so a slow or lost packet never
/// delays the next cycle.
/// </summary>
public sealed class TraceEngine : IDisposable
{
    private const int FinalProbeTtl = 128;
    private const long ReResolveTicks = 10 * TimeSpan.TicksPerMinute;

    private readonly IProber _prober;
    private readonly IPortProber _ports;
    private readonly object _gate = new();
    private readonly List<Target> _targets = new();
    private const int PausedCheckMs = 2000;
    private const int ResumeSpreadMs = 800;
    private const int ExcludedCheckMs = 1000;
    private long _packetsSent;
    private long _packetsSaved;
    private int _phaseCounter;
    private bool _disposed;

    /// <summary>
    /// Recent answers from routers, keyed by (hop number, router address). Targets whose routes share
    /// their first hops reuse these instead of each sending their own probe - otherwise a long target
    /// list makes the shared routers rate-limit their replies, which looks like packet loss.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int Ttl, IPAddress Router), (long TimeMs, float Value, Target Owner)> _sharedHops = new();
    private const int MaxSharedStreak = 8; // every so often each target still probes the hop itself

    /// <param name="ports">What checks TCP and UDP ports; by default the prober itself when it can, else real sockets.</param>
    public TraceEngine(IProber prober, EngineSettings settings, IPortProber? ports = null)
    {
        _prober = prober;
        _ports = ports ?? prober as IPortProber ?? SocketPortProber.Shared;
        Settings = settings;
    }

    public EngineSettings Settings { get; }
    public long PacketsSent => Interlocked.Read(ref _packetsSent);
    /// <summary>Probes that were not needed because another target had just measured the same router.</summary>
    public long PacketsSaved => Interlocked.Read(ref _packetsSaved);

    /// <summary>Raised on a pool thread after every probe of a cycle has been answered or timed out.</summary>
    public event Action<Target, long>? CycleCompleted;
    /// <summary>Raised on a pool thread when a different router starts answering at a hop.</summary>
    public event Action<Target, RouteChange>? RouteChanged;
    public event Action? TargetsChanged;

    public IReadOnlyList<Target> Targets
    {
        get { lock (_gate) return _targets.ToArray(); }
    }

    public Target? Find(string host)
    {
        lock (_gate) return _targets.FirstOrDefault(t => string.Equals(t.Host, host.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Adds a target and starts measuring it (unless it is paused).</summary>
    public void Add(Target target)
    {
        lock (_gate)
        {
            if (_disposed || _targets.Contains(target)) return;
            NoteEarlierAnswers(target);
            _targets.Add(target);
            var cts = new CancellationTokenSource();
            target.Cancellation = cts;
            _ = Task.Run(() => RunAsync(target, cts.Token));
        }
        TargetsChanged?.Invoke();
    }

    /// <summary>A port check that comes with history (restored, or from the demo) has answered if that history holds a reply.</summary>
    private static void NoteEarlierAnswers(Target t)
    {
        if (!t.IsPortCheck) return;
        lock (t.Sync)
        {
            if (t.HasAnswered) return;
            for (long i = t.Final.End - 1; i >= t.Final.First && i >= 0; i--)
                if (Sample.IsReply(t.Final.Get(i))) { t.HasAnswered = true; return; }
        }
    }

    public void Remove(Target target)
    {
        lock (_gate)
        {
            if (!_targets.Remove(target)) return;
            target.Cancellation?.Cancel();
            target.Cancellation = null;
        }
        TargetsChanged?.Invoke();
    }

    /// <summary>
    /// Works out whether a device is on the never-ping list right now, by what was typed or by the
    /// address already known for it, and records that on the device. Nothing is looked up.
    /// </summary>
    public static bool UpdateExcluded(Target t)
    {
        var list = ExclusionList.Current;
        bool excluded = false;
        if (!list.IsEmpty)
        {
            IPAddress? address;
            lock (t.Sync) address = t.Address;
            excluded = list.Match(t.HostName, address) is not null;
        }
        if (t.Excluded != excluded)
        {
            t.Excluded = excluded;
            lock (t.Sync) t.Version++;
        }
        return excluded;
    }

    /// <summary>Call after the never-ping list changed: every device is checked against it at once.</summary>
    public void RefreshExclusions()
    {
        foreach (var t in Targets) UpdateExcluded(t);
    }

    /// <summary>Makes the next cycle re-trace the whole route (after a settings or mode change).</summary>
    public static void RequestRetrace(Target target)
    {
        lock (target.Sync) { target.ForceSweep = true; target.SweepsWithoutReply = 0; }
    }

    /// <summary>Switches a target between tracing every hop and pinging only the destination.</summary>
    public static void SetFinalHopOnly(Target target, bool finalHopOnly)
    {
        if (target.IsPortCheck) return; // a port check has no route to trace
        lock (target.Sync)
        {
            if (target.FinalHopOnly == finalHopOnly) return;
            target.FinalHopOnly = finalHopOnly;
            // The hop rows no longer (or do not yet) describe what is being measured.
            target.DestinationHop = 0;
            target.LastRespondingHop = 0;
            target.ForceSweep = true;
            target.SweepsWithoutReply = 0;
            target.Version++;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var t in _targets) t.Cancellation?.Cancel();
            _targets.Clear();
        }
    }

    // ------------------------------------------------------------------ per-target loop

    private async Task RunAsync(Target t, CancellationToken ct)
    {
        try
        {
            // The first sample is taken right away; after that each target settles on its own phase
            // within the interval, so a long list does not fire all its packets in the same instant.
            double phase = Interlocked.Increment(ref _phaseCounter) * 0.6180339887 % 1.0;
            bool firstCycle = true;
            await Task.Delay(Random.Shared.Next(0, 40), ct).ConfigureAwait(false);
            var clock = Stopwatch.StartNew();
            long due = 0;

            while (!ct.IsCancellationRequested)
            {
                if (t.Paused)
                {
                    // A paused device only waits for its resume signal: a folder of hundreds that has
                    // not been started costs no packets, no lookups and next to no processor time.
                    UpdateExcluded(t);
                    SetState(t, TargetState.Paused);
                    await Task.WhenAny(t.WhenResumed(), Task.Delay(PausedCheckMs, ct)).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!t.Paused)
                    {
                        // Starting a whole folder resumes all its devices at once; spread their first
                        // packets a little and let each settle on its own phase again.
                        await Task.Delay(Random.Shared.Next(0, Math.Clamp(t.IntervalMs, 100, ResumeSpreadMs)), ct).ConfigureAwait(false);
                        firstCycle = true;
                    }
                    due = clock.ElapsedMilliseconds;
                    continue;
                }

                // The never-ping list comes before everything else: an excluded name is not even looked
                // up, and an excluded address gets no packet. Checked on every round, so a change to
                // the list takes effect at once and removing an entry resumes the device.
                if (UpdateExcluded(t))
                {
                    // Excluded only because of the address its name had? Then the name is looked up
                    // again at the usual pace, in case it points somewhere else by now. A device that
                    // is listed by what was typed is never looked up.
                    if (!ExclusionList.Current.ContainsHost(t.HostName) && NeedsResolve(t)) await ResolveAsync(t, ct).ConfigureAwait(false);
                    if (UpdateExcluded(t))
                    {
                        SetState(t, TargetState.Excluded);
                        await Task.Delay(ExcludedCheckMs, ct).ConfigureAwait(false);
                        due = clock.ElapsedMilliseconds;
                        firstCycle = true;
                        continue;
                    }
                }

                if (NeedsResolve(t) && !await ResolveAsync(t, ct).ConfigureAwait(false))
                {
                    await Task.Delay(5000, ct).ConfigureAwait(false);
                    due = clock.ElapsedMilliseconds;
                    continue;
                }

                // A name that is not on the list can still resolve to an address that is.
                if (UpdateExcluded(t))
                {
                    SetState(t, TargetState.Excluded);
                    await Task.Delay(ExcludedCheckMs, ct).ConfigureAwait(false);
                    due = clock.ElapsedMilliseconds;
                    firstCycle = true;
                    continue;
                }

                SetState(t, TargetState.Running);
                // What is measured decides the kind of cycle, before anything else: a port check never
                // sends an ICMP packet, whatever its other settings say.
                if (t.IsPortCheck) RunPortCycle(t);
                else _ = RunCycleAsync(t);

                int interval = Math.Max(t.IntervalMs, 100);
                due += firstCycle ? (long)(interval * (0.5 + phase)) : interval;
                firstCycle = false;
                long now = clock.ElapsedMilliseconds;
                if (due < now - interval) due = now; // fell behind (sleep, debugger): do not send a catch-up burst
                await Task.Delay((int)Math.Max(1, due - now), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void SetState(Target t, TargetState state)
    {
        lock (t.Sync)
        {
            if (t.State == state) return;
            t.State = state;
            t.Version++;
        }
    }

    private static bool NeedsResolve(Target t)
    {
        lock (t.Sync)
        {
            if (t.Address is null) return true;
            // Host names are re-resolved now and then so dynamic DNS changes are followed.
            return !IPAddress.TryParse(t.HostName, out _) && DateTime.UtcNow.Ticks - t.LastResolveTicks > ReResolveTicks;
        }
    }

    private async Task<bool> ResolveAsync(Target t, CancellationToken ct)
    {
        IPAddress? resolved = null;
        string? error = null;
        if (IPAddress.TryParse(t.HostName, out var literal))
        {
            resolved = literal;
        }
        else
        {
            bool first;
            lock (t.Sync) first = t.Address is null;
            if (first) SetState(t, TargetState.Resolving);
            try
            {
                var all = await Dns.GetHostAddressesAsync(t.HostName, ct).ConfigureAwait(false);
                var wanted = Settings.PreferIPv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
                resolved = all.FirstOrDefault(a => a.AddressFamily == wanted)
                           ?? all.FirstOrDefault(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6);
                if (resolved is null) error = "no address for this name";
            }
            catch (OperationCanceledException) { throw; }
            catch (SocketException ex) { error = ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData ? "name not found" : ex.Message; }
            catch (Exception ex) { error = ex.Message; }
        }

        lock (t.Sync)
        {
            t.LastResolveTicks = DateTime.UtcNow.Ticks;
            if (resolved is null)
            {
                if (t.Address is not null) return true; // keep using the last known address
                t.State = TargetState.ResolveFailed;
                t.Error = error;
                t.Version++;
                return false;
            }
            if (!resolved.Equals(t.Address))
            {
                t.Address = resolved;
                t.DestinationHop = 0;
                t.ForceSweep = true;
                t.SweepsWithoutReply = 0;
            }
            t.Error = null;
            t.Version++;
            return true;
        }
    }

    // ------------------------------------------------------------------ one port check

    /// <summary>
    /// One check of a TCP or UDP port: a single probe, whose answer becomes the device's sample.
    /// Open gives a latency. Closed, and for TCP no answer, count as a lost sample. Silence from a
    /// UDP port depends on its past: from a port that has never answered it says nothing (a service
    /// that ignores the datagram and a filtered port look the same), so the sample is "not measured"
    /// and no alert comes of it. From a port that used to answer, silence is a failure like any other.
    /// </summary>
    private void RunPortCycle(Target t)
    {
        var settings = Settings;
        IPAddress destination;
        long index;
        lock (t.Sync)
        {
            if (t.Address is null) return;
            destination = t.Address;
            index = t.Times.End;
            t.Times.Append(DateTime.UtcNow.Ticks);
            t.Final.Append(Sample.Pending);
            foreach (var hop in t.Hops) hop.Samples.Append(Sample.None);
            t.Version++;
        }

        Task<PortResult> task;
        if (ExclusionList.Current.Contains(destination))
        {
            task = Task.FromResult(PortResult.Of(PortState.Blocked));
        }
        else
        {
            Interlocked.Increment(ref _packetsSent);
            try
            {
                task = _ports.ProbePortAsync(destination, t.Port, t.Probe == ProbeKind.Udp, settings.TimeoutMs, settings.ParsedSource);
            }
            catch (Exception)
            {
                task = Task.FromResult(PortResult.Of(PortState.Error));
            }
        }
        task.ContinueWith(static (done, state) =>
        {
            var (engine, target, cycleIndex) = ((TraceEngine, Target, long))state!;
            var result = done.IsCompletedSuccessfully ? done.Result : PortResult.Of(PortState.Error);
            engine.OnPortProbeCompleted(target, cycleIndex, result);
        }, (this, t, index), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void OnPortProbeCompleted(Target t, long index, PortResult result)
    {
        lock (t.Sync)
        {
            if (result.State == PortState.Open) t.HasAnswered = true;
            bool silentUdp = t.Probe == ProbeKind.Udp && result.State == PortState.NoAnswer && !t.HasAnswered;
            if (index >= t.Final.First && index < t.Final.End)
            {
                t.Final.Set(index, result.State switch
                {
                    PortState.Open when !double.IsNaN(result.RttMs) => (float)Math.Max(0, result.RttMs),
                    PortState.Blocked => Sample.None,
                    PortState.NoAnswer when silentUdp => Sample.None,
                    _ => Sample.Lost,
                });
            }
            if (result.State != PortState.Blocked) t.LastPortState = result.State;
            t.Version++;
        }
        // As with pings: no event for a device that was removed or excluded in the meantime.
        if (t.Cancellation is null || t.Excluded || result.State == PortState.Blocked) return;
        CycleCompleted?.Invoke(t, index);
    }

    // ------------------------------------------------------------------ one cycle

    private enum CycleKind { FinalOnly, Known, Sweep, Reduced }

    /// <summary>Collects the results of one cycle; all fields are guarded by the target's lock.</summary>
    private sealed class Cycle
    {
        public long Index;
        public CycleKind Kind;
        public int Remaining;
        public int PlannedDestination;
        public int ReplyTtl;            // lowest TTL at which the destination itself answered
        public float ReplyRtt;
        public float? DirectRtt;        // answer to the full-TTL probe, when one was sent
        public int HighestResponder;
        public ProbeStatus DestinationStatus = ProbeStatus.TimedOut;
        public bool Blocked;            // the destination went on the never-ping list while this cycle was under way
    }

    private async Task RunCycleAsync(Target t)
    {
        var settings = Settings;
        IPAddress destination;
        Cycle cycle;
        int hopCount;
        bool directProbe;
        ulong reused = 0; // bit (ttl - 1) set = this hop's sample was taken from the shared cache

        lock (t.Sync)
        {
            if (t.Address is null) return;
            destination = t.Address;
            cycle = new Cycle { Index = t.Times.End };

            if (t.FinalHopOnly)
            {
                cycle.Kind = CycleKind.FinalOnly;
                hopCount = 0;
                directProbe = true;
            }
            else if (t.DestinationHop > 0 && !t.ForceSweep)
            {
                cycle.Kind = CycleKind.Known;
                hopCount = Math.Min(t.DestinationHop, settings.MaxHops);
                cycle.PlannedDestination = hopCount;
                directProbe = false;
            }
            else if (t.ForceSweep || t.SweepsWithoutReply < 3 || t.CyclesSinceSweep >= 20)
            {
                cycle.Kind = CycleKind.Sweep;
                hopCount = settings.MaxHops;
                directProbe = false;
            }
            else
            {
                // The destination is not answering: keep watching the routers that do, plus one
                // ordinary ping so we notice as soon as the destination comes back.
                cycle.Kind = CycleKind.Reduced;
                hopCount = Math.Clamp(t.LastRespondingHop + 1, 1, settings.MaxHops);
                directProbe = true;
            }

            if (cycle.Kind == CycleKind.Sweep) { t.CyclesSinceSweep = 0; t.ForceSweep = false; }
            else t.CyclesSinceSweep++;

            while (t.Hops.Count < hopCount) t.Hops.Add(new HopData(t.Hops.Count + 1, cycle.Index));
            t.Times.Append(DateTime.UtcNow.Ticks);
            t.Final.Append(Sample.Pending);
            for (int i = 0; i < t.Hops.Count; i++) t.Hops[i].Samples.Append(i < hopCount ? Sample.Pending : Sample.None);
            cycle.Remaining = hopCount + (directProbe ? 1 : 0);

            if (cycle.Kind == CycleKind.Known && settings.ShareCommonHops)
            {
                long nowMs = Environment.TickCount64;
                long freshMs = Math.Min(Math.Max(t.IntervalMs, 100) * 9L / 10, 2500);
                for (int ttl = 1; ttl < hopCount && ttl <= 64; ttl++)
                {
                    var hop = t.Hops[ttl - 1];
                    if (hop.Address is null || hop.ShareStreak >= MaxSharedStreak) continue;
                    if (!_sharedHops.TryGetValue((ttl, hop.Address), out var cached)) continue;
                    if (ReferenceEquals(cached.Owner, t) || nowMs - cached.TimeMs > freshMs) continue; // never reuse our own sample
                    hop.Samples.Set(cycle.Index, cached.Value);
                    hop.ShareStreak++;
                    if (Sample.IsReply(cached.Value) && ttl > cycle.HighestResponder) cycle.HighestResponder = ttl;
                    reused |= 1UL << (ttl - 1);
                    cycle.Remaining--;
                }
            }
            t.Version++;
        }

        int total = hopCount + (directProbe ? 1 : 0) - System.Numerics.BitOperations.PopCount(reused);
        if (reused != 0) Interlocked.Add(ref _packetsSaved, System.Numerics.BitOperations.PopCount(reused));
        int gap = Math.Min(settings.SendDelayMs, Math.Max(t.IntervalMs, 100) / (2 * Math.Max(total, 1)));
        var source = settings.ParsedSource;

        if (directProbe)
        {
            Send(t, cycle, destination, 0, settings, source);
            if (hopCount > 0 && gap > 0) await Task.Delay(gap).ConfigureAwait(false);
        }
        for (int ttl = 1; ttl <= hopCount; ttl++)
        {
            if (ttl <= 64 && (reused & (1UL << (ttl - 1))) != 0) continue;
            if (cycle.Kind == CycleKind.Sweep && ttl > 1 && StopSweepIfAnswered(t, cycle, ttl, hopCount)) break;
            Send(t, cycle, destination, ttl, settings, source);
            if (ttl < hopCount && gap > 0) await Task.Delay(gap).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// While looking for the destination, probes go out one hop at a time. As soon as the destination has
    /// answered there is no point in sending the rest, which would all land on it at once.
    /// </summary>
    private bool StopSweepIfAnswered(Target t, Cycle cycle, int nextTtl, int hopCount)
    {
        bool finished;
        lock (t.Sync)
        {
            if (cycle.ReplyTtl == 0 || nextTtl <= cycle.ReplyTtl) return false;
            for (int h = nextTtl; h <= hopCount && h <= t.Hops.Count; h++) t.Hops[h - 1].Samples.Set(cycle.Index, Sample.None);
            cycle.Remaining -= hopCount - nextTtl + 1;
            finished = cycle.Remaining == 0;
            if (finished) FinalizeCycle(t, cycle);
            t.Version++;
        }
        if (finished && t.Cancellation is not null && !t.Excluded) CycleCompleted?.Invoke(t, cycle.Index);
        return true;
    }

    /// <param name="ttl">Hop number to probe, or 0 for an ordinary full-TTL ping of the destination.</param>
    private void Send(Target t, Cycle cycle, IPAddress destination, int ttl, EngineSettings settings, IPAddress? source)
    {
        // A cycle that was already under way when its destination went on the never-ping list sends
        // nothing more.
        if (ExclusionList.Current.Contains(destination))
        {
            OnProbeCompleted(t, cycle, ttl, GuardedProber.BlockedResult);
            return;
        }
        Interlocked.Increment(ref _packetsSent);
        Task<ProbeResult> task;
        try
        {
            task = _prober.SendAsync(destination, ttl == 0 ? FinalProbeTtl : ttl, settings.TimeoutMs, settings.PacketSize, settings.DontFragment, source);
        }
        catch (Exception)
        {
            task = Task.FromResult(new ProbeResult(ProbeStatus.Error, null, double.NaN, 0));
        }
        task.ContinueWith(static (done, state) =>
        {
            var (engine, target, cyc, hopTtl) = ((TraceEngine, Target, Cycle, int))state!;
            var result = done.IsCompletedSuccessfully ? done.Result : new ProbeResult(ProbeStatus.Error, null, double.NaN, 0);
            engine.OnProbeCompleted(target, cyc, hopTtl, result);
        }, (this, t, cycle, ttl), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void OnProbeCompleted(Target t, Cycle cycle, int ttl, ProbeResult result)
    {
        RouteChange? change = null;
        bool finished;

        lock (t.Sync)
        {
            if (result.Status == ProbeStatus.Blocked)
            {
                // Nothing was sent, so there is nothing to record: not a loss, and nothing to share
                // with other devices on the same route.
                cycle.Blocked = true;
            }
            else if (ttl == 0)
            {
                if (result.Status == ProbeStatus.Reply) cycle.DirectRtt = (float)result.RttMs;
                // Publish the destination's result straight away instead of waiting for slower hops.
                if (cycle.ReplyTtl == 0) t.Final.Set(cycle.Index, cycle.DirectRtt ?? Sample.Lost);
            }
            else if (ttl <= t.Hops.Count)
            {
                var hop = t.Hops[ttl - 1];
                hop.Samples.Set(cycle.Index, result.Responded ? (float)result.RttMs : Sample.Lost);
                hop.LastStatus = result.Status;
                hop.ShareStreak = 0;

                // Offer this measurement to other targets that pass through the same router.
                if (result.Status == ProbeStatus.TtlExpired && result.Address is not null)
                    _sharedHops[(ttl, result.Address)] = (Environment.TickCount64, (float)result.RttMs, t);
                else if (!result.Responded && hop.Address is not null && cycle.Kind == CycleKind.Known && ttl < cycle.PlannedDestination)
                    _sharedHops[(ttl, hop.Address)] = (Environment.TickCount64, Sample.Lost, t);

                if (result.Responded)
                {
                    if (ttl > cycle.HighestResponder) cycle.HighestResponder = ttl;
                    if (result.Status == ProbeStatus.Reply && (cycle.ReplyTtl == 0 || ttl < cycle.ReplyTtl))
                    {
                        cycle.ReplyTtl = ttl;
                        cycle.ReplyRtt = (float)result.RttMs;
                        t.Final.Set(cycle.Index, cycle.ReplyRtt); // visible now; confirmed when the cycle is finalized
                    }
                    // Only routers count as part of the route; replies from the destination at a
                    // TTL beyond its own hop are discarded when the cycle is finalized.
                    if (result.Address is not null && result.Status == ProbeStatus.TtlExpired)
                        change = NoteAddress(t, hop, cycle.Index, result.Address);
                }
                if (ttl == cycle.PlannedDestination)
                {
                    cycle.DestinationStatus = result.Status;
                    if (!result.Responded && cycle.ReplyTtl == 0) t.Final.Set(cycle.Index, Sample.Lost);
                }
            }

            finished = --cycle.Remaining == 0;
            if (finished) FinalizeCycle(t, cycle);
            t.Version++;
        }

        // Probes that were still in flight when the target was removed finish quietly: nobody is
        // watching that target any more, so it must not raise alerts. The same goes for a device that
        // was put on the never-ping list in the meantime: its last answers must not raise (or renew)
        // an alert for something the user has just said to leave alone.
        if (t.Cancellation is null || t.Excluded) return;
        if (change is not null) RouteChanged?.Invoke(t, change);
        if (finished && !cycle.Blocked) CycleCompleted?.Invoke(t, cycle.Index); // a blocked cycle measured nothing: no alert may come of it
    }

    private static RouteChange? NoteAddress(Target t, HopData hop, long index, IPAddress address)
    {
        hop.SeenAddresses.Add(address);
        if (address.Equals(hop.Address)) return null;
        var previous = hop.Address;
        hop.Address = address;
        hop.AddressHistory.Add((index, address));
        if (previous is null) return null; // first answer at this hop is not a change
        var change = new RouteChange(DateTime.UtcNow, hop.Ttl, previous, address);
        t.RouteChanges.Add(change);
        if (t.RouteChanges.Count > 1000) t.RouteChanges.RemoveRange(0, 200);
        return change;
    }

    private void FinalizeCycle(Target t, Cycle cycle)
    {
        long i = cycle.Index;

        if (cycle.Blocked)
        {
            // Cut short by the never-ping list: keep an answer that had already arrived, and mark the
            // rest as "not measured" rather than as lost packets.
            if (!Sample.IsReply(t.Final.Get(i))) t.Final.Set(i, Sample.None);
            foreach (var hop in t.Hops)
                if (i >= hop.Samples.First && i < hop.Samples.End && !Sample.IsReply(hop.Samples.Get(i))) hop.Samples.Set(i, Sample.None);
            return;
        }

        if (cycle.Kind == CycleKind.FinalOnly)
        {
            t.Final.Set(i, cycle.DirectRtt ?? Sample.Lost);
            return;
        }

        if (t.FinalHopOnly)
        {
            // The target was switched to ping-only while this traced cycle was still in flight. Keep the
            // destination's result, but do not let a late cycle bring the route (and its hop rows) back.
            t.Final.Set(i, cycle.ReplyTtl > 0 ? cycle.ReplyRtt : cycle.DirectRtt ?? Sample.Lost);
            t.DestinationHop = 0;
            t.LastRespondingHop = 0;
            return;
        }

        if (cycle.ReplyTtl > 0)
        {
            // The destination answered at hop ReplyTtl: that is where the route ends.
            t.Final.Set(i, cycle.ReplyRtt);
            var destinationHop = t.Hops[cycle.ReplyTtl - 1];
            if (t.Address is not null && !t.Address.Equals(destinationHop.Address))
            {
                destinationHop.Address = t.Address;
                destinationHop.AddressHistory.Add((i, t.Address));
                destinationHop.SeenAddresses.Add(t.Address);
            }
            for (int h = cycle.ReplyTtl; h < t.Hops.Count; h++) t.Hops[h].Samples.Set(i, Sample.None);
            t.DestinationHop = cycle.ReplyTtl;
            t.LastRespondingHop = cycle.ReplyTtl;
            t.SweepsWithoutReply = 0;
            t.ConsecutiveFinalLost = 0;
            return;
        }

        switch (cycle.Kind)
        {
            case CycleKind.Known:
                if (cycle.DestinationStatus == ProbeStatus.TtlExpired)
                {
                    // A router now sits where the destination used to answer: the route got longer.
                    t.Final.Set(i, Sample.None);
                    t.ForceSweep = true;
                }
                else
                {
                    t.Final.Set(i, Sample.Lost);
                    // Every so often check whether the route changed rather than the destination going down.
                    if (++t.ConsecutiveFinalLost % 10 == 0) t.ForceSweep = true;
                }
                break;

            case CycleKind.Sweep:
                t.Final.Set(i, Sample.Lost);
                t.SweepsWithoutReply++;
                t.DestinationHop = 0;
                t.LastRespondingHop = cycle.HighestResponder;
                t.ConsecutiveFinalLost++;
                break;

            case CycleKind.Reduced:
                if (cycle.DirectRtt is float rtt)
                {
                    t.Final.Set(i, rtt);
                    t.ForceSweep = true; // it is back: find out at which hop
                    t.ConsecutiveFinalLost = 0;
                }
                else
                {
                    t.Final.Set(i, Sample.Lost);
                    t.ConsecutiveFinalLost++;
                }
                if (cycle.HighestResponder > t.LastRespondingHop) t.LastRespondingHop = cycle.HighestResponder;
                break;
        }
    }

    /// <summary>Applies the history limit to every target. Call occasionally (it is cheap).</summary>
    public void TrimHistory()
    {
        long staleMs = Environment.TickCount64 - 60_000;
        foreach (var entry in _sharedHops)
        {
            if (entry.Value.TimeMs < staleMs) _sharedHops.TryRemove(entry.Key, out _);
        }
        long cutoff = DateTime.UtcNow.Ticks - Settings.HistoryHours * TimeSpan.TicksPerHour;
        foreach (var t in Targets)
        {
            lock (t.Sync) t.TrimBefore(cutoff);
        }
    }
}
