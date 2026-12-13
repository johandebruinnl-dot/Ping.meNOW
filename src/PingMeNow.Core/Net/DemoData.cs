using System.Net;
using PingMeNow.Core.Model;

namespace PingMeNow.Core.Net;

/// <summary>
/// A small fictional network for demo mode (--demo): a handful of devices with scripted behaviour,
/// complete with history, so every part of the app can be shown without sending a single packet.
/// </summary>
public static class DemoData
{
    public static List<Target> Create(SimulatedProber net, DateTime nowUtc, TimeSpan history)
    {
        var targets = new List<Target>();

        Target Add(string address, string label, int routers, double latency, double jitter, double loss, bool finalHopOnly, int intervalMs,
            Action<SimulatedProber.Route>? shape = null, params string[] routerNames)
        {
            var route = net.Define(address, routers, latency, jitter, loss);
            shape?.Invoke(route);
            for (int i = 0; i < route.Routers.Count && i < routerNames.Length; i++)
                if (route.Routers[i] is { } r && routerNames[i].Length > 0) DnsCache.Shared.Seed(r, routerNames[i]);
            var t = new Target(address) { Label = label, IntervalMs = intervalMs, FinalHopOnly = finalHopOnly };
            Seed(t, net, IPAddress.Parse(address), nowUtc - history, nowUtc);
            targets.Add(t);
            return t;
        }

        Add("10.10.0.1", "Core switch A", 1, 1, 0.6, 0, true, 2500);
        Add("10.10.0.2", "Core switch B", 1, 1, 0.6, 0, true, 2500);
        Add("10.10.0.254", "Edge firewall", 1, 2, 0.8, 0, true, 2500);

        Add("10.20.0.1", "Branch office Rotterdam", 5, 18, 2.5, 0.2, false, 2500,
            r => r.RouterLossPct[3] = 58, // a router that rations its replies: loss that does not carry through
            "gw.hq.example.net", "edge1.hq.example.net", "ae4.cr1.ams.example-isp.net", "xe-0-1.cr2.rtm.example-isp.net", "cpe.rotterdam.example.net");

        var lyon = Add("10.30.0.1", "Branch office Lyon", 7, 34, 3, 0.3, false, 2500,
            r =>
            {
                // an incident a quarter of an hour ago: congestion on the way, then back to normal
                DateTime from = nowUtc.AddMinutes(-15), to = nowUtc.AddMinutes(-10.5);
                r.ExtraLatency = t => t >= from && t <= to ? 190 + 50 * Math.Sin((t - from).TotalSeconds / 9) : 0;
                r.LossOverride = t => t >= from && t <= to ? 17 : 0.3;
            },
            "gw.hq.example.net", "edge1.hq.example.net", "ae4.cr1.ams.example-isp.net", "be12.cr1.bru.example-isp.net",
            "be7.cr3.par.example-isp.net", "xe-2-0.ar1.lys.example-isp.net", "cpe.lyon.example.net");
        lock (lyon.Sync)
        {
            lyon.PinnedHops.Add(5);
            lyon.Comments.Add(new Comment { TimeUtc = nowUtc.AddMinutes(-14.6), Text = "Users in Lyon report slow file shares" });
        }

        Add("172.16.50.1", "Datacenter WAN link", 4, 9, 1.2, 0, false, 1000, null,
            "gw.hq.example.net", "edge1.hq.example.net", "dc-wan1.example.net", "dc-core1.example.net");

        Add("198.51.100.53", "DNS resolver", 7, 22, 2, 0, false, 2500,
            r => r.Routers[3] = null, // one router on the way never answers trace probes
            "gw.hq.example.net", "edge1.hq.example.net", "ae4.cr1.ams.example-isp.net", "", "ix-ae2.example-ix.net", "anycast-edge.example-dns.net", "");

        Add("203.0.113.20", "VoIP gateway", 8, 46, 16, 2.2, false, 1000, null,
            "gw.hq.example.net", "edge1.hq.example.net", "ae4.cr1.ams.example-isp.net", "be3.cr1.fra.example-isp.net",
            "ae1.peer.fra.example-voice.net", "core2.fra.example-voice.net", "sbc-pool.example-voice.net", "");

        Add("192.0.2.80", "Backup site", 6, 28, 2, 0, false, 2500,
            r =>
            {
                DateTime down = nowUtc.AddMinutes(-2.2);
                r.LossOverride = t => t >= down ? 100 : 0; // went dark a couple of minutes ago and stays down
            },
            "gw.hq.example.net", "edge1.hq.example.net", "ae4.cr1.ams.example-isp.net", "be9.cr2.ham.example-isp.net", "ar1.ham.example-isp.net", "cpe.backup.example.net");

        Add("10.40.0.5", "Guest Wi-Fi controller", 3, 138, 22, 0.8, false, 5000, null,
            "gw.hq.example.net", "wlan-dist1.example.net", "wlan-ctl.example.net");

        // Two port checks next to the pings: a TCP port that accepts connections and a UDP service that answers.
        Target AddPort(string endpoint, string label, double latency, double jitter, int intervalMs)
        {
            var t = new Target(endpoint) { Label = label, IntervalMs = intervalMs };
            net.DefinePort(t.HostName, t.Port, t.Probe == ProbeKind.Udp, PortState.Open, latency, jitter);
            lock (t.Sync)
            {
                var address = IPAddress.Parse(t.HostName);
                t.Address = address;
                long step = intervalMs * TimeSpan.TicksPerMillisecond;
                for (long ticks = (nowUtc - history).Ticks; ticks < nowUtc.Ticks - step / 2; ticks += step)
                {
                    var r = net.SimulatePort(address, t.Port, t.Probe == ProbeKind.Udp, new DateTime(ticks, DateTimeKind.Utc));
                    t.Times.Append(ticks);
                    t.Final.Append(r.State == PortState.Open ? (float)r.RttMs : Sample.Lost);
                }
                t.LastPortState = PortState.Open;
                t.Version++;
            }
            targets.Add(t);
            return t;
        }
        // ports on the first core switch, for trying "Add a port check": SSH answers, syslog (UDP) stays silent, the rest is closed
        net.DefinePort("10.10.0.1", 22, udp: false, PortState.Open, 1.4, 0.4);
        net.DefinePort("10.10.0.1", 514, udp: true, PortState.NoAnswer);
        AddPort("172.16.50.10:443", "Intranet portal  TCP 443", 9, 1.5, 2500);
        AddPort("udp://203.0.113.20:5080", "VoIP gateway  UDP 5080 (SIP)", 47, 6, 2500);

        // A folder that has not been started: its devices are listed, but nothing is sent to them.
        for (int i = 1; i <= 12; i++)
        {
            string address = $"10.10.1.{10 + i}";
            net.Define(address, 1, 1.2 + i % 4 * 0.3, 0.5, 0);
            targets.Add(new Target(address) { Label = $"Access switch {i:00}", IntervalMs = 5000, FinalHopOnly = true, Paused = true });
        }

        net.Exists = address => address.GetAddressBytes()[^1] % 6 == 1 || address.GetAddressBytes()[^1] == 254;
        return targets;
    }

    /// <summary>The folder a demo device belongs in.</summary>
    public static string FolderFor(Target t)
    {
        string label = t.Label;
        if (label.StartsWith("Access switch")) return "Access switches";
        if (label.StartsWith("Core switch") || label == "Edge firewall") return "Core network";
        if (label.StartsWith("Branch office") || label == "Backup site") return "Branch offices";
        return "Services";
    }

    /// <summary>Fills a target with the samples the simulated network would have produced over a past period.</summary>
    private static void Seed(Target t, SimulatedProber net, IPAddress address, DateTime fromUtc, DateTime toUtc)
    {
        var route = net[address];
        int hops = route.Routers.Count + 1;
        lock (t.Sync)
        {
            t.Address = address;
            if (!t.FinalHopOnly)
                for (int ttl = 1; ttl <= hops; ttl++) t.Hops.Add(new HopData(ttl, 0));

            long step = t.IntervalMs * TimeSpan.TicksPerMillisecond;
            for (long ticks = fromUtc.Ticks; ticks < toUtc.Ticks - step / 2; ticks += step)
            {
                var when = new DateTime(ticks, DateTimeKind.Utc);
                long index = t.Times.End;
                t.Times.Append(ticks);
                if (t.FinalHopOnly)
                {
                    var r = net.Simulate(address, 128, 3000, when);
                    t.Final.Append(r.Responded ? (float)r.RttMs : Sample.Lost);
                    continue;
                }
                float final = Sample.Lost;
                for (int ttl = 1; ttl <= hops; ttl++)
                {
                    var r = net.Simulate(address, ttl, 3000, when);
                    var hop = t.Hops[ttl - 1];
                    float v = r.Responded ? (float)r.RttMs : Sample.Lost;
                    hop.Samples.Append(v);
                    var responder = ttl == hops ? address : r.Address;
                    if (responder is not null && r.Responded && !responder.Equals(hop.Address))
                    {
                        hop.Address = responder;
                        hop.AddressHistory.Add((index, responder));
                        hop.SeenAddresses.Add(responder);
                    }
                    if (ttl == hops) final = v;
                }
                t.Final.Append(final);
            }
            t.DestinationHop = t.FinalHopOnly ? 0 : hops;
            t.LastRespondingHop = t.DestinationHop;
            t.Version++;
        }
    }
}
