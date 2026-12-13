using System.Collections.Concurrent;
using System.Net;
using PingMeNow.Core.Engine;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;
using PingMeNow.Core.Storage;

namespace PingMeNow.Harness;

/// <summary>The never-ping list: what counts as being on it, and proof that nothing is sent to a host that is.</summary>
internal static partial class SelfTests
{
    /// <summary>Counts every probe that really reaches the (simulated) network, per destination.</summary>
    private sealed class CountingProber : IProber
    {
        private readonly IProber _inner;
        public readonly ConcurrentDictionary<IPAddress, int> Sent = new();

        public CountingProber(IProber inner) => _inner = inner;

        public int To(string address) => Sent.TryGetValue(IPAddress.Parse(address), out int n) ? n : 0;
        public int Total => Sent.Values.Sum();

        public Task<ProbeResult> SendAsync(IPAddress destination, int ttl, int timeoutMs, int payloadSize, bool dontFragment, IPAddress? source)
        {
            Sent.AddOrUpdate(destination, 1, (_, n) => n + 1);
            return _inner.SendAsync(destination, ttl, timeoutMs, payloadSize, dontFragment, source);
        }
    }

    private static void NeverPingListTests()
    {
        var list = ExclusionList.Parse(new[]
        {
            "# decoys",
            "10.0.5.20   honeypot in the DMZ",
            "10.0.5.30-40",
            "10.0.6.1 - 10.0.6.9   spaced range",
            "10.0.9.0/24, decoy network",
            "2001:db8:dead::/48",
            "2001:db8::5",
            "hp01.Example.NET.",
            "*.honeynet.example   # every name under it",
            "",
        });
        Check(list.Problems.Count == 0 && list.AddressCount == 2 && list.RangeCount == 4 && list.NameCount == 2 && !list.IsEmpty,
            $"addresses, ranges, subnets and names are read, with notes and comments ({list.Describe()})");

        bool In(string a) => list.Contains(IPAddress.Parse(a));
        Check(In("10.0.5.20") && !In("10.0.5.21") && !In("10.0.5.19"), "a single address covers exactly that address");
        Check(In("10.0.5.30") && In("10.0.5.35") && In("10.0.5.40") && !In("10.0.5.29") && !In("10.0.5.41"), "a range covers both ends and nothing outside");
        Check(In("10.0.6.1") && In("10.0.6.9") && !In("10.0.6.10"), "a range may be written with both addresses and spaces around the dash");
        Check(In("10.0.9.0") && In("10.0.9.255") && !In("10.0.8.255") && !In("10.0.10.0"), "a subnet covers its whole block");
        Check(In("2001:db8:dead:1::1") && !In("2001:db8:beef::1") && In("2001:db8::5") && !In("2001:db8::6"), "IPv6 addresses and subnets work the same way");
        Check(In("::ffff:10.0.5.20"), "an IPv4 address wrapped in IPv6 notation is still recognised");

        Check(list.ContainsHost("hp01.example.net") && list.ContainsHost("HP01.EXAMPLE.NET.") && !list.ContainsHost("x.hp01.example.net") && !list.ContainsHost("hp02.example.net"),
            "a host name matches exactly, whatever the capitals");
        Check(list.ContainsHost("a.honeynet.example") && list.ContainsHost("deep.er.honeynet.example") && !list.ContainsHost("honeynet.example") && !list.ContainsHost("nothoneynet.example"),
            "*.domain covers every name under the domain");
        Check(list.ContainsHost("10.0.5.20") && list.ContainsHost("  10.0.5.20 ") && !list.ContainsHost("10.0.5.21"), "a host typed as an address is judged as that address");
        Check(list.ContainsHost("167773460") && list.ContainsHost("0xA.0.5.20"),
            "the same address typed in another notation (one number, hexadecimal) is caught too: the address decides, not the spelling");
        Check(list.Match("printer.example.org", IPAddress.Parse("10.0.9.7")) == "10.0.9.0/24" && list.Match("printer.example.org", IPAddress.Parse("10.1.0.1")) is null,
            "a name that is not listed is still excluded when its address is");

        var bad = ExclusionList.Parse("10.0.0.300\n10.0.5\n10.0.5.40-30\n10.0.0.0/33\nbad!host\n*.*.example\n010.0.0.5\n10.0.5.20\n1234");
        Check(bad.Problems.Select(p => p.Line).SequenceEqual(new[] { 1, 2, 3, 4, 5, 6, 7, 9 }) && bad.EntryCount == 1 && bad.Contains(IPAddress.Parse("10.0.5.20")),
            $"lines that are not an address, range, subnet or name are reported with their line number ({bad.Problems.Count} of 9), and the good line still counts");
        Check(!bad.Contains(IPAddress.Parse("10.0.0.5")) && !bad.Contains(IPAddress.Parse("8.0.0.5")) && !bad.ContainsHost("10.0.5"),
            "a line that is not understood excludes nothing (which is why the settings refuse to save it)");

        var noted = ExclusionList.Parse("decoy01 the one in rack 4");
        Check(noted.Problems.Count == 0 && noted.NameCount == 1 && noted.ContainsHost("DECOY01") && !noted.ContainsHost("rack"), "a short name followed by a note is a name; the note excludes nothing");

        // several hosts on one line: every one of them counts
        var comma = ExclusionList.Parse("10.0.5.20, 10.0.5.21");
        var spaced = ExclusionList.Parse("10.0.5.20 10.0.5.21  10.0.7.0/24; 10.0.8.1-9");
        Check(comma.Problems.Count == 0 && comma.AddressCount == 2 && comma.Contains(IPAddress.Parse("10.0.5.21")), "two addresses on one line, separated by a comma, are both excluded");
        Check(spaced.Problems.Count == 0 && spaced.EntryCount == 4 && spaced.Contains(IPAddress.Parse("10.0.5.21")) && spaced.Contains(IPAddress.Parse("10.0.7.9")) && spaced.Contains(IPAddress.Parse("10.0.8.5")),
            "…and so are several addresses, a subnet and a range separated by spaces or semicolons");
        var names = ExclusionList.Parse("hp01.example.net; hp02.example.net, *.decoys.example 2001:db8::7");
        Check(names.Problems.Count == 0 && names.NameCount == 3 && names.ContainsHost("hp02.example.net") && names.ContainsHost("x.decoys.example") && names.Contains(IPAddress.Parse("2001:db8::7")),
            "several host names on one line are all excluded");
        var words = ExclusionList.Parse("10.0.5.20   honeypot v2.1 in rack 4, see INC-4.2 (12:30) by j.smith\n10.0.9.0/24, decoy network");
        Check(words.Problems.Count == 0 && words.EntryCount == 2 && words.NameCount == 0, $"words, version numbers and times in a note are not taken for hosts ({words.Describe()})");
        var typoLater = ExclusionList.Parse("10.0.5.20, 10.0.5.300");
        Check(typoLater.Problems.Count == 1 && typoLater.Problems[0].Line == 1 && typoLater.Problems[0].Text == "10.0.5.300", "a mistyped address later on a line is reported, not taken for a note");

        // an entry copied from the table with its port stands for the host
        var withPorts = ExclusionList.Parse("10.10.0.1:22\nudp://10.0.5.20:53, 10.0.5.21:8080  [2001:db8::9]:443\ndecoy.example.net:5060");
        Check(withPorts.Problems.Count == 0 && withPorts.Contains(IPAddress.Parse("10.10.0.1")) && withPorts.Contains(IPAddress.Parse("10.0.5.20")) &&
              withPorts.Contains(IPAddress.Parse("10.0.5.21")) && withPorts.Contains(IPAddress.Parse("2001:db8::9")) && withPorts.ContainsHost("decoy.example.net") && withPorts.ContainsHost("decoy.example.net:22"),
            $"an entry written with a port (10.10.0.1:22, udp://…) excludes the whole host ({withPorts.Describe()})");

        var hex = ExclusionList.Parse("0x7f.0.0.9");
        Check(hex.Problems.Count == 0 && hex.Contains(IPAddress.Parse("127.0.0.9")), "an entry in hexadecimal notation excludes the address it stands for");

        Check(ExclusionList.Empty.IsEmpty && !ExclusionList.Empty.Contains(IPAddress.Parse("10.0.5.20")) && !ExclusionList.Empty.ContainsHost("hp01.example.net") && ExclusionList.Parse((string?)null).IsEmpty,
            "an empty list excludes nothing");
        Check(ExclusionList.Parse("0.0.0.0/0").Contains(IPAddress.Parse("203.0.113.9")) && ExclusionList.Parse("::/0").Contains(IPAddress.Parse("2001:db8::1")), "a /0 subnet covers everything");

        // remembered between runs
        string dir = Path.Combine(Path.GetTempPath(), "pingmenow-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var ws = new Workspace();
            ws.Settings.NeverPing = new List<string> { "10.0.5.20   honeypot", "# note", "*.honeynet.example" };
            string path = Path.Combine(dir, "workspace.json");
            ws.Save(path);
            var loaded = Workspace.Load(path);
            Check(loaded.Settings.NeverPing.SequenceEqual(ws.Settings.NeverPing) && ExclusionList.Parse(loaded.Settings.NeverPing).EntryCount == 2,
                "the list is saved with the settings exactly as it was written, notes included");
            File.WriteAllText(path, "{\"FormatVersion\":2,\"Settings\":{\"DefaultIntervalMs\":1000},\"Targets\":[],\"Alerts\":[]}");
            Check(Workspace.Load(path).Settings.NeverPing.Count == 0, "settings from before the list existed open with an empty list");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    private static async Task NeverPingEngineTests()
    {
        var before = ExclusionList.Current;
        try
        {
            var net = new SimulatedProber(seed: 7);
            var counting = new CountingProber(net);
            var guard = new GuardedProber(counting);
            foreach (string host in new[] { "10.7.0.1", "10.7.0.2", "10.7.0.3", "10.7.0.4" })
                net.Define(host, routers: 2, baseLatencyMs: 4, jitterMs: 0).TimeScale = 0.2;

            // ---- the guard in front of the network
            ExclusionList.Current = ExclusionList.Parse("10.7.0.2\n127.0.0.0/8\n::1\nhp.blocked.example\n10.7.0.4");
            var refused = await guard.SendAsync(IPAddress.Parse("10.7.0.2"), 64, 500, 32, false, null);
            var allowed = await guard.SendAsync(IPAddress.Parse("10.7.0.3"), 64, 500, 32, false, null);
            Check(refused.Status == ProbeStatus.Blocked && !refused.Responded && counting.To("10.7.0.2") == 0 && guard.Blocked == 1, "a probe to a listed address is refused before it reaches the network");
            Check(allowed.Status == ProbeStatus.Reply && counting.To("10.7.0.3") == 1, "a probe to any other address goes out as usual");
            counting.Sent.Clear();

            // ---- the engine
            using var engine = new TraceEngine(guard, new EngineSettings { TimeoutMs = 300 });
            var free = new Target("10.7.0.1") { IntervalMs = 100 };                              // traced, not listed
            var literal = new Target("10.7.0.2") { IntervalMs = 100 };                           // listed by address
            var byAddress = new Target("localhost") { IntervalMs = 100, FinalHopOnly = true };   // a name that is not listed, resolving to an address that is
            var byName = new Target("hp.blocked.example") { IntervalMs = 100 };                  // listed by name
            var waiting = new Target("10.7.0.4") { IntervalMs = 100, Paused = true };            // listed, and paused as well
            foreach (var t in new[] { free, literal, byAddress, byName, waiting }) engine.Add(t);

            Check(await WaitFor(() => Locked(free, () => t_end(free)) >= 8), "a device that is not on the list is measured");
            await Task.Delay(400);
            Check(counting.To("10.7.0.2") == 0 && Locked(literal, () => t_end(literal)) == 0 && literal.Excluded && Locked(literal, () => literal.State) == TargetState.Excluded,
                "a device listed by address: no packet at all, no samples, state Excluded");
            Check(counting.To("127.0.0.1") == 0 && counting.Sent.Keys.All(a => !IPAddress.IsLoopback(a)) && byAddress.Excluded && Locked(byAddress, () => byAddress.Address) is not null,
                "a name that resolves to a listed address is stopped after the lookup: no packet");
            Check(byName.Excluded && Locked(byName, () => byName.Address) is null && Locked(byName, () => byName.State) == TargetState.Excluded,
                "a device listed by name is not even looked up");
            Check(waiting.Excluded && counting.To("10.7.0.4") == 0, "a listed device that is also paused shows as excluded");
            waiting.Paused = false;
            await Task.Delay(500);
            Check(counting.To("10.7.0.4") == 0 && !waiting.IsActive, "starting a listed device sends nothing");
            Check(counting.Sent.Keys.All(a => a.Equals(IPAddress.Parse("10.7.0.1"))), $"the only address the network saw is the one that is not listed ({string.Join(", ", counting.Sent.Keys)})");

            // ---- the list changes while measuring
            long measured = Locked(free, () => t_end(free));
            ExclusionList.Current = ExclusionList.Parse("10.7.0.0/24");
            engine.RefreshExclusions();
            Check(free.Excluded, "after the list changes, a device it now covers is marked at once");
            await Task.Delay(350); // let probes that were already on their way finish
            int sentWhenExcluded = counting.To("10.7.0.1");
            await Task.Delay(700);
            Check(counting.To("10.7.0.1") == sentWhenExcluded && Locked(free, () => free.State) == TargetState.Excluded,
                "…and nothing more is sent to it");
            lock (free.Sync)
            {
                var stats = Stats.Compute(free.Final, 0, free.Times.End);
                Check(stats.LossPct == 0 && free.Times.End >= measured, $"being cut off is not recorded as packet loss (loss {stats.LossPct:0.#} %)");
            }

            ExclusionList.Current = ExclusionList.Empty;
            engine.RefreshExclusions();
            Check(await WaitFor(() => counting.To("10.7.0.1") > sentWhenExcluded + 5 && Locked(free, () => free.State) == TargetState.Running), "taking the entry off the list resumes the device");
            Check(await WaitFor(() => counting.To("10.7.0.2") > 0 && !literal.Excluded), "…and devices that were only ever excluded start being measured");

            // ---- Discover
            ExclusionList.Current = ExclusionList.Parse("10.7.1.4-6\n10.7.1.9");
            var sweepNet = new CountingProber(new SimulatedProber(seed: 8) { Exists = _ => true });
            var sweep = Enumerable.Range(1, 14).Select(i => IPAddress.Parse($"10.7.1.{i}")).ToList();
            var found = new ConcurrentBag<IPAddress>();
            int skipped = await NetworkDiscovery.ScanAsync(sweep, new GuardedProber(sweepNet), 200, d => found.Add(d.Address), null, CancellationToken.None);
            var listed = new[] { "10.7.1.4", "10.7.1.5", "10.7.1.6", "10.7.1.9" };
            Check(skipped == 4 && listed.All(a => sweepNet.To(a) == 0) && sweepNet.Sent.Count == 10,
                $"a Discover sweep passes over the listed addresses without touching them ({skipped} skipped, {sweepNet.Sent.Count} of 14 probed)");
            Check(found.Count == 10 && !found.Any(a => listed.Contains(a.ToString())), "…and does not report them");
            Check(NetworkDiscovery.GetMac(IPAddress.Parse("10.7.1.5")) is null, "no hardware-address request goes to a listed address");
            Check(DnsCache.Shared.Lookup(IPAddress.Parse("10.7.1.5")) is null && DnsCache.Shared.Peek(IPAddress.Parse("10.7.1.5")) is null, "no name lookup is started for a listed address");

            // ---- folders count what is really pinged
            var set = new FolderSet();
            var folder = set.Create("Decoys and more", startsPaused: false);
            var a1 = new Target("10.7.1.5");
            var a2 = new Target("10.7.2.1");
            set.Add(folder, a1);
            set.Add(folder, a2);
            TraceEngine.UpdateExcluded(a1);
            TraceEngine.UpdateExcluded(a2);
            Check(a1.Excluded && !a2.Excluded && set.RunningCount(folder) == 1 && !set.IsPaused(folder), "a folder counts a listed device as not being pinged");
            set.SetPaused(folder, true);
            set.SetPaused(folder, false);
            Check(!a1.IsActive && a2.IsActive && set.RunningCount(folder) == 1, "starting the folder starts the others and leaves the listed device alone");
        }
        finally
        {
            ExclusionList.Current = before;
        }
    }

    private static long t_end(Target t) => t.Times.End;
}
