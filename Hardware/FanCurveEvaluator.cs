namespace VHelper.Hardware;

public sealed record FanCurvePoint(int TempC, int FanLevel);

/// <summary>
/// Pure linear fan-curve evaluator with 3-sample median temperature smoothing and anti-hunting hysteresis.
/// Strictly enforces [18..54] (1800..5400 RPM) bounds; never returns 0 RPM or Max Fan (100%).
/// </summary>
public sealed class FanCurveEvaluator
{
    public static readonly int[] DefaultTemps = [40, 50, 60, 70, 78, 84];
    public static readonly int[] DefaultLevels = [18, 22, 28, 36, 45, 54];

    private readonly Queue<double> _recentTemps = new(3);

    public void ResetHistory() => _recentTemps.Clear();

    /// <summary>
    /// Adds a raw temperature sample and returns the median of the last 3 samples
    /// to filter single-tick AMD Ryzen die bursts without slowing real thermal response.
    /// </summary>
    public double SmoothTemperature(double rawTempC)
    {
        if (_recentTemps.Count >= 3)
            _recentTemps.Dequeue();
        _recentTemps.Enqueue(rawTempC);

        double[] sorted = _recentTemps.OrderBy(x => x).ToArray();
        return sorted[sorted.Length / 2];
    }

    /// <summary>
    /// Evaluates the clamped fan level (RPM/100 in [18..54]) for a given temperature across 4 sorted points.
    /// </summary>
    public static int EvaluateLevel(double tempC, IReadOnlyList<FanCurvePoint> points)
    {
        if (points == null || points.Count == 0)
            return HpWmiClient.ClampSafeLevel(25);

        // Enforce monotonic non-decreasing RPM with temperature & strict [18..54] safety bounds
        var ordered = points.OrderBy(p => p.TempC).ToArray();
        int[] safeLevels = new int[ordered.Length];
        int runningMin = HpWmiClient.MinSafeManualLevel;
        for (int i = 0; i < ordered.Length; i++)
        {
            int clamped = HpWmiClient.ClampSafeLevel(ordered[i].FanLevel);
            if (clamped < runningMin) clamped = runningMin;
            safeLevels[i] = clamped;
            runningMin = clamped;
        }

        if (tempC <= ordered[0].TempC)
            return safeLevels[0];

        if (tempC >= ordered[^1].TempC)
            return safeLevels[^1];

        for (int i = 0; i < ordered.Length - 1; i++)
        {
            int t0 = ordered[i].TempC;
            int t1 = ordered[i + 1].TempC;
            if (tempC >= t0 && tempC <= t1)
            {
                if (t1 == t0) return safeLevels[i + 1];
                double ratio = (tempC - t0) / (t1 - t0);
                double interp = safeLevels[i] + ratio * (safeLevels[i + 1] - safeLevels[i]);
                return HpWmiClient.ClampSafeLevel((int)Math.Round(interp));
            }
        }

        return safeLevels[^1];
    }

    /// <summary>
    /// Anti-hunting decision: ramps UP promptly (>=1 level diff after 4s), ramps DOWN smoothly (>=2 levels diff after 6s).
    /// </summary>
    public static bool ShouldUpdateFanLevel(
        int currentAppliedLevel,
        int desiredLevel,
        TimeSpan elapsedSinceLastWrite)
    {
        int diff = desiredLevel - currentAppliedLevel;
        if (diff == 0) return false;

        if (diff > 0)
            return elapsedSinceLastWrite >= TimeSpan.FromSeconds(4);

        // Stepping down: require at least 200 RPM drop and 6s cooldown to prevent annoying fan hunting
        return Math.Abs(diff) >= 2 && elapsedSinceLastWrite >= TimeSpan.FromSeconds(6);
    }
}
