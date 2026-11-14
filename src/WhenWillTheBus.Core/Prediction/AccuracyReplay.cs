// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Model;

namespace WhenWillTheBus.Core.Prediction;

/// <summary>
/// Rebuilds the minute-by-minute error of a run from before it was recorded,
/// by replaying the bus's stored track, poll by poll, the way the live
/// estimate works -- with only the runs that came before it.
/// </summary>
/// <remarks>
/// Each poll takes the first of the three bases that answers, in the live
/// order: the route match, the tightest rung the bus had crossed, the usual
/// time of day. Then, as <c>PredictionEngine.Steady</c> does, the number
/// already showing is kept while the new estimate's own range still covers
/// it. Skipping that hold drew one-minute dips of a quarter of an hour that
/// the phone never showed: on 5 Nov a single fix the route match could not
/// place fell to the usual time, 17 minutes before that day's bus.
///
/// Still an approximation, and marked as one
/// (<see cref="RunArrival.AccuracyRebuilt"/>): parked-bus handling and
/// the exact set of past runs the worker held that day are not repeated.
/// </remarks>
public static class AccuracyReplay
{
    /// <summary>Earlier arrivals needed before the time-of-day median means anything.</summary>
    private const int ClockMinimum = 3;

    /// <summary>One poll's estimate, as error against the real arrival, with its range. Seconds.</summary>
    private readonly record struct Estimate(int Error, int? Low, int? High);

    /// <param name="bridge">
    /// How long a route estimate may stand in for a route match that dropped
    /// out (<see cref="Tuning.RouteDropoutBridge"/> since 14 Nov). Zero, the
    /// default, replays a past run as the estimate then worked, which is what
    /// the phone showed; the rebuilt curves are history, not a forecast.
    /// </param>
    public static IReadOnlyList<AccuracyPoint> Rebuild(
        RunArrival run, IEnumerable<RunArrival> history, LocalClock clock, int bridge = 0)
    {
        IReadOnlyList<TrackPoint> track = run.Track;
        if (track.Count < 2)
        {
            return [];
        }

        List<RunArrival> earlier = [.. history
            .Where(past => past.Run == run.Run && !past.Substitute && past.Arrival < run.Arrival)
            .OrderByDescending(past => past.Arrival)
            .Take(Tuning.ArrivalHistoryLimit)];
        Estimate? clockEstimate = ClockEstimate(run, earlier, clock);

        // What was showing after each poll, oldest first.
        List<(int SecondsBefore, int Error)> shown = [];
        int? held = null;
        (int At, Estimate Estimate)? lastRoute = null;
        for (int index = 0; index < track.Count; index++)
        {
            int at = track[index].SecondsBeforeArrival;
            Estimate? route = RouteEstimate(track, index, earlier);
            if (route is Estimate matched)
            {
                lastRoute = (at, matched);
            }
            else if (lastRoute is (int when, Estimate before) && when - at <= bridge && before.Error > -at)
            {
                route = before;
            }

            Estimate? estimate = route ?? AnchorEstimate(run, earlier, at) ?? clockEstimate;
            if (estimate is not Estimate fresh)
            {
                continue;
            }

            held = held is int standing && CloseEnough(fresh, standing) ? standing : fresh.Error;
            shown.Add((at, held.Value));
        }

        List<AccuracyPoint> points = [];
        for (int minutes = Tuning.AccuracyMinutes; minutes >= 0; minutes--)
        {
            int last = shown.FindLastIndex(poll => poll.SecondsBefore >= minutes * 60);
            if (last >= 0)
            {
                points.Add(new AccuracyPoint(minutes, shown[last].Error));
            }
        }

        return points;
    }

    /// <summary><c>PredictionEngine.CloseEnough</c>: whether the number showing may stay.</summary>
    private static bool CloseEnough(Estimate fresh, int held)
    {
        int drift = Math.Abs(fresh.Error - held);
        if (drift <= Tuning.ArrivalHysteresisFloor.TotalSeconds)
        {
            return true;
        }

        return fresh.Low is int low && fresh.High is int high
            ? low <= held && held <= high
            : drift <= Tuning.ArrivalHysteresis.TotalSeconds;
    }

    /// <summary><c>PredictionEngine.RouteArrival</c> from the fix at <paramref name="index"/>.</summary>
    private static Estimate? RouteEstimate(IReadOnlyList<TrackPoint> track, int index, List<RunArrival> earlier)
    {
        double? heading = Geo.HeadingOf([.. track.Take(index + 1).Select(point => point.Position)]);
        if (heading is null)
        {
            return null;
        }

        TrackPoint here = track[index];
        int elapsed = track[0].SecondsBeforeArrival - here.SecondsBeforeArrival;
        List<int> left = [];
        foreach (RunArrival past in earlier.Where(past => past.Track.Count >= 2))
        {
            if (RouteMatcher.NearestRemaining(
                past.Track, here.Latitude, here.Longitude, elapsed, RouteMatcher.MatchRadiusMiles, heading) is int remaining)
            {
                left.Add(remaining);
            }
        }

        if (left.Count < RouteMatcher.MinimumRouteSamples)
        {
            return null;
        }

        left.Sort();
        (IReadOnlyList<int> usual, _) = Statistics.RejectOutliers(left, Statistics.OutlierFloorMinutes * 60);
        int middle = Statistics.Median(usual);
        if (middle <= 0)
        {
            return null;
        }

        int floor = (int)Tuning.RouteBandFloor.TotalSeconds;
        int at = here.SecondsBeforeArrival;
        return new Estimate(middle - at, Math.Min(usual[0], middle - floor) - at, Math.Max(usual[^1], middle + floor) - at);
    }

    /// <summary>
    /// <c>PredictionEngine.AnchoredArrival</c>: when the bus crossed the
    /// tightest rung it had crossed by then, plus the usual time from there.
    /// </summary>
    private static Estimate? AnchorEstimate(RunArrival run, List<RunArrival> earlier, int secondsBefore)
    {
        foreach ((int rung, int crossedBefore) in run.Legs
            .Where(leg => leg.Value >= secondsBefore)
            .OrderByDescending(leg => leg.Key)
            .Select(leg => (leg.Key, leg.Value)))
        {
            List<int> legs = [.. earlier
                .Where(past => past.Legs.ContainsKey(rung))
                .Select(past => past.Legs[rung])
                .Order()];
            if (legs.Count == 0)
            {
                continue;
            }

            (IReadOnlyList<int> kept, _) = Statistics.RejectOutliers(legs, Statistics.OutlierFloorMinutes * 60);
            int usual = Statistics.Median(kept);

            // Already overdue by this estimate: the live one gives way here too.
            return usual > crossedBefore - secondsBefore
                ? new Estimate(usual - crossedBefore, kept[0] - crossedBefore, kept[^1] - crossedBefore)
                : null;
        }

        return null;
    }

    /// <summary><c>PredictionEngine.LearnedTime</c>: the usual time of day, ranged over the usual days.</summary>
    private static Estimate? ClockEstimate(RunArrival run, List<RunArrival> earlier, LocalClock clock)
    {
        if (earlier.Count < ClockMinimum)
        {
            return null;
        }

        List<int> minutes = [.. earlier.Select(past => (int)clock.ToLocal(past.Arrival).TimeOfDay.TotalMinutes).Order()];
        (IReadOnlyList<int> kept, _) = Statistics.RejectOutliers(minutes);
        int arrived = (int)clock.ToLocal(run.Arrival).TimeOfDay.TotalSeconds;
        return new Estimate(
            (Statistics.Median(kept) * 60) - arrived,
            (kept[0] * 60) - arrived,
            (kept[^1] * 60) - arrived);
    }
}
