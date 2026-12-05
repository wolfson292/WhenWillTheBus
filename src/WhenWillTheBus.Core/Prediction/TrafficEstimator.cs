// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Model;

namespace WhenWillTheBus.Core.Prediction;

/// <summary>
/// Two ways of turning Apple Maps' time for the route ahead into an arrival,
/// learned from runs where both Apple's answer and the real arrival were kept.
/// Neither steers the live estimate: tools/Backtest --traffic scores them, and
/// one is only wired in if it beats the route match at five minutes out.
/// </summary>
/// <remarks>
/// Apple times a car. A school bus drives the same road and also stands at
/// every stop for other children, so Apple is short by about the stops -- 2
/// to 15 minutes from an hour out on 13 Nov, nothing in the last few minutes.
/// <see cref="AppleOverhead"/> learns that shortfall and adds it back.
/// <see cref="Surprise"/> keeps the route match, which already knows the stops
/// and ordinary traffic, and adds only what Apple says is unusual about today.
///
/// Late is the costly direction: the pace ratio was rejected on 10 Nov for
/// turning two late misses into four to six. So the surprise is cautious about
/// pushing an arrival later and freer about bringing it earlier.
/// </remarks>
public static class TrafficEstimator
{
    /// <summary>Below this much empty-road driving, Apple's answer is mostly noise.</summary>
    public const int MinStaticSeconds = 60;

    /// <summary>Nor is a route shorter than this worth asking about.</summary>
    public const double MinMiles = 0.3;

    /// <summary>How far a past sample may sit from the bus's point on that run's track and still describe it.</summary>
    public const int MatchWithinSeconds = 45;

    /// <summary>A later surprise needs at least this many extra seconds...</summary>
    public const int LateRawSeconds = 120;

    /// <summary>...and the roads at least this much slower than usual.</summary>
    public const double LateRatio = 1.25;

    /// <summary>Only half a later surprise is believed, and never more than five minutes.</summary>
    public const double LateShare = 0.5;

    /// <summary>The most a surprise may push an arrival later, in seconds.</summary>
    public const int LateCapSeconds = 300;

    /// <summary>An earlier surprise needs at least this many seconds saved.</summary>
    public const int EarlyRawSeconds = 60;

    /// <summary>The most a surprise may bring an arrival earlier, in seconds.</summary>
    public const int EarlyCapSeconds = 120;

    /// <summary>Whether an answer is worth estimating from at all.</summary>
    public static bool Usable(TrafficReading reading) =>
        reading.Method >= TrafficMethod.Dense
        && reading.NoTrafficSeconds >= MinStaticSeconds
        && reading.Miles >= MinMiles;

    /// <summary>The samples of a past run recorded the way today's are.</summary>
    public static IEnumerable<TrafficSample> Comparable(RunArrival past) =>
        past.Traffic.Where(sample => sample.Method >= TrafficMethod.Dense);

    /// <summary>Whether a past run may teach either estimate.</summary>
    public static bool Trains(RunArrival past) =>
        !past.Substitute && Comparable(past).Count() >= Tuning.TrafficMinSamples;

    /// <summary>
    /// Seconds left to the stop: Apple's time now plus what the bus usually
    /// spends beyond Apple's time over a route this long. Null without
    /// <see cref="Tuning.TrafficMinRuns"/> past runs that had one.
    /// </summary>
    /// <param name="excludeRouteFrom">
    /// In a backtest, the run being replayed: a sample asked along that run's
    /// own track already knows how it went.
    /// </param>
    /// <remarks>
    /// Keyed on Apple's own route miles rather than minutes out, which would be
    /// keying on the answer, or a rate per mile, which multiplies a noisy ratio.
    /// Each past run gives one median, so a long afternoon of sixty samples
    /// does not outvote a short one.
    /// </remarks>
    public static int? AppleOverhead(TrafficReading now, IEnumerable<RunArrival> trainers, long? excludeRouteFrom = null)
    {
        if (!Usable(now))
        {
            return null;
        }

        double band = Math.Max(0.5, 0.15 * now.Miles);
        List<double> perRun = [];
        foreach (RunArrival past in trainers.Where(Trains))
        {
            List<double> overheads = Comparable(past)
                .Where(sample => Math.Abs(sample.Miles - now.Miles) <= band
                    && (excludeRouteFrom is null || sample.RouteFrom != excludeRouteFrom))
                .Select(sample => (double)(sample.SecondsBeforeArrival - sample.TravelSeconds))
                .ToList();
            if (overheads.Count > 0)
            {
                perRun.Add(Median(overheads));
            }
        }

        return perRun.Count < Tuning.TrafficMinRuns
            ? null
            : now.TravelSeconds + (int)Math.Round(Math.Max(0, Median(perRun)));
    }

    /// <summary>
    /// How much more driving than usual Apple sees on the road ahead, in
    /// seconds, and how much slower the roads are than usual as a ratio. Null
    /// without enough matched past runs that had an answer near that point.
    /// </summary>
    /// <param name="matched">
    /// Each past run the route match used, with the seconds it had left from
    /// the point matching the bus.
    /// </param>
    /// <remarks>
    /// Compares travel over empty-road time rather than seconds, because the
    /// seconds depend on which past run's route was asked about and the ratio
    /// does not. Turned back into seconds on today's empty-road time: stops do
    /// not get longer in traffic, so this is added, never multiplied in.
    /// </remarks>
    public static (double Raw, double Ratio)? SurpriseRaw(
        TrafficReading now, IEnumerable<(RunArrival Past, int Left)> matched)
    {
        if (!Usable(now))
        {
            return null;
        }

        List<double> usual = [];
        foreach ((RunArrival past, int left) in matched)
        {
            if (!Trains(past))
            {
                continue;
            }

            TrafficSample? near = Comparable(past)
                .Where(sample => sample.NoTrafficSeconds > 0
                    && Math.Abs(sample.SecondsBeforeArrival - left) <= MatchWithinSeconds)
                .OrderBy(sample => Math.Abs(sample.SecondsBeforeArrival - left))
                .Cast<TrafficSample?>()
                .FirstOrDefault();
            if (near is TrafficSample sample)
            {
                usual.Add((double)sample.TravelSeconds / sample.NoTrafficSeconds);
            }
        }

        if (usual.Count < Tuning.TrafficMinRuns)
        {
            return null;
        }

        double today = (double)now.TravelSeconds / now.NoTrafficSeconds;
        double typical = Median(usual);
        return (now.NoTrafficSeconds * (today - typical), today / typical);
    }

    /// <summary>
    /// Seconds to move the route match's arrival by: later only when today is
    /// clearly and steadily slower, earlier more readily.
    /// </summary>
    /// <param name="now">This answer's surprise.</param>
    /// <param name="previous">The answer before's, so one odd answer cannot push the arrival later.</param>
    public static int Surprise((double Raw, double Ratio)? now, (double Raw, double Ratio)? previous)
    {
        if (now is not (double raw, double ratio))
        {
            return 0;
        }

        if (raw > 0)
        {
            return Late(raw, ratio) && previous is (double before, double beforeRatio) && Late(before, beforeRatio)
                ? (int)Math.Round(Math.Min(LateShare * raw, LateCapSeconds))
                : 0;
        }

        return raw <= -EarlyRawSeconds ? (int)Math.Round(Math.Max(raw, -EarlyCapSeconds)) : 0;
    }

    /// <summary>
    /// Whether Apple + overhead strays too far from the route match to be
    /// believed: five minutes, or three-tenths of what is left.
    /// </summary>
    public static bool Implausible(int appleLeft, int routeLeft) =>
        Math.Abs(appleLeft - routeLeft) > Math.Max(300, 0.3 * routeLeft);

    private static bool Late(double raw, double ratio) => raw >= LateRawSeconds && ratio >= LateRatio;

    private static double Median(List<double> values)
    {
        values.Sort();
        int middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }
}
