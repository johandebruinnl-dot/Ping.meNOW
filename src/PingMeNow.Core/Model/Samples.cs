namespace PingMeNow.Core.Model;

/// <summary>
/// How one latency sample is encoded in a float: a value &gt;= 0 is a round-trip time in milliseconds,
/// NaN is a lost packet, and two negative sentinels mark "still waiting" and "not probed".
/// </summary>
public static class Sample
{
    public const float Pending = -1f;
    public const float None = -2f;
    public static readonly float Lost = float.NaN;

    public static bool IsReply(float v) => v >= 0f;
    public static bool IsLost(float v) => float.IsNaN(v);
    /// <summary>True for a finished probe (answered or lost).</summary>
    public static bool IsResult(float v) => v >= 0f || float.IsNaN(v);
}

/// <summary>
/// Append-only storage addressed by an absolute index that never shifts, so several series of one
/// target stay aligned sample-for-sample even after old data is trimmed. Not thread-safe; the owning
/// target's lock guards it.
/// </summary>
public sealed class ChunkedBuffer<T> where T : struct
{
    private const int Shift = 10;
    public const int ChunkSize = 1 << Shift;
    private const int Mask = ChunkSize - 1;

    private readonly List<T[]> _chunks = new();
    private readonly T _fill;
    private long _first; // absolute index of _chunks[0][0]
    private long _end;   // absolute index one past the newest element

    public ChunkedBuffer(T fill, long startIndex = 0)
    {
        _fill = fill;
        _first = startIndex & ~(long)Mask;
        _end = startIndex;
    }

    /// <summary>Oldest index that may still hold data.</summary>
    public long First => _first;
    /// <summary>One past the newest index.</summary>
    public long End => _end;

    public void Append(T value)
    {
        long rel = _end - _first;
        int chunk = (int)(rel >> Shift);
        while (chunk >= _chunks.Count)
        {
            var c = new T[ChunkSize];
            Array.Fill(c, _fill);
            _chunks.Add(c);
        }
        _chunks[chunk][rel & Mask] = value;
        _end++;
    }

    public T Get(long index)
    {
        if (index < _first || index >= _end) return _fill;
        long rel = index - _first;
        return _chunks[(int)(rel >> Shift)][rel & Mask];
    }

    public void Set(long index, T value)
    {
        if (index < _first || index >= _end) return;
        long rel = index - _first;
        _chunks[(int)(rel >> Shift)][rel & Mask] = value;
    }

    /// <summary>Drops whole chunks that lie entirely before <paramref name="index"/>.</summary>
    public void TrimBefore(long index)
    {
        while (_chunks.Count > 1 && _first + ChunkSize <= index)
        {
            _chunks.RemoveAt(0);
            _first += ChunkSize;
        }
    }

    public long ApproximateBytes(int elementSize) => (long)_chunks.Count * ChunkSize * elementSize;
}
