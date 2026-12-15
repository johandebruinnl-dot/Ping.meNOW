using System.Net;
using PingMeNow.Core.Engine;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;

namespace PingMeNow.Harness;

/// <summary>Deterministic checks that run against a simulated network (no packets leave the machine).</summary>
internal static partial class SelfTests
{
    private static int _failed, _passed;

    private static void Check(bool condition, string what)
    {
        if (condition) { _passed++; Console.WriteLine("  ok    " + what); }
        else { _failed++; Console.WriteLine("  FAIL  " + what); }
    }

    private static void Near(double actual, double expected, double tolerance, string what)
        => Check(Math.Abs(actual - expected) <= tolerance, $"{what} (expected {expected}, got {actual:0.###})");

    public static async Task<int> RunAsync()
    {
        Section("sample buffer", BufferTests);
        Section("statistics", StatsTests);
        Section("timeline buckets", BucketTests);
        await SectionAsync("engine: route discovery", EngineDiscovery);
        await SectionAsync("engine: destination down and back", EngineOutage);
        await SectionAsync("engine: route change", EngineRouteChange);
        await SectionAsync("engine: final hop only", EngineFinalOnly);
        Section("folders", FolderTests);
        Section("folders in the settings file and in XML", FolderStorageTests);
        await SectionAsync("engine: folders that have not been started", EngineFolderTests);
        Section("never-ping list: what is on it", NeverPingListTests);
        await SectionAsync("never-ping list: nothing is sent", NeverPingEngineTests);
        Section("port checks: how they are written", PortSyntaxTests);
        await SectionAsync("port checks: real sockets on this computer", PortSocketTests);
        await SectionAsync("port checks: in the engine", PortEngineTests);
        Section("a folder and its XML file", FolderFileTests);
        Section("Discover: several subnets", ScanRangeTests);
        RunExtraSections();
        await RunExtraSectionsAsync();

        Console.WriteLine($"\n{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    static partial void RunExtraSections();
    private static partial Task RunExtraSectionsAsync();

    private static void Section(string name, Action body)
    {
        Console.WriteLine("\n" + name);
        try { body(); } catch (Exception ex) { _failed++; Console.WriteLine("  FAIL  threw " + ex); }
    }

    private static async Task SectionAsync(string name, Func<Task> body)
    {
        Console.WriteLine("\n" + name);
        try { await body(); } catch (Exception ex) { _failed++; Console.WriteLine("  FAIL  threw " + ex); }
    }

    // ------------------------------------------------------------------ pure logic

    private static void BufferTests()
    {
        var b = new ChunkedBuffer<float>(Sample.None);
        for (int i = 0; i < 5000; i++) b.Append(i);
        Check(b.End == 5000 && b.Get(0) == 0 && b.Get(4999) == 4999, "append and read back 5000 values");
        Check(b.Get(5000) == Sample.None && b.Get(-1) == Sample.None, "out-of-range reads return the fill value");
        b.TrimBefore(3000);
        Check(b.First == 2048 && b.Get(2047) == Sample.None && b.Get(2048) == 2048 && b.Get(4999) == 4999, "trim drops whole chunks, indexes stay stable");

        var late = new ChunkedBuffer<float>(Sample.None, startIndex: 1500);
        late.Append(7);
        Check(late.End == 1501 && late.Get(1500) == 7 && late.Get(1499) == Sample.None && late.Get(1024) == Sample.None, "a series that starts late stays aligned");
    }

    private static ChunkedBuffer<float> Series(params float[] values)
    {
        var b = new ChunkedBuffer<float>(Sample.None);
        foreach (var v in values) b.Append(v);
        return b;
    }

    private static void StatsTests()
    {
        var s = Stats.Compute(Series(10, 20, 10, float.NaN, 40, Sample.Pending), 0, 100);
        Check(s.Count == 5 && s.Lost == 1, "count and lost ignore pending samples");
        Near(s.LossPct, 20, 0.001, "loss percent");
        Near(s.Avg, 20, 0.001, "average excludes lost packets");
        Check(s.Min == 10 && s.Max == 40, "min and max");
        Near(s.Jitter, (10 + 10 + 30) / 3.0, 0.001, "jitter = mean absolute difference of consecutive replies");
        Check(s.Cur == 40 && !s.CurLost, "current = last finished sample");

        var lostLast = Stats.Compute(Series(10, float.NaN), 0, 100);
        Check(lostLast.CurLost && double.IsNaN(lostLast.Cur), "current reports a lost last sample");

        var allLost = Stats.Compute(Series(float.NaN, float.NaN), 0, 100);
        Check(allLost.LossPct == 100 && double.IsNaN(allLost.Avg) && allLost.Mos == 1.0, "100% loss: no latency, MOS 1.0");
        Check(!Stats.Compute(Series(), 0, 100).HasData, "empty series has no data");
        Check(Stats.Compute(Series(10, 20, 30, 40), 1, 3).Avg == 25, "range limits are honoured");

        Near(Quality.EstimateMos(20, 1, 0), 4.39, 0.02, "MOS for a clean 20 ms link");
        Check(Quality.EstimateMos(200, 30, 0) < Quality.EstimateMos(50, 5, 0), "MOS falls as latency and jitter rise");
        Check(Quality.EstimateMos(50, 5, 5) < Quality.EstimateMos(50, 5, 0) - 0.3, "MOS falls with packet loss");
        Check(Stats.TrailingLost(Series(5, float.NaN, float.NaN, Sample.Pending), 10) == 2, "trailing lost count skips pending");
    }

    private static void BucketTests()
    {
        var t = new Target("10.0.0.1") { IntervalMs = 1000 };
        long t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        lock (t.Sync)
        {
            for (int i = 0; i < 10; i++)
            {
                t.Times.Append(t0 + i * TimeSpan.TicksPerSecond);
                t.Final.Append(i == 5 ? Sample.Lost : 10 * (i + 1));
            }
            var buckets = new TimeBucket[10];
            float peak = Timeline.FillBuckets(t, t.Final, t0, t0 + 10 * TimeSpan.TicksPerSecond, buckets, 10);
            Check(peak == 100, "peak latency reported");
            Check(buckets[0].Avg == 10 && buckets[9].Avg == 100, "one sample per one-second column");
            Check(buckets[5].Lost == 1 && buckets[5].Replies == 0, "lost sample lands in its column");

            var wide = new TimeBucket[100];
            Timeline.FillBuckets(t, t.Final, t0, t0 + 10 * TimeSpan.TicksPerSecond, wide, 100);
            Check(wide[0].HasData && wide[9].HasData && wide[9].Avg == 10 && wide[10].Avg == 20, "sparse samples are stretched to the next sample");

            // a pause: the next sample is 60 s later, the bar must not stretch across the gap
            t.Times.Append(t0 + 70 * TimeSpan.TicksPerSecond);
            t.Final.Append(50);
            var gap = new TimeBucket[80];
            Timeline.FillBuckets(t, t.Final, t0, t0 + 80 * TimeSpan.TicksPerSecond, gap, 80);
            Check(gap[9].HasData && !gap[30].HasData && gap[70].HasData, "gaps in the data stay empty");
        }
    }

    // ------------------------------------------------------------------ engine against a simulated network

    private static (TraceEngine engine, SimulatedProber net) NewEngine()
    {
        var net = new SimulatedProber();
        var settings = new EngineSettings { TimeoutMs = 120, SendDelayMs = 0, MaxHops = 16, ReverseDns = false };
        return (new TraceEngine(net, settings), net);
    }

    private static async Task<bool> WaitFor(Func<bool> condition, int timeoutMs = 6000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }

    private static T Locked<T>(Target t, Func<T> read) { lock (t.Sync) return read(); }

    private static async Task EngineDiscovery()
    {
        var (engine, net) = NewEngine();
        using var _ = engine;
        var route = net.Define("10.1.1.50", routers: 5, baseLatencyMs: 30, jitterMs: 1);
        route.TimeScale = 0.2;
        route.Routers[2] = null; // a router that never answers

        var t = new Target("10.1.1.50") { IntervalMs = 100 };
        engine.Add(t);
        Check(await WaitFor(() => Locked(t, () => t.DestinationHop == 6 && t.Times.End >= 12)), "destination found at hop 6 (5 routers + destination)");

        lock (t.Sync)
        {
            Check(t.VisibleHopCount == 6, "six hop rows are shown");
            Check(t.Hops[0].Address!.ToString() == "192.168.1.1" && t.Hops[5].Address!.Equals(t.Address), "first hop is the gateway, last hop is the destination");
            Check(t.Hops[2].Address is null, "silent router has no address");
            var silent = Stats.Compute(t.Hops[2].Samples, 0, t.Times.End - 3);
            Check(silent.Count > 0 && silent.LossPct == 100, "silent router shows 100% loss");
            var final = Stats.Compute(t.Final, 0, t.Times.End - 3);
            Check(final.Count >= 8 && final.LossPct == 0 && final.Avg > 25 && final.Avg < 35, "destination latency is recorded every cycle");
            var hop1 = Stats.Compute(t.Hops[0].Samples, 0, t.Times.End - 3);
            Check(hop1.Avg < final.Avg, "latency grows along the route");
            bool beyondEmpty = t.Hops.Skip(6).All(h => !Stats.Compute(h.Samples, 0, long.MaxValue).HasData);
            Check(beyondEmpty, "nothing is recorded beyond the destination");
        }
        long sentBefore = engine.PacketsSent;
        long cyclesBefore = Locked(t, () => t.Times.End);
        await Task.Delay(500);
        long perCycle = (engine.PacketsSent - sentBefore) / Math.Max(1, Locked(t, () => t.Times.End) - cyclesBefore);
        Check(perCycle == 6, $"steady state sends one packet per hop per cycle (measured {perCycle})");
    }

    private static async Task EngineOutage()
    {
        var (engine, net) = NewEngine();
        using var _ = engine;
        var route = net.Define("10.2.2.60", routers: 3, baseLatencyMs: 12, jitterMs: 0);
        route.TimeScale = 0.2;
        var t = new Target("10.2.2.60") { IntervalMs = 80 };
        engine.Add(t);
        Check(await WaitFor(() => Locked(t, () => t.DestinationHop == 4)), "route learned (destination at hop 4)");

        route.DestinationUp = false;
        Check(await WaitFor(() => Locked(t, () => Stats.TrailingLost(t.Final, 50) >= 5)), "outage shows up as consecutive lost samples");
        Check(await WaitFor(() => Locked(t, () => t.DestinationHop == 0 && t.LastRespondingHop == 3), 15000), "after re-tracing, the route ends at the last router that answers");
        lock (t.Sync)
        {
            var r3 = Stats.Compute(t.Hops[2].Samples, t.Times.End - 12, t.Times.End - 4);
            Check(r3.Count > 0 && r3.LossPct < 50, "routers keep being measured while the destination is down");
        }

        route.DestinationUp = true;
        Check(await WaitFor(() => Locked(t, () => t.DestinationHop == 4 && Sample.IsReply(t.Final.Get(t.Times.End - 3))), 15000), "recovery is noticed and the destination hop is found again");
    }

    private static async Task EngineRouteChange()
    {
        var (engine, net) = NewEngine();
        using var _ = engine;
        var route = net.Define("10.3.3.70", routers: 3, baseLatencyMs: 12, jitterMs: 0);
        route.TimeScale = 0.2;
        var changes = new List<RouteChange>();
        engine.RouteChanged += (_, c) => { lock (changes) changes.Add(c); };
        var t = new Target("10.3.3.70") { IntervalMs = 80 };
        engine.Add(t);
        Check(await WaitFor(() => Locked(t, () => t.DestinationHop == 4 && t.Times.End > 6)), "route learned");
        Check(changes.Count == 0, "learning the route is not reported as a route change");

        var replacement = IPAddress.Parse("172.16.9.9");
        route.Routers[1] = replacement;
        Check(await WaitFor(() => { lock (changes) return changes.Any(c => c.Hop == 2 && c.NewAddress.Equals(replacement)); }), "a different router at hop 2 raises a route change");
        Check(Locked(t, () => t.Hops[1].SeenAddresses.Count == 2 && t.RouteChanges.Count >= 1), "the hop remembers both addresses");

        // the route gets longer: two more routers appear before the destination
        route.Routers.Add(IPAddress.Parse("172.16.9.10"));
        route.Routers.Add(IPAddress.Parse("172.16.9.11"));
        Check(await WaitFor(() => Locked(t, () => t.DestinationHop == 6), 10000), "a longer route is followed (destination now at hop 6)");
        Check(Locked(t, () => Sample.IsReply(t.Final.Get(t.Times.End - 3))), "destination keeps answering after the change");
    }

    private static async Task EngineFinalOnly()
    {
        var (engine, net) = NewEngine();
        using var _ = engine;
        net.Define("10.4.4.80", routers: 6, baseLatencyMs: 40, jitterMs: 0).TimeScale = 0.2;
        var t = new Target("10.4.4.80") { IntervalMs = 60, FinalHopOnly = true };
        engine.Add(t);
        Check(await WaitFor(() => Locked(t, () => t.Times.End >= 10)), "cycles run");
        long sent = engine.PacketsSent, cycles = Locked(t, () => t.Times.End);
        lock (t.Sync)
        {
            var f = Stats.Compute(t.Final, 0, t.Times.End - 3);
            Check(f.Count >= 6 && f.LossPct == 0 && Math.Abs(f.Avg - 40) < 2, "destination latency recorded");
            Check(t.Hops.Count == 0 && t.DestinationHop == 0, "no hops are traced");
        }
        Check(Math.Abs(sent - cycles) <= 1, $"exactly one packet per cycle ({sent} packets, {cycles} cycles)");

        t.Paused = true;
        await Task.Delay(400);
        long frozen = Locked(t, () => t.Times.End);
        await Task.Delay(300);
        Check(Locked(t, () => t.Times.End) == frozen && Locked(t, () => t.State) == TargetState.Paused, "pause stops sending");
        t.Paused = false;
        Check(await WaitFor(() => Locked(t, () => t.Times.End) > frozen), "resume continues");
    }
}
