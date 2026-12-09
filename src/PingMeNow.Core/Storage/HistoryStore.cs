using System.IO.Compression;
using System.Net;
using System.Text;
using PingMeNow.Core.Model;

namespace PingMeNow.Core.Storage;

/// <summary>
/// Saves and restores the measurements, so graphs survive a restart. One compressed binary file holds
/// the most recent samples of every target.
/// </summary>
public static class HistoryStore
{
    private const uint Magic = 0x31485348; // "HSH1"
    /// <summary>Upper bound of samples written per target, which keeps the file and the save time bounded.</summary>
    public const int MaxSamplesPerTarget = 30000;

    public static string DefaultPath => Path.Combine(AppInfo.DataDirectory, "history.bin");

    private sealed class Snapshot
    {
        public Guid Id;
        public string Host = "";
        public string Address = "";
        public int DestinationHop, LastRespondingHop;
        public long[] Times = Array.Empty<long>();
        public float[] Final = Array.Empty<float>();
        public List<(int Ttl, string Address, float[] Samples, List<(long Index, string Address)> History)> Hops = new();
        public List<RouteChange> RouteChanges = new();
    }

    public static void Save(string path, IEnumerable<Target> targets)
    {
        var snapshots = new List<Snapshot>();
        foreach (var t in targets)
        {
            lock (t.Sync)
            {
                long end = t.Times.End;
                long start = Math.Max(t.Times.First, end - MaxSamplesPerTarget);
                int n = (int)(end - start);
                if (n <= 0) continue;

                var s = new Snapshot
                {
                    Id = t.Id, Host = t.Host, Address = t.Address?.ToString() ?? "",
                    DestinationHop = t.DestinationHop, LastRespondingHop = t.LastRespondingHop,
                    Times = new long[n], Final = new float[n],
                };
                for (int i = 0; i < n; i++)
                {
                    s.Times[i] = t.Times.Get(start + i);
                    s.Final[i] = Settle(t.Final.Get(start + i));
                }
                foreach (var hop in t.Hops)
                {
                    var samples = new float[n];
                    bool any = false;
                    for (int i = 0; i < n; i++)
                    {
                        samples[i] = Settle(hop.Samples.Get(start + i));
                        any |= Sample.IsResult(samples[i]);
                    }
                    if (!any && hop.Address is null) continue;
                    var history = hop.AddressHistory.Select(h => (Math.Max(0, h.Index - start), h.Address.ToString())).ToList();
                    s.Hops.Add((hop.Ttl, hop.Address?.ToString() ?? "", samples, history));
                }
                long firstTicks = s.Times[0];
                s.RouteChanges = t.RouteChanges.Where(r => r.TimeUtc.Ticks >= firstTicks).TakeLast(500).ToList();
                snapshots.Add(s);
            }
        }

        string tmp = path + ".tmp";
        using (var file = File.Create(tmp))
        using (var gz = new GZipStream(file, CompressionLevel.Fastest))
        using (var w = new BinaryWriter(gz, Encoding.UTF8))
        {
            w.Write(Magic);
            w.Write(snapshots.Count);
            foreach (var s in snapshots)
            {
                w.Write(s.Id.ToByteArray());
                w.Write(s.Host);
                w.Write(s.Address);
                w.Write(s.DestinationHop);
                w.Write(s.LastRespondingHop);
                w.Write(s.Times.Length);
                WriteArray(w, s.Times);
                WriteArray(w, s.Final);
                w.Write(s.Hops.Count);
                foreach (var (ttl, address, samples, history) in s.Hops)
                {
                    w.Write(ttl);
                    w.Write(address);
                    WriteArray(w, samples);
                    w.Write(history.Count);
                    foreach (var (index, a) in history) { w.Write(index); w.Write(a); }
                }
                w.Write(s.RouteChanges.Count);
                foreach (var r in s.RouteChanges)
                {
                    w.Write(r.TimeUtc.Ticks);
                    w.Write(r.Hop);
                    w.Write(r.OldAddress?.ToString() ?? "");
                    w.Write(r.NewAddress.ToString());
                }
            }
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>A probe that was still in flight when we saved never got its answer recorded.</summary>
    private static float Settle(float v) => v == Sample.Pending ? Sample.None : v;

    /// <summary>
    /// Restores measurements into freshly created targets (matched by id and host). Call before the
    /// targets are handed to the engine. Returns how many targets got their history back.
    /// </summary>
    public static int Load(string path, IEnumerable<Target> targets, long notBeforeTicks)
    {
        if (!File.Exists(path)) return 0;
        var byId = targets.ToDictionary(t => t.Id);
        int restored = 0;
        try
        {
            using var file = File.OpenRead(path);
            using var gz = new GZipStream(file, CompressionMode.Decompress);
            using var r = new BinaryReader(gz, Encoding.UTF8);
            if (r.ReadUInt32() != Magic) return 0;
            int count = r.ReadInt32();
            for (int k = 0; k < count; k++)
            {
                var id = new Guid(r.ReadBytes(16));
                string host = r.ReadString();
                string address = r.ReadString();
                int destinationHop = r.ReadInt32();
                int lastResponding = r.ReadInt32();
                int n = r.ReadInt32();
                long[] times = ReadLongs(r, n);
                float[] final = ReadFloats(r, n);
                int hopCount = r.ReadInt32();
                var hops = new List<(int Ttl, string Address, float[] Samples, List<(long, string)> History)>();
                for (int h = 0; h < hopCount; h++)
                {
                    int ttl = r.ReadInt32();
                    string hopAddress = r.ReadString();
                    float[] samples = ReadFloats(r, n);
                    int historyCount = r.ReadInt32();
                    var history = new List<(long, string)>(historyCount);
                    for (int i = 0; i < historyCount; i++) history.Add((r.ReadInt64(), r.ReadString()));
                    hops.Add((ttl, hopAddress, samples, history));
                }
                int changeCount = r.ReadInt32();
                var changes = new List<RouteChange>(changeCount);
                for (int i = 0; i < changeCount; i++)
                {
                    long ticks = r.ReadInt64();
                    int hop = r.ReadInt32();
                    string oldAddress = r.ReadString(), newAddress = r.ReadString();
                    if (IPAddress.TryParse(newAddress, out var na))
                        changes.Add(new RouteChange(new DateTime(ticks, DateTimeKind.Utc), hop, IPAddress.TryParse(oldAddress, out var oa) ? oa : null, na));
                }

                if (!byId.TryGetValue(id, out var t) || !string.Equals(t.Host, host, StringComparison.OrdinalIgnoreCase)) continue;
                lock (t.Sync)
                {
                    if (t.Times.End != 0) continue; // already has data
                    int skip = 0;
                    while (skip < n && times[skip] < notBeforeTicks) skip++;
                    if (skip >= n) continue;

                    int maxTtl = hops.Count == 0 ? 0 : hops.Max(h => h.Ttl);
                    for (int ttl = 1; ttl <= maxTtl; ttl++) t.Hops.Add(new HopData(ttl, 0));
                    var byTtl = hops.ToDictionary(h => h.Ttl);
                    for (int i = skip; i < n; i++)
                    {
                        t.Times.Append(times[i]);
                        t.Final.Append(final[i]);
                        foreach (var hop in t.Hops)
                            hop.Samples.Append(byTtl.TryGetValue(hop.Ttl, out var src) ? src.Samples[i] : Sample.None);
                    }
                    foreach (var hop in t.Hops)
                    {
                        if (!byTtl.TryGetValue(hop.Ttl, out var src)) continue;
                        if (IPAddress.TryParse(src.Address, out var a)) { hop.Address = a; hop.SeenAddresses.Add(a); }
                        foreach (var (index, text) in src.History)
                        {
                            if (!IPAddress.TryParse(text, out var ha)) continue;
                            hop.AddressHistory.Add((Math.Max(0, index - skip), ha));
                            hop.SeenAddresses.Add(ha);
                        }
                    }
                    if (IPAddress.TryParse(address, out var ta)) t.Address = ta;
                    t.DestinationHop = Math.Min(destinationHop, t.Hops.Count);
                    t.LastRespondingHop = Math.Min(lastResponding, t.Hops.Count);
                    t.RouteChanges.AddRange(changes);
                    t.Version++;
                    restored++;
                }
            }
        }
        catch (Exception)
        {
            // a truncated or older file: whatever was restored so far is kept
        }
        return restored;
    }

    private static void WriteArray(BinaryWriter w, long[] values)
    {
        w.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()));
    }

    private static void WriteArray(BinaryWriter w, float[] values)
    {
        w.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()));
    }

    private static long[] ReadLongs(BinaryReader r, int n)
    {
        var values = new long[n];
        ReadExactly(r, System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()));
        return values;
    }

    private static float[] ReadFloats(BinaryReader r, int n)
    {
        var values = new float[n];
        ReadExactly(r, System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()));
        return values;
    }

    private static void ReadExactly(BinaryReader r, Span<byte> destination)
    {
        while (destination.Length > 0)
        {
            int read = r.Read(destination);
            if (read <= 0) throw new EndOfStreamException();
            destination = destination[read..];
        }
    }
}
