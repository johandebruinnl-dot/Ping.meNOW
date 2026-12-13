using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using PingMeNow.Core.Engine;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;
using PingMeNow.Core.Storage;

namespace PingMeNow.Harness;

/// <summary>Checks of a TCP or UDP port: how they are written, what real sockets report, and how the engine records them.</summary>
internal static partial class SelfTests
{
    private static void PortSyntaxTests()
    {
        static string? Canon(string text) => Endpoint.TryParse(text, out var e) ? e.ToString() : null;

        Check(Endpoint.TryParse("10.0.0.5:5080", out var tcp) && tcp is { Host: "10.0.0.5", Kind: ProbeKind.Tcp, Port: 5080 } && tcp.ToString() == "10.0.0.5:5080", "host:port is a TCP port check");
        Check(Endpoint.TryParse("udp://10.0.0.5:5080", out var udp) && udp is { Host: "10.0.0.5", Kind: ProbeKind.Udp, Port: 5080 } && udp.ToString() == "udp://10.0.0.5:5080", "udp://host:port is a UDP port check");
        Check(Canon("tcp://sip.example.net:5061") == "sip.example.net:5061" && Canon("TCP://Sip.Example.net:5061/") == "Sip.Example.net:5061", "tcp:// is the same as host:port");
        Check(Canon("[2001:db8::1]:443") == "[2001:db8::1]:443" && Canon("udp://[2001:db8::1]:53") == "udp://[2001:db8::1]:53" && Canon("2001:db8::1") == "2001:db8::1" && Canon("[2001:db8::1]") == "2001:db8::1",
            "IPv6 addresses take the port after brackets; without a port they are a plain ping");
        Check(Canon("core-sw1") == "core-sw1" && Canon("https://example.org/path?x=1") == "example.org" && Endpoint.Parse("example.org").Kind == ProbeKind.Icmp, "a host without a port is a ping, as before");
        Check(Canon("https://portal.example.org:8443/login") == "portal.example.org:8443", "a pasted URL with a port becomes a check of that port");
        Check(Canon("10.0.0.5:0") is null && Canon("10.0.0.5:70000") is null && Canon("10.0.0.5:http") is null && Canon("udp://10.0.0.5") is null && Canon("10.0.0.5:") is null,
            "a port must be a number from 1 to 65535, and udp:// needs one");
        Check(Endpoint.HostOf("udp://10.0.5.20:5080") == "10.0.5.20" && Endpoint.HostOf("hp01.example.net:22") == "hp01.example.net" && Endpoint.HostOf("10.0.5.20") == "10.0.5.20", "the host of a port check is the part before the port");

        Check(Endpoint.TryParsePort("5080", out var k1, out int p1) && k1 == ProbeKind.Tcp && p1 == 5080 &&
              Endpoint.TryParsePort("udp/53", out var k2, out int p2) && k2 == ProbeKind.Udp && p2 == 53 &&
              Endpoint.TryParsePort("5060/UDP", out var k3, out int p3) && k3 == ProbeKind.Udp && p3 == 5060 &&
              Endpoint.TryParsePort("tcp:443", out var k4, out int p4) && k4 == ProbeKind.Tcp && p4 == 443 &&
              !Endpoint.TryParsePort("http", out _, out _) && !Endpoint.TryParsePort("0", out _, out _) && !Endpoint.TryParsePort("udp/", out _, out _),
            "a port typed on its own: 5080, udp/53, 5060/udp, tcp:443");

        // lists
        var rejected = new List<string>();
        var quick = TargetParser.ParseList("10.0.0.5 10.0.0.5:5080, udp://10.0.0.5:5080 tcp://10.0.0.6:22; udp://[2001:db8::1]:53", rejected);
        Check(quick.Select(l => l.Host).SequenceEqual(new[] { "10.0.0.5", "10.0.0.5:5080", "udp://10.0.0.5:5080", "10.0.0.6:22", "udp://[2001:db8::1]:53" }) && rejected.Count == 0,
            "the address box takes pings, TCP ports and UDP ports mixed (" + string.Join(" ", quick.Select(l => l.Host)) + ")");
        var lines = TargetParser.ParseLines("10.0.0.5:5080   SIP trunk\nudp://10.0.0.5:5080, SIP trunk (UDP)\n10.0.0.5  the host itself\n10.0.0.0/30\n10.0.0.5:5080", rejected);
        Check(lines.Select(l => l.Host).SequenceEqual(new[] { "10.0.0.5:5080", "udp://10.0.0.5:5080", "10.0.0.5", "10.0.0.1", "10.0.0.2" }) && lines[0].Label == "SIP trunk" && rejected.Count == 0,
            "in a list, the ping of a host and each port on it are separate lines; a block of addresses still expands; a repeat is dropped");

        // the device
        var t = new Target("tcp://10.0.0.5:5080") { FinalHopOnly = false };
        Check(t.Host == "10.0.0.5:5080" && t.HostName == "10.0.0.5" && t.IsPortCheck && t.Probe == ProbeKind.Tcp && t.Port == 5080 && t.FinalHopOnly,
            "a port check is stored in one spelling, knows its bare host, and never traces a route");
        TraceEngine.SetFinalHopOnly(t, false);
        Check(t.FinalHopOnly, "asking a port check to trace the route changes nothing");
        var plain = new Target("10.0.0.5");
        Check(!plain.IsPortCheck && plain.HostName == "10.0.0.5" && !plain.FinalHopOnly, "a plain host is unchanged");

        // the never-ping list judges the host, whatever port is asked for
        var list = ExclusionList.Parse("10.0.5.20\n*.honeynet.example");
        Check(list.ContainsHost("10.0.5.20:5080") && list.ContainsHost("udp://10.0.5.20:53") && list.ContainsHost("decoy.honeynet.example:22") && !list.ContainsHost("10.0.5.21:5080"),
            "a port on a host that is on the never-ping list is on the list too");

        // files
        var profile = new Profile { Name = "Ports" };
        profile.Targets.Add(new TargetConfig { Host = "10.0.0.5", Label = "host" });
        profile.Targets.Add(new TargetConfig { Host = "10.0.0.5:5080", Label = "tcp", IntervalMs = 1000 });
        profile.Targets.Add(new TargetConfig { Host = "udp://10.0.0.5:5080", Label = "udp" });
        var back = Profile.FromXml(XDocument.Parse(profile.ToXml().ToString()), "x");
        Check(back.Targets.Select(x => x.Host).SequenceEqual(new[] { "10.0.0.5", "10.0.0.5:5080", "udp://10.0.0.5:5080" }) && back.Skipped.Count == 0 && back.Targets[1].ToTarget().IsPortCheck,
            "port checks survive an exported file, next to the ping of the same host");
        var ws = new Workspace();
        ws.Targets.Add(TargetConfig.From(new Target("udp://10.0.0.5:53") { Label = "dns" }));
        string dir = Path.Combine(Path.GetTempPath(), "pingmenow-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            ws.Save(Path.Combine(dir, "w.json"));
            var loaded = Workspace.Load(Path.Combine(dir, "w.json")).Targets.Single();
            Check(TargetParser.IsValidHost(loaded.Host) && loaded.ToTarget() is { Probe: ProbeKind.Udp, Port: 53, HostName: "10.0.0.5" }, "…and the settings file");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>Real TCP and UDP sockets, all on 127.0.0.1: nothing leaves this computer.</summary>
    private static async Task PortSocketTests()
    {
        var before = ExclusionList.Current;
        var loopback = IPAddress.Loopback;
        var prober = SocketPortProber.Shared;
        try
        {
            ExclusionList.Current = ExclusionList.Empty;

            // ---- TCP
            var listener = new TcpListener(loopback, 0);
            listener.Start();
            int openPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            int accepted = 0;
            using var stop = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        using var client = await listener.AcceptTcpClientAsync(stop.Token);
                        Interlocked.Increment(ref accepted);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                    catch (Exception) { } // a connection that was already reset when it was accepted: carry on
                }
            });

            var open = await prober.ProbePortAsync(loopback, openPort, udp: false, 2000, null);
            Check(open.State == PortState.Open && open.RttMs >= 0 && open.RttMs < 500, $"TCP: a listening port is Open, with the time the connection took ({open.RttMs:0.00} ms)");
            await Task.Delay(100);
            Check(accepted == 1, "…and the listener saw exactly one connection");

            // a port nothing listens on: take a free one and release it
            var probe = new TcpListener(loopback, 0);
            probe.Start();
            int closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var clock = Stopwatch.StartNew();
            var closed = await prober.ProbePortAsync(loopback, closedPort, udp: false, 5000, null);
            Check(closed.State == PortState.Closed && double.IsNaN(closed.RttMs) && clock.ElapsedMilliseconds < 1000,
                $"TCP: a port nothing listens on is Closed, and that is known at once ({clock.ElapsedMilliseconds} ms; Windows would otherwise retry for two seconds)");
            clock.Restart();
            var hurried = await prober.ProbePortAsync(loopback, closedPort, udp: false, 250, null);
            Check(hurried.State == PortState.Closed && clock.ElapsedMilliseconds < 1000, $"TCP: …also when the time limit is short ({hurried.State} after {clock.ElapsedMilliseconds} ms with a 250 ms limit)");

            // many checks in a row leave nothing behind
            clock.Restart();
            int ok = 0;
            for (int i = 0; i < 300; i++)
                if ((await prober.ProbePortAsync(loopback, openPort, udp: false, 2000, null)).State == PortState.Open) ok++;
            Check(ok == 300, $"TCP: 300 checks in a row all succeed ({clock.ElapsedMilliseconds} ms); connections are reset, so none linger");

            // ---- the never-ping list: the listener must not see a thing. It gets a listener of its own,
            // so that connections of the steps above that are still being accepted cannot be mistaken for it.
            var guarded = new TcpListener(loopback, 0);
            guarded.Start();
            int guardedPort = ((IPEndPoint)guarded.LocalEndpoint).Port;
            int seen = 0;
            _ = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        using var client = await guarded.AcceptTcpClientAsync(stop.Token);
                        Interlocked.Increment(ref seen);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                    catch (Exception) { }
                }
            });
            ExclusionList.Current = ExclusionList.Parse("127.0.0.0/8");
            var blocked = await prober.ProbePortAsync(loopback, guardedPort, udp: false, 2000, null);
            var blockedGuard = await new GuardedProber(new SimulatedProber(), prober).ProbePortAsync(loopback, guardedPort, udp: false, 2000, null);
            var blockedUdp = await prober.ProbePortAsync(loopback, guardedPort, udp: true, 2000, null);
            await Task.Delay(400);
            Check(blocked.State == PortState.Blocked && blockedGuard.State == PortState.Blocked && blockedUdp.State == PortState.Blocked && seen == 0,
                $"a host on the never-ping list gets no connection at all: its listener saw nothing ({seen} connections)");
            ExclusionList.Current = ExclusionList.Empty;
            var allowedAgain = await prober.ProbePortAsync(loopback, guardedPort, udp: false, 2000, null);
            Check(allowedAgain.State == PortState.Open && await WaitFor(() => seen == 1, 2000), "…and off the list again, the same listener sees the connection");
            guarded.Stop();

            // ---- UDP
            using var echo = new UdpClient(new IPEndPoint(loopback, 0));
            int echoPort = ((IPEndPoint)echo.Client.LocalEndPoint!).Port;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var got = await echo.ReceiveAsync(stop.Token);
                        await echo.SendAsync(Encoding.ASCII.GetBytes("pong"), got.RemoteEndPoint, stop.Token);
                    }
                }
                catch (Exception) { }
            });
            var answered = await prober.ProbePortAsync(loopback, echoPort, udp: true, 2000, null);
            Check(answered.State == PortState.Open && answered.RttMs >= 0 && answered.RttMs < 500, $"UDP: a service that answers is Open, with a latency ({answered.RttMs:0.00} ms)");

            using var silent = new UdpClient(new IPEndPoint(loopback, 0));
            int silentPort = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;
            clock.Restart();
            var quiet = await prober.ProbePortAsync(loopback, silentPort, udp: true, 400, null);
            Check(quiet.State == PortState.NoAnswer && clock.ElapsedMilliseconds is >= 300 and < 1500, $"UDP: a service that stays silent gives No answer when the time is up ({clock.ElapsedMilliseconds} ms)");

            using (var temp = new UdpClient(new IPEndPoint(loopback, 0)))
                closedPort = ((IPEndPoint)temp.Client.LocalEndPoint!).Port;
            var refused = await prober.ProbePortAsync(loopback, closedPort, udp: true, 2000, null);
            Check(refused.State == PortState.Closed, $"UDP: a port nothing listens on is Closed, because the computer answers \"port unreachable\" ({refused.State})");

            // what is sent to the well-known services
            Check(UdpPayload.For(53, loopback, null).Length == 17 && UdpPayload.For(123, loopback, null) is { Length: 48 } ntp && ntp[0] == 0x23 &&
                  Encoding.ASCII.GetString(UdpPayload.For(5080, IPAddress.Parse("10.0.0.5"), new IPEndPoint(IPAddress.Parse("10.0.0.9"), 40000))).StartsWith("OPTIONS sip:10.0.0.5:5080 SIP/2.0\r\n") &&
                  UdpPayload.For(9999, loopback, null).Length == 0,
                "UDP: DNS, NTP and SIP ports get a small request of their own protocol; any other port an empty datagram");

            stop.Cancel();
            listener.Stop();
        }
        finally
        {
            ExclusionList.Current = before;
        }
    }

    private static async Task PortEngineTests()
    {
        var before = ExclusionList.Current;
        try
        {
            ExclusionList.Current = ExclusionList.Empty;
            var net = new SimulatedProber(seed: 11) { PortTimeScale = 0.05 };
            var counting = new CountingProber(net);
            net.Define("10.8.0.1", routers: 2, baseLatencyMs: 4, jitterMs: 0).TimeScale = 0.2;
            net.DefinePort("10.8.0.1", 443, udp: false, PortState.Open, latencyMs: 12, jitterMs: 0);
            net.DefinePort("10.8.0.1", 5080, udp: true, PortState.Open, latencyMs: 30, jitterMs: 0);
            net.DefinePort("10.8.0.1", 514, udp: true, PortState.NoAnswer);
            net.DefinePort("10.8.0.1", 8443, udp: false, PortState.NoAnswer);
            using var engine = new TraceEngine(new GuardedProber(counting, net), new EngineSettings { TimeoutMs = 400 });

            var ping = new Target("10.8.0.1") { IntervalMs = 100 };
            var open = new Target("10.8.0.1:443") { IntervalMs = 100, FinalHopOnly = false };
            var sip = new Target("udp://10.8.0.1:5080") { IntervalMs = 100 };
            var closed = new Target("10.8.0.1:25") { IntervalMs = 100 };          // not defined on a host that exists: refused
            var silentUdp = new Target("udp://10.8.0.1:514") { IntervalMs = 100 };
            var silentTcp = new Target("10.8.0.1:8443") { IntervalMs = 100 };
            foreach (var t in new[] { ping, open, sip, closed, silentUdp, silentTcp }) engine.Add(t);
            Check(engine.Find("10.8.0.1") == ping && engine.Find("10.8.0.1:443") == open && engine.Find("udp://10.8.0.1:5080") == sip && engine.Targets.Count == 6,
                "the ping of a host and each port check on it are separate devices");

            Check(await WaitFor(() => new[] { ping, open, sip, closed, silentUdp, silentTcp }.All(t => Locked(t, () => t.Times.End) >= 6), 8000), "every kind of check runs");
            await Task.Delay(500);
            lock (open.Sync)
            {
                var s = Stats.Compute(open.Final, 0, open.Times.End - 1);
                Check(s.LossPct == 0 && Math.Abs(s.Avg - 12) < 1.5 && open.LastPortState == PortState.Open && open.Hops.Count == 0 && open.DestinationHop == 0,
                    $"an open TCP port: the connect time is the latency ({s.Avg:0.0} ms), no loss, no route");
            }
            lock (sip.Sync)
            {
                var s = Stats.Compute(sip.Final, 0, sip.Times.End - 1);
                Check(s.LossPct == 0 && Math.Abs(s.Avg - 30) < 1.5 && sip.LastPortState == PortState.Open, $"a UDP service that answers: latency recorded ({s.Avg:0.0} ms)");
            }
            lock (closed.Sync)
            {
                var s = Stats.Compute(closed.Final, 0, closed.Times.End - 1);
                Check(s.LossPct == 100 && closed.LastPortState == PortState.Closed && Stats.TrailingLost(closed.Final, 3) >= 3, "a closed port: every check counts as lost, and the device knows it was refused, not ignored");
            }
            lock (silentTcp.Sync)
            {
                var s = Stats.Compute(silentTcp.Final, 0, silentTcp.Times.End - 5);
                Check(s.HasData && s.LossPct == 100 && silentTcp.LastPortState == PortState.NoAnswer, "a TCP port that does not answer: lost");
            }
            lock (silentUdp.Sync)
            {
                var s = Stats.Compute(silentUdp.Final, 0, silentUdp.Times.End);
                Check(!s.HasData && Stats.TrailingLost(silentUdp.Final, 3) == 0 && silentUdp.LastPortState == PortState.NoAnswer,
                    "a UDP port that stays silent: neither loss nor a reply is recorded, because it cannot be told which it is");
            }
            Check(counting.To("10.8.0.1") > 0 && Locked(ping, () => ping.DestinationHop) > 0, "the ping of the same host is traced as usual, next to its port checks");

            // an alert for a closed port, none for a silent UDP port
            Check(Core.Alerts.AlertManager.Evaluate(new Core.Alerts.AlertRule { Condition = Core.Alerts.AlertCondition.Down, Count = 3 }, closed, out _) == true &&
                  Core.Alerts.AlertManager.Evaluate(new Core.Alerts.AlertRule { Condition = Core.Alerts.AlertCondition.Down, Count = 3 }, silentUdp, out _) != true,
                "the \"down\" alert fires for a closed port and stays quiet for a silent UDP port");

            // ---- a UDP service that answered and then goes quiet: that is a failure, not "cannot tell"
            var flips = net.DefinePort("10.8.0.1", 5060, udp: true, PortState.Open, latencyMs: 20, jitterMs: 0);
            var trunk = new Target("udp://10.8.0.1:5060") { IntervalMs = 100 };
            engine.Add(trunk);
            Check(await WaitFor(() => Locked(trunk, () => trunk.Times.End) >= 6 && Locked(trunk, () => trunk.HasAnswered)), "a UDP service that answers is remembered as one that answers");
            flips.State = PortState.NoAnswer;
            Check(await WaitFor(() => Locked(trunk, () => Stats.TrailingLost(trunk.Final, 3)) >= 3, 6000), "when it then goes silent, the silence is recorded as lost samples");
            Check(Core.Alerts.AlertManager.Evaluate(new Core.Alerts.AlertRule { Condition = Core.Alerts.AlertCondition.Down, Count = 3 }, trunk, out _) == true &&
                  Locked(trunk, () => trunk.LastPortState) == PortState.NoAnswer,
                "…so the \"down\" alert fires for a service that stopped answering");
            lock (silentUdp.Sync)
                Check(!Stats.Compute(silentUdp.Final, 0, silentUdp.Times.End).HasData && !silentUdp.HasAnswered, "a UDP port that has never answered is still not judged");

            // remembered across a restart: in the settings file, and from restored history
            var saved = TargetConfig.From(trunk);
            Check(saved.Answered && saved.ToTarget().HasAnswered && !TargetConfig.From(silentUdp).Answered, "\"has answered\" is saved with the device");
            var restored = new Target("udp://10.8.0.1:5060") { Paused = true };
            lock (restored.Sync) { restored.Times.Append(DateTime.UtcNow.Ticks); restored.Final.Append(20f); }
            using (var second = new TraceEngine(new GuardedProber(new SimulatedProber()), new EngineSettings()))
            {
                second.Add(restored);
                Check(restored.HasAnswered, "…and is also recognised from restored history that holds a reply");
            }

            // never-ping covers ports
            int icmpBefore = counting.To("10.8.0.1");
            long openBefore = Locked(open, () => open.Times.End);
            ExclusionList.Current = ExclusionList.Parse("10.8.0.1");
            engine.RefreshExclusions();
            await Task.Delay(700);
            long frozen = Locked(open, () => open.Times.End);
            await Task.Delay(600);
            Check(open.Excluded && sip.Excluded && ping.Excluded && Locked(open, () => open.Times.End) == frozen && frozen >= openBefore,
                "putting the host on the never-ping list stops its port checks as well as its ping");
        }
        finally
        {
            ExclusionList.Current = before;
        }
    }
}
