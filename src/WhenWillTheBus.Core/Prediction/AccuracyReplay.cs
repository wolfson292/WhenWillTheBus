// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Model;

namespace WhenWillTheBus.Core.Prediction;

/// <summary>
/// Rebuilds the minute-by-minute error of a run from before it was recorded,
/// by replaying the bus's stored track, poll by poll, through the estimate
/// as it works NOW -- with only the runs that came before it. So a fix to the
/// estimate shows on every past day at the next start, and the dots of what
/// the phone actually showed at the time say how far it has come.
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
/// (<see cref="RunArrival.AccuracyRebuilt"/>): the exact set of past runs
/// the worker held that day, and the order its polls fell in, are not repeated.
/// </remarks>
public static class AccuracyReplay
{
    /// <summary>Earlier arrivals needed before the time-of-day median means anything.</summary>
    private const int ClockMinimum = 3;

    /// <summary>One poll's estimate, as error against the real arrival, with its range. Seconds.</summary>
    private readonly record struct Estimate(int Error, int? Low, int? High);

    /// <summary>One replayed poll: which basis answered, what it said, and what was shown.</summary>
    /// <param name="SecondsBefore">When, counted back from the real arrival.</param>
    /// <param name="Basis">parked, route, bridged, rung or clock.</param>
    /// <param name="Said">That basis's error, seconds; positive is late.</param>
    /// <param name="Shown">What was showing after the hold, seconds.</param>
    /// <param name="Miles">Straight-line distance from the stop.</param>
    public readonly record struct Poll(int SecondsBefore, string Basis, int Said, int Shown, double Miles);

    /// <param name="asBefore">
    /// Replay the estimate as it was before 14 Nov, with no bridging of a
    /// route dropout, to measure what that changed.
    /// </param>
    public static IReadOnlyList<AccuracyPoint> Rebuild(
        RunArrival run, IEnumerable<RunArrival> history, LocalClock clock, bool asBefore = false)
    {
        List<Poll> shown = Trace(run, history, clock, asBefore);
        List<AccuracyPoint> points = [];
        for (int minutes = Tuning.AccuracyMinutes; minutes >= 0; minutes--)
        {
            int last = shown.FindLastIndex(poll => poll.SecondsBefore >= minutes * 60);
            if (last >= 0)
            {
                points.Add(new AccuracyPoint(minutes, shown[last].Shown));
            }
        }

        return points;
    }

    /// <summary>Every poll of the replay, oldest first: for finding where and why the estimate went wrong.</summary>
    public static List<Poll> Trace(RunArrival run, IEnumerable<RunArrival> history, LocalClock clock, bool asBefore = false)
    {
        int bridge = asBefore ? 0 : (int)Tuning.RouteDropoutBridge.TotalSeconds;
        if (run.Track.Count < 2)
        {
            return [];
        }

        IReadOnlyList<TrackPoint> track = Polls(run.Track);

        List<RunArrival> earlier = [.. history
            .Where(past => past.Run == run.Run && !past.Substitute && past.Arrival < run.Arrival)
            .OrderByDescending(past => past.Arrival)
            .Take(Tuning.ArrivalHistoryLimit)];
        Estimate? clockEstimate = ClockEstimate(run, earlier, clock);

        // What was showing after each poll, oldest first.
        List<Poll> shown = [];
        int? held = null;
        (int At, Estimate Estimate, double Miles)? lastRoute = null;
        TrackPoint stop = track[^1];
        for (int index = 0; index < track.Count; index++)
        {
            int at = track[index].SecondsBeforeArrival;
            double miles = Geo.DistanceMiles(track[index].Latitude, track[index].Longitude, stop.Latitude, stop.Longitude);

            // 0. Parked short of the stop: the usual time, unless even the route
            //    from here says later -- PredictionEngine's rule 0, which comes
            //    before the route and so before any bridging of it.
            if (Parked(track, index))
            {
                Estimate? fromHere = RouteEstimate(track, index, earlier);
                Estimate? usual = clockEstimate is Estimate clockNow && clockNow.Error < -at
                    ? clockNow with { Error = -at }
                    : clockEstimate;
                Estimate? parked = fromHere is Estimate later && (usual is null || later.Error > usual.Value.Error)
                    ? fromHere
                    : usual;
                if (parked is Estimate stoodStill)
                {
                    held = held is int shownBefore && CloseEnough(stoodStill, shownBefore) ? shownBefore : stoodStill.Error;
                    shown.Add(new Poll(at, "parked", stoodStill.Error, held.Value, miles));
                }

                continue;
            }

            Estimate? route = RouteEstimate(track, index, earlier);
            string basis = "route";
            if (route is Estimate matched)
            {
                lastRoute = (at, matched, miles);
            }
            else if (lastRoute is (int when, Estimate before, double then)
                && when - at <= bridge
                && before.Error > -at
                && miles <= then + Tuning.RouteDropoutDriftMiles)
            {
                route = before;
                basis = "bridged";
            }

            Estimate? anchor = route is null ? AnchorEstimate(run, earlier, at) : null;
            Estimate? estimate = route ?? anchor ?? clockEstimate;
            if (estimate is not Estimate fresh)
            {
                continue;
            }

            basis = route is not null ? basis : anchor is not null ? "rung" : "clock";
            held = held is int standing && CloseEnough(fresh, standing) ? standing : fresh.Error;
            shown.Add(new Poll(at, basis, fresh.Error, held.Value, miles));
        }

        return shown;
    }

    /// <summary>
    /// The track as the worker polled it. A standing bus leaves gaps -- the
    /// track keeps no fix that did not move -- and the live estimate polled
    /// right through them, which is when it saw the bus was parked. So a gap
    /// that ends where it began is filled with a poll every 30 seconds there.
    /// </summary>
    private static List<TrackPoint> Polls(IReadOnlyList<TrackPoint> track)
    {
        int poll = (int)Tuning.BusPollInterval.TotalSeconds;
        List<TrackPoint> polls = [track[0]];
        for (int index = 1; index < track.Count; index++)
        {
            TrackPoint before = track[index - 1];
            TrackPoint next = track[index];
            if (Geo.DistanceMiles(before.Latitude, before.Longitude, next.Latitude, next.Longitude) <= Tuning.ParkedRadiusMiles)
            {
                for (int at = before.SecondsBeforeArrival - poll; at > next.SecondsBeforeArrival + (poll / 2); at -= poll)
                {
                    polls.Add(before with { SecondsBeforeArrival = at });
                }
            }

            polls.Add(next);
        }

        return polls;
    }

    /// <summary>
    /// <c>PredictionEngine.ParkedOn</c>: standing within a few dozen metres
    /// for <see cref="Tuning.ParkedAfter"/>, more than
    /// <see cref="Tuning.ParkedBeyondMiles"/> from the stop (the track's end).
    /// </summary>
    private static bool Parked(IReadOnlyList<TrackPoint> track, int index)
    {
        TrackPoint here = track[index];
        TrackPoint stop = track[^1];
        if (index < 1 || Geo.DistanceMiles(here.Latitude, here.Longitude, stop.Latitude, stop.Longitude) <= Tuning.ParkedBeyondMiles)
        {
            return false;
        }

        int since = here.SecondsBeforeArrival;
        for (int earlier = index - 1; earlier >= 0; earlier--)
        {
            if (Geo.DistanceMiles(track[earlier].Latitude, track[earlier].Longitude, here.Latitude, here.Longitude) > Tuning.ParkedRadiusMiles)
            {
                break;
            }

            since = track[earlier].SecondsBeforeArrival;
        }

        return since - here.SecondsBeforeArrival >= Tuning.ParkedAfter.TotalSeconds;
    }

    /// <summary><c>PredictionEngine.CloseEnough</c>: whether the number showing may stay.</summary>
    private static bool CloseEnough(Estimate fresh, int held) =>
        PredictionEngine.Holds(fresh.Error - held, fresh.Low - held, fresh.High - held);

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
