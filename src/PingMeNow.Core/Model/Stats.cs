namespace PingMeNow.Core.Model;

/// <summary>Summary of one series over a range of samples. Latency figures are NaN when nothing answered.</summary>
public readonly record struct SeriesStats(
    int Count, int Lost, double Min, double Avg, double Max,
    double Cur, bool CurLost, double Jitter, double LossPct, double Mos)
{
    public static readonly SeriesStats Empty = new(0, 0, double.NaN, double.NaN, double.NaN, double.NaN, false, double.NaN, double.NaN, double.NaN);
    public bool HasData => Count > 0;
    public int Replies => Count - Lost;
}

public static class Stats
{
    /// <summary>
    /// Computes statistics over cycle indexes [from, to). Unfinished and unprobed samples are ignored.
    /// Jitter is the mean absolute difference between consecutive answered samples.
    /// </summary>
    public static SeriesStats Compute(ChunkedBuffer<float> series, long from, long to)
    {
        from = Math.Max(from, series.First);
        to = Math.Min(to, series.End);
        int count = 0, lost = 0, jitterN = 0;
        double min = double.PositiveInfinity, max = double.NegativeInfinity, sum = 0, jitterSum = 0;
        double prev = double.NaN;
        float last = Sample.None;

        for (long i = from; i < to; i++)
        {
            float v = series.Get(i);
            if (v >= 0f)
            {
                count++;
                sum += v;
                if (v < min) min = v;
                if (v > max) max = v;
                if (!double.IsNaN(prev)) { jitterSum += Math.Abs(v - prev); jitterN++; }
                prev = v;
                last = v;
            }
            else if (float.IsNaN(v))
            {
                count++;
                lost++;
                last = v;
            }
        }

        if (count == 0) return SeriesStats.Empty;
        int replies = count - lost;
        double lossPct = 100.0 * lost / count;
        if (replies == 0)
            return new SeriesStats(count, lost, double.NaN, double.NaN, double.NaN, double.NaN, true, double.NaN, lossPct, 1.0);

        double avg = sum / replies;
        double jitter = jitterN > 0 ? jitterSum / jitterN : 0;
        return new SeriesStats(count, lost, min, avg, max,
            Sample.IsReply(last) ? last : double.NaN, Sample.IsLost(last), jitter, lossPct,
            Quality.EstimateMos(avg, jitter, lossPct));
    }

    /// <summary>Number of consecutive lost samples at the end of the series (ignoring unfinished ones).</summary>
    public static int TrailingLost(ChunkedBuffer<float> series, int limit)
    {
        int n = 0;
        for (long i = series.End - 1; i >= series.First && n < limit; i--)
        {
            float v = series.Get(i);
            if (float.IsNaN(v)) n++;
            else if (v >= 0f) break;
        }
        return n;
    }
}

public static class Quality
{
    /// <summary>
    /// Estimated voice quality (Mean Opinion Score, 1.0 - 4.4) from latency, jitter and loss, using the
    /// widely used simplified ITU-T G.107 E-model for a G.711 call. It is an estimate for comparing
    /// links, not a measurement of an actual call.
    /// </summary>
    public static double EstimateMos(double avgLatencyMs, double jitterMs, double lossPct)
    {
        if (double.IsNaN(avgLatencyMs)) return double.NaN;
        double effective = avgLatencyMs + jitterMs * 2 + 10;
        double r = effective < 160 ? 93.2 - effective / 40 : 93.2 - (effective - 120) / 10;
        r -= lossPct * 2.5;
        r = Math.Clamp(r, 0, 100);
        double mos = 1 + 0.035 * r + 0.000007 * r * (r - 60) * (100 - r);
        return Math.Clamp(mos, 1.0, 5.0);
    }
}

/// <summary>What happened inside one pixel-wide slice of a timeline.</summary>
public struct TimeBucket
{
    public float Min, Max, Sum;
    public int Replies, Lost;

    public readonly bool HasData => Replies + Lost > 0;
    public readonly float Avg => Replies > 0 ? Sum / Replies : float.NaN;
    public readonly float LossFraction => Replies + Lost > 0 ? (float)Lost / (Replies + Lost) : 0f;

    internal void Add(float v)
    {
        if (v >= 0f)
        {
            if (Replies == 0) { Min = v; Max = v; }
            else { if (v < Min) Min = v; if (v > Max) Max = v; }
            Sum += v;
            Replies++;
        }
        else if (float.IsNaN(v)) Lost++;
    }
}

public static class Timeline
{
    /// <summary>
    /// Distributes the samples of a series that fall in [fromTicks, toTicks) over <paramref name="columns"/>
    /// equal time slices. A sample covers the time until the next one (so sparse data draws as wide bars),
    /// capped so that pauses and outages stay visible as gaps. Call while holding the target's lock.
    /// Returns the largest latency seen.
    /// </summary>
    public static float FillBuckets(Target target, ChunkedBuffer<float> series, long fromTicks, long toTicks, TimeBucket[] buckets, int columns)
    {
        Array.Clear(buckets, 0, columns);
        if (columns <= 0 || toTicks <= fromTicks) return 0f;

        long maxSpan = Math.Max(target.IntervalMs, 100) * TimeSpan.TicksPerMillisecond * 5 / 2;
        double scale = (double)columns / (toTicks - fromTicks);
        // Start one sample early so a bar that begins left of the window still reaches into it.
        long from = Math.Max(target.LowerBound(fromTicks) - 1, Math.Max(target.Times.First, series.First));
        long to = Math.Min(target.LowerBound(toTicks), series.End);
        float peak = 0f;

        for (long i = from; i < to; i++)
        {
            float v = series.Get(i);
            if (!Sample.IsResult(v)) continue;
            long t = target.Times.Get(i);
            long next = i + 1 < target.Times.End ? target.Times.Get(i + 1) : t + maxSpan * 2 / 5;
            if (next - t > maxSpan) next = t + maxSpan * 2 / 5;

            int c0 = (int)Math.Floor((t - fromTicks) * scale);
            int c1 = (int)Math.Ceiling((next - fromTicks) * scale) - 1;
            if (c1 < c0) c1 = c0;
            if (c1 < 0 || c0 >= columns) continue;
            c0 = Math.Max(c0, 0);
            c1 = Math.Min(c1, columns - 1);
            for (int c = c0; c <= c1; c++) buckets[c].Add(v);
            if (v > peak) peak = v;
        }
        return peak;
    }
}
