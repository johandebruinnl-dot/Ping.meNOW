using System.Net;
using System.Net.Sockets;
using PingMeNow.Core.Engine;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;
using PingMeNow.Harness;

// Developer harness: exercises the engine from a console, without the UI.
//   selftest                     deterministic checks against a simulated network
//   monitor <seconds> <host>...  run the real engine and print each target's hop table
//   trace <host> [maxHops]       one raw traceroute pass
//   burst <host> <count>         many concurrent echo requests to one host
// Whatever a command does, it must not read, create or migrate the user's real settings folder.
string sandbox = Path.Combine(Path.GetTempPath(), "pingmenow-harness-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable(PingMeNow.Core.AppInfo.DataEnvironmentVariable, sandbox);
AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { if (Directory.Exists(sandbox)) Directory.Delete(sandbox, recursive: true); } catch { } };

if (args.Length == 0)
{
    Console.WriteLine("usage: selftest | monitor <seconds> <host>... | trace <host> [maxHops] | burst <host> <count>");
    return 1;
}

switch (args[0])
{
    case "selftest":
        return await SelfTests.RunAsync();
    case "monitor":
        return await Monitor(int.Parse(args[1]), args.Skip(2).ToArray());
    case "trace":
        return await Trace(args[1], args.Length > 2 ? int.Parse(args[2]) : 30);
    case "burst":
        return await Burst(args[1], int.Parse(args[2]));
    default:
        Console.WriteLine("unknown command " + args[0]);
        return 1;
}

static async Task<IPAddress> Resolve(string host)
{
    if (IPAddress.TryParse(host, out var ip)) return ip;
    var all = await Dns.GetHostAddressesAsync(host);
    return all.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? all[0];
}

static async Task<int> Monitor(int seconds, string[] hosts)
{
    var settings = new EngineSettings { TimeoutMs = 1500 };
    using var engine = new TraceEngine(IcmpProber.Shared, settings);
    engine.RouteChanged += (t, c) => Console.WriteLine($"  [route change] {t.Host} hop {c.Hop}: {c.OldAddress} -> {c.NewAddress}");
    foreach (var h in hosts)
    {
        bool finalOnly = h.StartsWith('!');
        engine.Add(new Target(finalOnly ? h[1..] : h) { IntervalMs = 1000, FinalHopOnly = finalOnly });
    }
    await Task.Delay(seconds * 1000);

    foreach (var t in engine.Targets)
    {
        lock (t.Sync)
        {
            var f = Stats.Compute(t.Final, 0, long.MaxValue);
            Console.WriteLine($"\n{t.Host} [{t.Address}] state={t.State} destHop={t.DestinationHop} lastResponder={t.LastRespondingHop} cycles={t.Times.End}");
            Console.WriteLine($"  final: count={f.Count} lost={f.Lost} pl={f.LossPct:0.0}% min={f.Min:0} avg={f.Avg:0.0} max={f.Max:0} cur={f.Cur:0} jitter={f.Jitter:0.00} mos={f.Mos:0.00}");
            for (int i = 0; i < t.VisibleHopCount; i++)
            {
                var hop = t.Hops[i];
                var s = Stats.Compute(hop.Samples, 0, long.MaxValue);
                string name = hop.Address is null ? "" : DnsCache.Shared.Lookup(hop.Address) ?? "";
                Console.WriteLine($"  {hop.Ttl,2} {(hop.Address?.ToString() ?? "-"),-39} cnt={s.Count,3} pl={s.LossPct,5:0.0}% avg={s.Avg,6:0.0} min={s.Min,4:0} max={s.Max,4:0} jit={s.Jitter,5:0.00}  {name}");
            }
        }
    }
    Console.WriteLine($"\npackets sent: {engine.PacketsSent}");
    return 0;
}

static async Task<int> Trace(string host, int maxHops)
{
    var dest = await Resolve(host);
    Console.WriteLine($"trace to {host} [{dest}], up to {maxHops} hops, elevated={Environment.IsPrivilegedProcess}");

    var tasks = new List<Task<ProbeResult>>();
    for (int ttl = 1; ttl <= maxHops; ttl++)
    {
        tasks.Add(IcmpProber.Shared.SendAsync(dest, ttl, 2000, 32, false, null));
        await Task.Delay(15);
    }
    var results = await Task.WhenAll(tasks);
    for (int i = 0; i < results.Length; i++)
    {
        var r = results[i];
        Console.WriteLine($"{i + 1,3}  {r.Status,-12} {(r.Address?.ToString() ?? "*"),-40} {(double.IsNaN(r.RttMs) ? "    -" : r.RttMs.ToString("0")),6} ms  native={r.NativeStatus}");
        if (r.Status == ProbeStatus.Reply) break;
    }
    return 0;
}

static async Task<int> Burst(string host, int count)
{
    var dest = await Resolve(host);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var tasks = Enumerable.Range(0, count).Select(_ => IcmpProber.Shared.SendAsync(dest, 64, 2000, 32, false, null)).ToArray();
    var results = await Task.WhenAll(tasks);
    var ok = results.Where(r => r.Status == ProbeStatus.Reply).Select(r => r.RttMs).ToArray();
    Console.WriteLine($"{count} probes to {dest} in {sw.ElapsedMilliseconds} ms: {ok.Length} replies" +
        (ok.Length > 0 ? $", min {ok.Min():0} avg {ok.Average():0.0} max {ok.Max():0} ms" : ""));
    foreach (var g in results.GroupBy(r => r.Status)) Console.WriteLine($"  {g.Key}: {g.Count()}");
    return 0;
}
