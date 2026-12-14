namespace Turnike.Edge;

public sealed record LatencySnapshot(long Count, double P50Ms, double P95Ms, double P99Ms, double MaxMs);

/// <summary>
/// Edge yanıt süresi: isteğin gelişi → kalıcı kararın yanıta hazır olması (Master 16.2 "Edge yanıtı").
/// Son 20.000 örnek tutulur; başarısız istekler örneklemden çıkarılmaz.
/// </summary>
public sealed class LatencyRecorder
{
    private const int Capacity = 20_000;
    private readonly double[] _samples = new double[Capacity];
    private readonly Lock _lock = new();
    private long _count;

    public void Record(TimeSpan elapsed)
    {
        lock (_lock)
        {
            _samples[_count % Capacity] = elapsed.TotalMilliseconds;
            _count++;
        }
    }

    public LatencySnapshot Snapshot()
    {
        double[] copy;
        long count;
        lock (_lock)
        {
            count = _count;
            copy = _samples[..(int)Math.Min(count, Capacity)];
        }

        if (copy.Length == 0)
        {
            return new LatencySnapshot(0, 0, 0, 0, 0);
        }

        Array.Sort(copy);
        return new LatencySnapshot(count, Percentile(copy, 0.50), Percentile(copy, 0.95), Percentile(copy, 0.99), copy[^1]);
    }

    /// <summary>En yakın sıra yöntemi.</summary>
    public static double Percentile(double[] sorted, double p)
    {
        var rank = (int)Math.Ceiling(p * sorted.Length);
        return Math.Round(sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)], 3);
    }
}
