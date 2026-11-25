namespace Heimdall.Backend.Api.Services;

/// <summary>
/// The statistics of <c>GET /api/v1/analytics/trends</c>, as pure functions over samples placed in time.
/// <list type="bullet">
///   <item>The regression is fitted against time, not against the sample index, so missing minutes do not
///   bend it; the slope is per hour.</item>
///   <item>Outliers are found with a Hampel filter: each sample is compared with the median of its
///   neighbourhood (±<see cref="HampelHalfWindowPoints"/> points, bounded in time) and flagged when it is
///   further away than <see cref="WarningThreshold"/> robust standard deviations (1.4826 x the median absolute
///   deviation). A level change (new product, new tool) moves the local median with it and is not an outlier;
///   a z-score against the whole-window mean flagged everything on the smaller side of such a step.</item>
/// </list>
/// </summary>
public static class TrendAnalysis
{
    /// <summary>A measurement placed in time. <see cref="Min"/> / <see cref="Max"/> / <see cref="Weight"/> describe the minute it summarises.</summary>
    public readonly record struct Sample(DateTimeOffset At, double Value, double Min, double Max, double Weight = 1);

    public sealed record Fit(double SlopePerHour, double InterceptAtOrigin, double R2, DateTimeOffset Origin, double SpanHours)
    {
        public double ValueAt(DateTimeOffset at) => InterceptAtOrigin + SlopePerHour * (at - Origin).TotalHours;
        /// <summary>Change of the fitted line from the first to the last sample.</summary>
        public double ChangeOverWindow => SlopePerHour * SpanHours;
    }

    public sealed record Outlier(DateTimeOffset At, double Value, double LocalMedian, double RobustSigma, double Score);

    public sealed record Bucket(DateTimeOffset Start, double Mean, double Min, double Max, int Count);

    /// <summary>Neighbours on each side that form a sample's reference (61 samples: one hour of minutes).</summary>
    public const int HampelHalfWindowPoints = 30;
    /// <summary>Fewer neighbours than this (start of a series, isolated samples) give no verdict.</summary>
    public const int HampelMinimumNeighbours = 6;
    /// <summary>Modified z-score above which a sample is an outlier (Iglewicz and Hoaglin's 3.5).</summary>
    public const double WarningThreshold = 3.5;
    public const double CriticalThreshold = 6.0;
    /// <summary>The robust sigma never falls below this fraction of the local median, so a flat signal's last digit is not an outlier.</summary>
    public const double SigmaFloorFraction = 0.005;
    /// <summary>Scale factor that makes the median absolute deviation estimate a normal standard deviation.</summary>
    public const double MadScale = 1.4826;

    /// <summary>Bucket sizes a series can be returned at, seconds.</summary>
    public static readonly int[] BucketSteps = { 60, 300, 900, 3600, 21600, 86400 };

    /// <summary>Least-squares line through the samples against time; null for fewer than two distinct instants.</summary>
    public static Fit? FitAgainstTime(IReadOnlyList<Sample> samples)
    {
        if (samples.Count < 2) return null;
        var origin = samples[0].At;
        var span = (samples[^1].At - origin).TotalHours;
        if (span <= 0) return null;
        double n = samples.Count, sumX = 0, sumY = 0, sumXY = 0, sumXX = 0, sumYY = 0;
        foreach (var s in samples)
        {
            var x = (s.At - origin).TotalHours;
            sumX += x; sumY += s.Value; sumXY += x * s.Value; sumXX += x * x; sumYY += s.Value * s.Value;
        }
        var denominator = n * sumXX - sumX * sumX;
        if (Math.Abs(denominator) < 1e-12) return null;
        var slope = (n * sumXY - sumX * sumY) / denominator;
        var intercept = (sumY - slope * sumX) / n;
        var total = sumYY - sumY * sumY / n;
        var explained = slope * (sumXY - sumX * sumY / n);
        var r2 = total > 1e-9 ? Math.Clamp(explained / total, 0.0, 1.0) : 0.0;
        return new Fit(slope, intercept, r2, origin, span);
    }

    public static double Median(List<double> values)
    {
        if (values.Count == 0) return 0;
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2.0;
    }

    /// <summary>Robust standard deviation of the whole series (1.4826 x MAD around the median).</summary>
    public static double RobustSigma(IReadOnlyList<Sample> samples)
    {
        if (samples.Count == 0) return 0;
        var median = Median(samples.Select(s => s.Value).ToList());
        return MadScale * Median(samples.Select(s => Math.Abs(s.Value - median)).ToList());
    }

    /// <summary>
    /// Hampel filter. <paramref name="maxNeighbourDistance"/> bounds the neighbourhood in time, so samples on the
    /// far side of a long gap (a weekend) do not vouch for each other.
    /// </summary>
    public static List<Outlier> HampelOutliers(IReadOnlyList<Sample> samples, TimeSpan maxNeighbourDistance)
    {
        var outliers = new List<Outlier>();
        var window = new List<double>(2 * HampelHalfWindowPoints + 1);
        var deviations = new List<double>(2 * HampelHalfWindowPoints + 1);
        for (var i = 0; i < samples.Count; i++)
        {
            var at = samples[i].At;
            window.Clear();
            for (var j = Math.Max(0, i - HampelHalfWindowPoints); j <= Math.Min(samples.Count - 1, i + HampelHalfWindowPoints); j++)
            {
                if (j == i) continue;
                if ((samples[j].At - at).Duration() > maxNeighbourDistance) continue;
                window.Add(samples[j].Value);
            }
            if (window.Count < HampelMinimumNeighbours) continue;
            deviations.Clear();
            var median = Median(window);
            foreach (var v in window) deviations.Add(Math.Abs(v - median));
            var sigma = Math.Max(MadScale * Median(deviations), Math.Max(Math.Abs(median) * SigmaFloorFraction, 1e-9));
            var score = (samples[i].Value - median) / sigma;
            if (Math.Abs(score) > WarningThreshold) outliers.Add(new Outlier(at, samples[i].Value, median, sigma, score));
        }
        return outliers;
    }

    /// <summary>The smallest bucket step (not below <paramref name="baseSeconds"/>) that keeps <paramref name="span"/> within <paramref name="maxPoints"/> points.</summary>
    public static int ChooseBucketSeconds(TimeSpan span, int baseSeconds, int maxPoints)
    {
        foreach (var step in BucketSteps)
        {
            if (step < baseSeconds) continue;
            if (span.TotalSeconds / step <= maxPoints) return step;
        }
        return BucketSteps[^1];
    }

    /// <summary>
    /// Groups samples into buckets aligned to the Unix epoch (an hourly bucket starts on the hour, UTC): the mean
    /// weighted by <see cref="Sample.Weight"/>, the lowest minimum and the highest maximum. Buckets without a
    /// sample are not returned.
    /// </summary>
    public static List<Bucket> Bucketize(IReadOnlyList<Sample> samples, int bucketSeconds)
    {
        var buckets = new List<Bucket>();
        long current = long.MinValue;
        double sum = 0, weight = 0, min = 0, max = 0;
        var count = 0;
        void Flush()
        {
            if (count == 0) return;
            buckets.Add(new Bucket(DateTimeOffset.FromUnixTimeSeconds(current * bucketSeconds), weight > 0 ? sum / weight : 0, min, max, count));
        }
        foreach (var s in samples)
        {
            var index = Math.DivRem(s.At.ToUnixTimeSeconds(), bucketSeconds, out var remainder);
            if (remainder < 0) index--;
            if (index != current)
            {
                Flush();
                current = index; sum = 0; weight = 0; count = 0; min = double.MaxValue; max = double.MinValue;
            }
            var w = s.Weight > 0 ? s.Weight : 1;
            sum += s.Value * w; weight += w; count++;
            if (s.Min < min) min = s.Min;
            if (s.Max > max) max = s.Max;
        }
        Flush();
        return buckets;
    }
}
