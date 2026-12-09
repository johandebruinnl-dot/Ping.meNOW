using System.Globalization;
using System.Text;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;

namespace PingMeNow.Core.Storage;

public enum CsvLayout
{
    /// <summary>One row per sample time, one column per hop. Usually the easiest to chart in a spreadsheet.</summary>
    RowPerSample,
    /// <summary>One row per hop, one column per sample time.</summary>
    RowPerHop,
}

public static class Exporter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string Cell(float v) => v >= 0f ? v.ToString("0.###", Inv) : float.IsNaN(v) ? "lost" : "";

    private static string Quote(string s) => s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private static string Num(double v, string format = "0.##") => double.IsNaN(v) ? "" : v.ToString(format, Inv);

    /// <summary>Writes the raw samples of a target between two times (UTC ticks) as CSV.</summary>
    public static void WriteSamplesCsv(TextWriter w, Target t, long fromTicks, long toTicks, CsvLayout layout, bool includeTimes)
    {
        lock (t.Sync)
        {
            var (from, to) = t.IndexRange(fromTicks, toTicks);
            int hops = t.VisibleHopCount;
            var columns = new List<(string Title, ChunkedBuffer<float> Series)>();
            for (int h = 0; h < hops; h++)
            {
                var hop = t.Hops[h];
                columns.Add(($"Hop {hop.Ttl}" + (hop.Address is null ? "" : $" ({hop.Address})"), hop.Samples));
            }
            columns.Add(($"Destination ({t.Address?.ToString() ?? t.Host})", t.Final));

            if (layout == CsvLayout.RowPerSample)
            {
                w.WriteLine((includeTimes ? "Time," : "") + string.Join(",", columns.Select(c => Quote(c.Title))));
                for (long i = from; i < to; i++)
                {
                    if (includeTimes) { w.Write(new DateTime(t.Times.Get(i), DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", Inv)); w.Write(','); }
                    for (int c = 0; c < columns.Count; c++)
                    {
                        if (c > 0) w.Write(',');
                        w.Write(Cell(columns[c].Series.Get(i)));
                    }
                    w.WriteLine();
                }
            }
            else
            {
                if (includeTimes)
                {
                    w.Write("Hop");
                    for (long i = from; i < to; i++) { w.Write(','); w.Write(new DateTime(t.Times.Get(i), DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", Inv)); }
                    w.WriteLine();
                }
                foreach (var (title, series) in columns)
                {
                    w.Write(Quote(title));
                    for (long i = from; i < to; i++) { w.Write(','); w.Write(Cell(series.Get(i))); }
                    w.WriteLine();
                }
            }
        }
    }

    /// <summary>One line per target with its statistics over the given period.</summary>
    public static void WriteSummaryCsv(TextWriter w, IEnumerable<Target> targets, long fromTicks, long toTicks)
    {
        w.WriteLine("Name,Host,Address,Hops,Sent,Lost,Loss %,Min ms,Avg ms,Max ms,Last ms,Jitter ms,MOS (est.)");
        foreach (var t in targets)
        {
            lock (t.Sync)
            {
                var (from, to) = t.IndexRange(fromTicks, toTicks);
                var s = Stats.Compute(t.Final, from, to);
                w.WriteLine(string.Join(",", Quote(t.DisplayName), Quote(t.Host), t.Address?.ToString() ?? "",
                    t.DestinationHop > 0 ? t.DestinationHop.ToString(Inv) : "", s.Count.ToString(Inv), s.Lost.ToString(Inv),
                    Num(s.LossPct, "0.#"), Num(s.Min), Num(s.Avg), Num(s.Max), s.CurLost ? "lost" : Num(s.Cur), Num(s.Jitter), Num(s.Mos)));
            }
        }
    }

    /// <summary>A plain-text hop table, handy for pasting into a ticket or an e-mail.</summary>
    public static string TraceReport(Target t, long fromTicks, long toTicks)
    {
        var sb = new StringBuilder();
        lock (t.Sync)
        {
            var (from, to) = t.IndexRange(fromTicks, toTicks);
            sb.AppendLine($"{AppInfo.ProductName} trace to {t.DisplayName}" + (t.Address is null ? "" : $" [{t.Address}]"));
            if (to > from)
            {
                var a = new DateTime(t.Times.Get(from), DateTimeKind.Utc).ToLocalTime();
                var b = new DateTime(t.Times.Get(to - 1), DateTimeKind.Utc).ToLocalTime();
                sb.AppendLine($"Period: {a:yyyy-MM-dd HH:mm:ss} to {b:yyyy-MM-dd HH:mm:ss}, interval {t.IntervalMs / 1000.0:0.###} s");
            }
            sb.AppendLine();
            sb.AppendLine("Hop  Sent  Loss%    Avg    Min    Max   Last  Jitter  Address                                  Name");

            void Row(string hop, SeriesStats s, string address, string name)
            {
                string F(double v) => double.IsNaN(v) ? "     -" : v.ToString("0.0", Inv).PadLeft(6);
                sb.Append(hop.PadLeft(3)).Append(s.Count.ToString(Inv).PadLeft(6)).Append(Num(s.LossPct, "0.0").PadLeft(7))
                  .Append(' ').Append(F(s.Avg)).Append(' ').Append(F(s.Min)).Append(' ').Append(F(s.Max)).Append(' ')
                  .Append(s.CurLost ? "  lost" : F(s.Cur)).Append("  ").Append(F(s.Jitter)).Append("  ")
                  .Append(address.PadRight(40)).Append(' ').AppendLine(name);
            }

            int hops = t.VisibleHopCount;
            for (int h = 0; h < hops; h++)
            {
                var hop = t.Hops[h];
                var s = Stats.Compute(hop.Samples, from, to);
                string name = hop.Address is null ? "" : DnsCache.Shared.Peek(hop.Address) ?? "";
                Row(hop.Ttl.ToString(Inv), s, hop.Address?.ToString() ?? "*", name);
            }
            if (t.DestinationHop == 0)
            {
                var s = Stats.Compute(t.Final, from, to);
                Row("-", s, t.Address?.ToString() ?? t.Host, t.FinalHopOnly ? "(destination, route not traced)" : "(destination, not answering)");
            }
            var f = Stats.Compute(t.Final, from, to);
            sb.AppendLine();
            sb.AppendLine($"Destination: {Num(f.LossPct, "0.0")}% loss, avg {Num(f.Avg, "0.0")} ms, jitter {Num(f.Jitter, "0.0")} ms, estimated MOS {Num(f.Mos, "0.00")}");
        }
        return sb.ToString();
    }
}
