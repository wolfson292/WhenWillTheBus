// SPDX-License-Identifier: GPL-3.0-or-later

namespace WhenWillTheBus.Core.Prediction;

/// <summary>
/// How long the bus has left, from where it is on its route and how it has
/// been getting along it: what each past journey had left from this spot,
/// weighted towards the journeys today has kept pace with, and read a little
/// below the middle.
/// </summary>
/// <remarks>
/// It used to be the plain median of what the past journeys had left. Two
/// things were wrong with that on this route, measured by replaying 58 runs
/// (1 Sep to 13 Nov 2026) with only the runs before each.
///
/// THE MEDIAN LEANS LATE. Over the afternoons it said the bus would come a
/// quarter to half a minute later than it did, at every distance, and nine of
/// the ten readings more than two minutes late were route medians. Late is
/// the direction that leaves a child at the kerb, so the figure is read at
/// <see cref="Tuning.RouteQuantile"/> of the past journeys rather than half.
///
/// SOME MORNINGS CRAWL, AND THE CRAWL SHOWS BEFORE IT IS OVER. On about one
/// morning in five through October, and most of November, the bus took nine
/// to sixteen minutes over the last two miles, which otherwise take five or
/// six. The median of mostly quick mornings said five for as long as it
/// lasted. But a past journey that crawled there too has kept saying the same
/// arrival time all the while today's bus crawled, and one that sailed
/// through has had its arrival slip a second later for every second lost --
/// so each past journey is weighted by how still the arrival it implies has
/// stood over the last minute and a half to three minutes. That is not the
/// pace RATIO tried and rejected (see the README): nothing is scaled, a
/// journey that went like today's is simply believed over one that did not.
///
/// Together: readings more than two minutes late from 10 to 4 of 197,
/// more than three minutes off from 21 to 18, typical error 0.73 to 0.70
/// minutes, at 4.1 changes of the shown time in the last 20 minutes against
/// 3.8. The four constants were chosen on the runs before 15 Oct; on the
/// runs after, which they never saw, late readings went from 5 to 2 and the
/// typical error from 0.93 to 0.83 minutes.
///
/// One function for the live estimate and the replay, so they cannot drift
/// apart.
/// </remarks>
public static class RouteEstimator
{
    /// <summary>What the route says: seconds left, the range of the past journeys, and how many spoke.</summary>
    public readonly record struct Reading(int Remaining, int Low, int High, int Seen);

    /// <summary>
    /// Estimate the seconds left at <paramref name="polls"/>[<paramref name="index"/>].
    /// </summary>
    /// <param name="polls">
    /// Today's fixes as polled, oldest first (see <see cref="Polls"/>). Each
    /// carries a count of seconds that falls as time passes -- seconds before
    /// the arrival in a replay, seconds ago live; only differences are used.
    /// </param>
    /// <param name="index">The poll to estimate from; nothing after it is read.</param>
    /// <param name="past">The tracks of the past journeys to judge by.</param>
    /// <param name="memo">
    /// Optional, for a caller walking the same <paramref name="polls"/> and
    /// <paramref name="past"/> poll by poll: what each past journey had left at
    /// each poll already asked about, so looking back costs nothing.
    /// </param>
    public static Reading? Estimate(
        IReadOnlyList<TrackPoint> polls,
        int index,
        IReadOnlyList<IReadOnlyList<TrackPoint>> past,
        Dictionary<int, int?[]?>? memo = null)
    {
        int?[]? now = Remaining(polls, index, past, memo);
        if (now is null)
        {
            return null;
        }

        List<int> left = [.. now.Where(value => value is not null).Select(value => value!.Value).Order()];
        if (left.Count < RouteMatcher.MinimumRouteSamples)
        {
            return null;
        }

        (IReadOnlyList<int> usual, _) = Statistics.RejectOutliers(left, Statistics.OutlierFloorMinutes * 60);
        int low = usual[0];
        int high = usual[^1];

        // How far each past journey's implied arrival has moved while today's
        // bus covered the last few minutes: the sum and count of the moves.
        int here = polls[index].SecondsBeforeArrival;
        double[] moved = new double[past.Count];
        int[] compared = new int[past.Count];
        for (int back = index - 1; back >= 0; back--)
        {
            int ago = polls[back].SecondsBeforeArrival - here;
            if (ago > Tuning.PaceLookbackTo.TotalSeconds)
            {
                break;
            }

            if (ago < Tuning.PaceLookbackFrom.TotalSeconds || Remaining(polls, back, past, memo) is not int?[] then)
            {
                continue;
            }

            for (int journey = 0; journey < past.Count; journey++)
            {
                if (now[journey] is int leftNow && then[journey] is int leftThen)
                {
                    // Had today gone exactly as that journey did, it would have
                    // had `ago` seconds more left back then.
                    moved[journey] += Math.Abs(leftThen - ago - leftNow);
                    compared[journey]++;
                }
            }
        }

        double tolerance = Tuning.PaceTolerance.TotalSeconds;
        List<(int Value, double Weight)> weighted = [];
        for (int journey = 0; journey < past.Count; journey++)
        {
            if (now[journey] is int value && value >= low && value <= high)
            {
                // A journey with nothing to compare is neither believed nor
                // doubted: it weighs what one a tolerance adrift would.
                double adrift = compared[journey] > 0 ? moved[journey] / compared[journey] : tolerance;
                weighted.Add((value, Math.Exp(-adrift / tolerance)));
            }
        }

        int middle = (int)WeightedQuantile(weighted, Tuning.RouteQuantile);
        if (middle <= 0)
        {
            return null;
        }

        // Agreement among a handful of past journeys is not certainty.
        int floor = (int)Tuning.RouteBandFloor.TotalSeconds;
        return new Reading(middle, Math.Min(low, middle - floor), Math.Max(high, middle + floor), left.Count);
    }

    /// <summary>
    /// What each past journey had left where the bus was at one poll, or null
    /// for a journey with nothing to say there. Null altogether when the bus
    /// had not yet been seen to move, so has no heading to match by.
    /// </summary>
    private static int?[]? Remaining(
        IReadOnlyList<TrackPoint> polls,
        int index,
        IReadOnlyList<IReadOnlyList<TrackPoint>> past,
        Dictionary<int, int?[]?>? memo)
    {
        if (memo is not null && memo.TryGetValue(index, out int?[]? known))
        {
            return known;
        }

        GeoPoint[] sofar = new GeoPoint[index + 1];
        for (int poll = 0; poll <= index; poll++)
        {
            sofar[poll] = polls[poll].Position;
        }

        int?[]? left = null;
        if (Geo.HeadingOf(sofar) is double heading)
        {
            TrackPoint here = polls[index];
            int elapsed = polls[0].SecondsBeforeArrival - here.SecondsBeforeArrival;
            left = new int?[past.Count];
            for (int journey = 0; journey < past.Count; journey++)
            {
                left[journey] = RouteMatcher.NearestRemaining(
                    past[journey], here.Latitude, here.Longitude, elapsed, RouteMatcher.MatchRadiusMiles, heading);
            }
        }

        memo?[index] = left;
        return left;
    }

    /// <summary>
    /// The value a share <paramref name="quantile"/> of the weight lies below,
    /// each value standing at the middle of its own weight and the gaps
    /// between them read off in a straight line.
    /// </summary>
    /// <remarks>
    /// With equal weights and a half this is the ordinary median, an even
    /// count averaging its middle pair -- see <see cref="Statistics.Median"/>
    /// for why taking the upper of two is not one.
    /// </remarks>
    public static double WeightedQuantile(IReadOnlyList<(int Value, double Weight)> values, double quantile)
    {
        ArgumentOutOfRangeException.ThrowIfZero(values.Count);

        List<(int Value, double Weight)> sorted = [.. values.OrderBy(item => item.Value).ThenBy(item => item.Weight)];
        double total = sorted.Sum(item => item.Weight);
        if (sorted.Count == 1 || total <= 0)
        {
            return sorted[0].Value;
        }

        double[] stands = new double[sorted.Count];
        double below = 0;
        for (int item = 0; item < sorted.Count; item++)
        {
            stands[item] = (below + (sorted[item].Weight / 2)) / total;
            below += sorted[item].Weight;
        }

        if (quantile <= stands[0])
        {
            return sorted[0].Value;
        }

        for (int item = 1; item < sorted.Count; item++)
        {
            if (quantile <= stands[item])
            {
                double span = stands[item] - stands[item - 1];
                double along = span <= 0 ? 0 : (quantile - stands[item - 1]) / span;
                return sorted[item - 1].Value + ((sorted[item].Value - sorted[item - 1].Value) * along);
            }
        }

        return sorted[^1].Value;
    }

    /// <summary>
    /// The track as the worker polled it. A standing bus leaves gaps -- the
    /// track keeps no fix that did not move -- and the live estimate polled
    /// right through them, which is when it saw the bus was parked. So a gap
    /// that ends where it began is filled with a poll every 30 seconds there.
    /// </summary>
    public static List<TrackPoint> Polls(IReadOnlyList<TrackPoint> track)
    {
        int poll = (int)Tuning.BusPollInterval.TotalSeconds;
        List<TrackPoint> polls = [];
        if (track.Count == 0)
        {
            return polls;
        }

        polls.Add(track[0]);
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
}
