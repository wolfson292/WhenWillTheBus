// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Model;

namespace WhenWillTheBus.Core.Prediction;

/// <summary>
/// Rebuilds the minute-by-minute error of a run from before it was recorded,
/// by replaying the bus's stored track through the route estimate with only
/// the runs that came before it -- what the estimate could have known then.
/// </summary>
/// <remarks>
/// An approximation, and marked as one (<see cref="RunArrival.AccuracyRebuilt"/>):
/// the live estimate also held its number steady against small changes, and
/// fell back on the anchor rungs, neither of which a replay repeats. Without it
/// the graph would stay empty for weeks while every past run sat in the store
/// with its track.
/// </remarks>
public static class AccuracyReplay
{
    /// <summary>How old the fix behind a minute's estimate may be: four polls.</summary>
    private const int FreshSeconds = 120;

    /// <summary>Earlier arrivals needed before the time-of-day median means anything.</summary>
    private const int ClockMinimum = 3;

    public static IReadOnlyList<AccuracyPoint> Rebuild(RunArrival run, IEnumerable<RunArrival> history, LocalClock clock)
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
        int? clockLeft = ClockError(run, earlier, clock);

        List<AccuracyPoint> points = [];
        for (int minutes = Tuning.AccuracyMinutes; minutes >= 0; minutes--)
        {
            // The newest fix the worker could have had at that minute.
            int index = -1;
            for (int at = 0; at < track.Count; at++)
            {
                if (track[at].SecondsBeforeArrival >= minutes * 60)
                {
                    index = at;
                }
            }

            if (index < 0 || track[index].SecondsBeforeArrival - (minutes * 60) > FreshSeconds)
            {
                continue;
            }

            int? error = RouteError(track, index, earlier) ?? clockLeft;
            if (error is int value)
            {
                points.Add(new AccuracyPoint(minutes, value));
            }
        }

        return points;
    }

    /// <summary>The route estimate from this fix, as an error against the real arrival.</summary>
    private static int? RouteError(IReadOnlyList<TrackPoint> track, int index, List<RunArrival> earlier)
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
        return Statistics.Median(usual) - here.SecondsBeforeArrival;
    }

    /// <summary>The usual time of day, before the bus is on a route the estimate knows.</summary>
    private static int? ClockError(RunArrival run, List<RunArrival> earlier, LocalClock clock)
    {
        if (earlier.Count < ClockMinimum)
        {
            return null;
        }

        List<int> times = [.. earlier.Select(past => (int)clock.ToLocal(past.Arrival).TimeOfDay.TotalSeconds).Order()];
        (IReadOnlyList<int> usual, _) = Statistics.RejectOutliers(times, Statistics.OutlierFloorMinutes * 60);
        return Statistics.Median(usual) - (int)clock.ToLocal(run.Arrival).TimeOfDay.TotalSeconds;
    }
}
