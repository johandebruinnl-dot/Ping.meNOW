using System.Net;

namespace PingMeNow.Core.Net;

/// <summary>
/// A stand-in for the network, used by the self-tests and by demo mode. Each destination gets a
/// deterministic synthetic route whose latency, jitter and loss can be scripted.
/// </summary>
public sealed class SimulatedProber : IProber
{
    public sealed class Route
    {
        /// <summary>Routers on the way, nearest first. A null entry is a router that never answers.</summary>
        public List<IPAddress?> Routers { get; } = new();
        public double BaseLatencyMs { get; set; } = 20;
        public double JitterMs { get; set; } = 2;
        public double LossPct { get; set; }
        /// <summary>When false the destination does not answer (the routers still do).</summary>
        public bool DestinationUp { get; set; } = true;
        /// <summary>Scales how long simulated replies take to arrive (0 = instantly).</summary>
        public double TimeScale { get; set; } = 1;
        /// <summary>Optional extra latency as a function of time, for scripted incidents.</summary>
        public Func<DateTime, double>? ExtraLatency { get; set; }
        /// <summary>Optional loss override as a function of time.</summary>
        public Func<DateTime, double>? LossOverride { get; set; }
        /// <summary>Share of TTL-exceeded replies a router withholds (hop number to percent), as a rate-limiting router does.</summary>
        public Dictionary<int, double> RouterLossPct { get; } = new();
    }

    /// <summary>Optional test for whether an address without a defined route exists at all (used by discovery).</summary>
    public Func<IPAddress, bool>? Exists { get; set; }

    private readonly Dictionary<IPAddress, Route> _routes = new();
    private readonly HashSet<IPAddress> _defined = new();
    private readonly object _gate = new();
    private readonly Random _random;

    public SimulatedProber(int seed = 12345) => _random = new Random(seed);

    public Route this[IPAddress destination]
    {
        get { lock (_gate) return GetOrCreate(destination); }
    }

    public Route Define(string destination, int routers, double baseLatencyMs, double jitterMs = 2, double lossPct = 0)
    {
        var address = IPAddress.Parse(destination);
        var route = new Route { BaseLatencyMs = baseLatencyMs, JitterMs = jitterMs, LossPct = lossPct };
        var bytes = address.GetAddressBytes();
        for (int i = 0; i < routers; i++)
            route.Routers.Add(i == 0 ? IPAddress.Parse("192.168.1.1") : new IPAddress(new byte[] { 10, bytes[^2], bytes[^1], (byte)(i + 1) }));
        lock (_gate) { _routes[address] = route; _defined.Add(address); }
        return route;
    }

    private Route GetOrCreate(IPAddress destination)
    {
        if (_routes.TryGetValue(destination, out var route)) return route;
        var bytes = destination.GetAddressBytes();
        int routers = 3 + bytes[^1] % 9;
        route = new Route { BaseLatencyMs = 8 + bytes[^1] % 60, JitterMs = 1 + bytes[^2] % 6 };
        for (int i = 0; i < routers; i++)
            route.Routers.Add(i == 0 ? IPAddress.Parse("192.168.1.1") : new IPAddress(new byte[] { 10, bytes[^2], bytes[^1], (byte)(i + 1) }));
        _routes[destination] = route;
        return route;
    }

    public async Task<ProbeResult> SendAsync(IPAddress destination, int ttl, int timeoutMs, int payloadSize, bool dontFragment, IPAddress? source)
    {
        var result = Simulate(destination, ttl, timeoutMs, DateTime.UtcNow, out double timeScale);
        int wait = (int)((result.Responded ? result.RttMs : timeoutMs) * timeScale);
        if (wait > 0) await Task.Delay(wait).ConfigureAwait(false); else await Task.Yield();
        return result;
    }

    /// <summary>Works out what a probe sent at the given moment would return, without waiting.</summary>
    public ProbeResult Simulate(IPAddress destination, int ttl, int timeoutMs, DateTime whenUtc) =>
        Simulate(destination, ttl, timeoutMs, whenUtc, out _);

    private ProbeResult Simulate(IPAddress destination, int ttl, int timeoutMs, DateTime whenUtc, out double timeScale)
    {
        Route route;
        double roll, noise;
        bool known;
        lock (_gate)
        {
            known = _defined.Contains(destination);
            route = GetOrCreate(destination);
            roll = _random.NextDouble() * 100;
            noise = _random.NextDouble() + _random.NextDouble() - 1; // roughly bell-shaped, -1..1
        }
        timeScale = route.TimeScale;

        int hops = route.Routers.Count + 1;
        bool reachesDestination = ttl >= hops;
        int position = reachesDestination ? hops : ttl;
        double loss = route.LossOverride?.Invoke(whenUtc) ?? route.LossPct;
        double extra = route.ExtraLatency?.Invoke(whenUtc) ?? 0;
        bool exists = known || Exists is null || Exists(destination);

        IPAddress? responder = reachesDestination ? destination : route.Routers[ttl - 1];
        double routerLoss = !reachesDestination && route.RouterLossPct.TryGetValue(ttl, out double rl) ? rl : 0.5; // routers drop the odd reply
        bool lost = responder is null
                    || (reachesDestination && (!exists || !route.DestinationUp || roll < loss))
                    || (!reachesDestination && roll < routerLoss);
        if (lost) return new ProbeResult(ProbeStatus.TimedOut, null, double.NaN, 11010);

        double share = (double)position / hops;
        double rtt = Math.Max(0, Math.Round(route.BaseLatencyMs * share + extra * share + noise * route.JitterMs * (0.4 + share)));
        if (rtt >= timeoutMs) return new ProbeResult(ProbeStatus.TimedOut, null, double.NaN, 11010);
        return new ProbeResult(reachesDestination ? ProbeStatus.Reply : ProbeStatus.TtlExpired, responder, rtt, reachesDestination ? 0u : 11013u);
    }
}
