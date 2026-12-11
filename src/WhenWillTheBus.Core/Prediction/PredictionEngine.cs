// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Api;
using WhenWillTheBus.Core.Calendar;
using WhenWillTheBus.Core.Model;

namespace WhenWillTheBus.Core.Prediction;

/// <summary>
/// Predicts when the bus next reaches a rider's stop, learns from every arrival
/// it watches, and keeps the published answer still enough to be worth reading.
/// </summary>
/// <remarks>
/// Three bases, tried strictly in order — route, then the anchor ladder, then
/// the clock. The first that applies wins.
///
/// Before any of them: ASK ONCE whether this run has already happened today,
/// and if so skip it entirely. That was fixed once in the historical branch
/// alone and came straight back through the route branch the moment it was
/// added — on 17 Sep the bus reached the stop at 08:04 and the estimate went on
/// predicting the morning arrival for five more minutes, drifting later each
/// poll. Asked in one place that all three share, it cannot be forgotten by
/// whichever branch is added next.
/// </remarks>
public sealed class PredictionEngine(LocalClock clock, SchoolCalendar? calendar = null)
{
    private readonly record struct RunKey(long ChildId, Run Run, DateOnly Day);

    private readonly Dictionary<long, List<RunArrival>> _arrivals = [];
    private readonly Dictionary<RunKey, ApproachRecorder> _approach = [];
    private readonly Dictionary<RunKey, (double ClosestMiles, DateTimeOffset When)> _pending = [];
    private readonly Dictionary<RunKey, DateTimeOffset> _published = [];
    private readonly Dictionary<(long ChildId, Run Run), (TimeOnly Earliest, TimeOnly Latest)> _bounds = [];
    private readonly Dictionary<long, RiderInfo> _latest = [];

    /// <summary>
    /// What was predicted, and when, for each run being watched.
    /// </summary>
    /// <remarks>
    /// Kept so an arrival can record how wrong the estimate was, which is the
    /// only way to know whether this port behaves like the one it replaces.
    /// Bounded: an approach is watched for about 75 minutes at 30-second polls,
    /// so a couple of hundred entries is the whole of it.
    /// </remarks>
    private readonly Dictionary<RunKey, List<(DateTimeOffset At, DateTimeOffset Predicted)>> _predicted = [];

    private const int PredictionLogLimit = 256;

    /// <summary>Each run's last route estimate and when it was made, to bridge a dropout.</summary>
    private readonly Dictionary<RunKey, (DateTimeOffset At, RouteEstimate Estimate, double? Miles)> _lastRoute = [];

    public LocalClock Clock { get; } = clock;

    /// <summary>
    /// The days the district has no school. Only the CLOCK estimate asks: a
    /// bus that is seen on such a day is still followed by its route.
    /// </summary>
    public SchoolCalendar Calendar { get; } = calendar ?? SchoolCalendar.None;

    /// <summary>Every arrival learned for a rider, oldest first.</summary>
    public IReadOnlyList<RunArrival> ArrivalsFor(long childId) =>
        _arrivals.TryGetValue(childId, out List<RunArrival>? history) ? history : [];

    /// <summary>
    /// Replace one stored arrival with an amended copy of itself. Returns
    /// whether it was found.
    /// </summary>
    /// <remarks>
    /// For what is learned about a run after it is over -- the road it was
    /// matched to, the review -- which belongs on the arrival it describes and
    /// must travel with it wherever history goes.
    /// </remarks>
    public bool Amend(long childId, Run run, DateTimeOffset arrival, Func<RunArrival, RunArrival> change)
    {
        if (!_arrivals.TryGetValue(childId, out List<RunArrival>? history))
        {
            return false;
        }

        int index = history.FindIndex(item => item.Run == run && item.Arrival == arrival);
        if (index < 0)
        {
            return false;
        }

        // A new list, never an edit in place: the status endpoints read these
        // lists from other threads, and setting an element under a running
        // enumerator throws there rather than here.
        List<RunArrival> amended = [.. history];
        amended[index] = change(amended[index]);
        _arrivals[childId] = amended;
        return true;
    }

    /// <summary>Every rider with learned arrivals, whether or not still on the roster.</summary>
    public IReadOnlyList<long> Riders => [.. _arrivals.Keys];

    /// <summary>
    /// Move a rider's history to the id the roster now gives them, merged with
    /// anything already learned under it. Returns whether there was any.
    /// </summary>
    public bool Renumber(long from, long to)
    {
        if (from == to || !_arrivals.TryGetValue(from, out List<RunArrival>? moved))
        {
            return false;
        }

        _arrivals[to] = TrimPerRun(Merge(ArrivalsFor(to), moved));
        _arrivals.Remove(from);
        return true;
    }

    /// <summary>The most recent reading folded in for a rider.</summary>
    public RiderInfo? LatestFor(long childId) => _latest.GetValueOrDefault(childId);

    /// <summary>
    /// Load history, merging with anything already known.
    /// </summary>
    /// <remarks>
    /// Predictions work from TWO route samples and three arrivals for outlier
    /// rejection, so a fortnight of imported history makes the app useful on day
    /// one rather than in October.
    /// </remarks>
    public void LoadHistory(long childId, IEnumerable<RunArrival> arrivals)
    {
        List<RunArrival> merged = Merge(ArrivalsFor(childId), arrivals);
        _arrivals[childId] = TrimPerRun(merged);
    }

    /// <summary>
    /// Give every past run with a track but no minute-by-minute error one
    /// rebuilt from that track. Returns how many were filled in, so the caller
    /// knows whether there is anything to save.
    /// </summary>
    public int RebuildAccuracy()
    {
        int filled = 0;
        foreach ((long childId, List<RunArrival> arrivals) in _arrivals.ToList())
        {
            List<RunArrival> rebuilt = [.. arrivals.Select(arrival =>
            {
                // A rebuilt curve is redone every start, so a better replay reaches
                // the runs already rebuilt by an older one; a recorded one never is.
                if ((arrival.Accuracy.Count > 0 && !arrival.AccuracyRebuilt) || arrival.Track.Count < 2)
                {
                    return arrival;
                }

                IReadOnlyList<AccuracyPoint> points = AccuracyReplay.Rebuild(arrival, arrivals, Clock);
                if (points.Count == 0 || points.SequenceEqual(arrival.Accuracy))
                {
                    return arrival;
                }

                filled++;
                return arrival with { Accuracy = points, AccuracyRebuilt = true };
            })];
            _arrivals[childId] = rebuilt;
        }

        return filled;
    }

    // ---------------------------------------------------------------- reading

    /// <summary>Fold one live reading into whichever run is currently being watched.</summary>
    public void Observe(Student student, RiderInfo info, DateTimeOffset now)
    {
        _latest[student.ChildId] = info;

        if (info.DistanceMiles is null)
        {
            return;
        }

        // Anything but a CURRENT fix means the distance behind it was
        // extrapolated, which is what the stale count records.
        FoldReading(
            student,
            now,
            info.DistanceMiles.Value,
            info.Bus,
            fresh: info.Status == BusStatusKind.Current);
    }

    /// <summary>
    /// Fold one distance reading, live or replayed, into its run.
    /// </summary>
    /// <remarks>
    /// <paramref name="when"/> is a parameter rather than the clock because a
    /// restart has to replay the part of a run it missed, and a replayed reading
    /// has to land exactly where the live one would have.
    /// </remarks>
    public void FoldReading(
        Student student,
        DateTimeOffset when,
        double distanceMiles,
        GeoPoint? position = null,
        bool fresh = true)
    {
        DateOnly day = Clock.DateOf(when);

        foreach (Run run in (ReadOnlySpan<Run>)[Run.Am, Run.Pm])
        {
            if (!IsWatching(student, run, when))
            {
                continue;
            }

            RunKey key = new(student.ChildId, run, day);
            if (!_approach.TryGetValue(key, out ApproachRecorder? recorder))
            {
                recorder = new ApproachRecorder();
                _approach[key] = recorder;
            }

            recorder.Sample(
                Tuning.AnchorLadderMiles,
                when,
                distanceMiles,
                Tuning.ArrivalThresholdMiles,
                position,
                fresh);

            // Only readings inside the TIGHTER arrival window can count as the
            // arrival itself.
            (DateTimeOffset Start, DateTimeOffset End)? arriving = RideHomeRunning(
                student, run, key.Day,
                RunWindows.Arrival(Clock, student.ScheduledFor(run), LearnedTime(student.ChildId, run).Time, when));

            if (!RunWindows.IsOpen(arriving, when))
            {
                continue;
            }

            // FIRST INSIDE, not closest. A bus dwelling at the stop gives two or
            // three readings under the threshold, and "closest" lands on
            // whichever poll had the best fix — so the recorded arrival, and
            // every leg measured back from it, carried a poll of noise for no
            // reason. Until something is inside, the closest so far still
            // stands, so a run where the bus never arrives is still judged on
            // how near it got.
            if (!_pending.TryGetValue(key, out (double ClosestMiles, DateTimeOffset When) best)
                || (best.ClosestMiles > Tuning.ArrivalThresholdMiles && distanceMiles < best.ClosestMiles))
            {
                _pending[key] = (distanceMiles, when);
            }
        }
    }

    /// <summary>
    /// Whether this run's approach to the RIDER'S STOP is worth recording at
    /// this instant: the approach window, reaching back to a boarding scan that
    /// beat it open.
    /// </summary>
    /// <remarks>
    /// The ride home starts twenty to thirty minutes before the approach window
    /// opens, and that stretch is exactly what a route estimate needs: it is
    /// where a skipped stop shows up as being further along than usual. That is
    /// the whole job of the scan branch below — it extends the window BACKWARDS,
    /// never past its end.
    ///
    /// SO THIS IS NOT "IS A JOURNEY HAPPENING". It closes thirty minutes after
    /// the bus reaches the stop, which in the morning is the moment the ride to
    /// school begins. Callers that want to know whether there is something to
    /// show should ask <see cref="Stage"/> and read <see cref="Journey.Active"/>;
    /// asking this instead froze a Lock Screen card 36% of the way to school on
    /// 29 Sep and left it frozen.
    /// </remarks>
    public bool IsWatching(Student student, Run run, DateTimeOffset now)
    {
        (DateTimeOffset Start, DateTimeOffset End)? window = RideHomeRunning(
            student, run, Clock.DateOf(now),
            RunWindows.Approach(Clock, student.ScheduledFor(run), LearnedTime(student.ChildId, run).Time, now));

        if (window is null)
        {
            return false;
        }

        if (RunWindows.IsOpen(window, now))
        {
            return true;
        }

        ScanEvent? pickup = student.LastScanOf(ScanKind.Pickup);
        if (pickup is null)
        {
            return false;
        }

        // Until the scan that ends the ride. On an early dismissal that comes
        // two hours before the usual window opens, and there is nothing to
        // watch in between.
        DateTimeOffset boarded = pickup.Timestamp;
        ScanEvent? dropoff = student.LastScanOf(ScanKind.Dropoff);
        return Clock.DateOf(boarded) == Clock.DateOf(now)
            && Clock.RunOf(boarded) == run
            && boarded <= now
            && now <= window.Value.End
            && (dropoff is null || dropoff.Timestamp < boarded);
    }

    // ------------------------------------------------------------- predicting

    /// <summary>
    /// A run's window, held open while the rider is aboard the bus home and it
    /// has not reached the stop yet.
    /// </summary>
    /// <remarks>
    /// The window is centred on the LEARNED time, which is right on an ordinary
    /// day and wrong on the days that matter. On 28 Oct a substitute bus ran
    /// the afternoon route half an hour late: the window shut at 5:54 PM with
    /// Willow aboard and the bus 2.6 miles out, so the worker stopped watching,
    /// the Lock Screen card froze, and the arrival was never learned. A rider
    /// scanned aboard at school is the one certainty that the bus is still
    /// coming, so the window stays open -- up to <see cref="Tuning.LateRideGrace"/>
    /// -- until it does.
    ///
    /// Afternoons only: a morning pickup scan happens AT the stop, so it is the
    /// arrival itself, not a reason to keep waiting for one.
    /// </remarks>
    private (DateTimeOffset Start, DateTimeOffset End)? RideHomeRunning(
        Student student, Run run, DateOnly day, (DateTimeOffset Start, DateTimeOffset End)? window)
    {
        if (window is null || run != Run.Pm)
        {
            return window;
        }

        ScanEvent? pickup = student.LastScanOf(ScanKind.Pickup);
        ScanEvent? dropoff = student.LastScanOf(ScanKind.Dropoff);
        bool aboard = pickup is not null
            && Clock.DateOf(pickup.Timestamp) == day
            && Clock.RunOf(pickup.Timestamp) == Run.Pm
            && (dropoff is null || dropoff.Timestamp < pickup.Timestamp);

        // RECORDED counts as arrived, not only pending. Asking only about the
        // pending record re-opened the window the moment the arrival was
        // promoted, and the bus sitting at the stop was learned again on every
        // poll -- twenty copies of 28 Oct in ten minutes, each pushing an older
        // afternoon out of the history.
        //
        // BACK TO THE BOARDING as well as on past the end. On an early
        // dismissal the bus is home two hours before the usual window opens,
        // and an arrival outside the window is not an arrival: the ride would
        // never end, and never be learned. School is an hour's drive from the
        // stop, so a boarding there cannot be mistaken for a pass of it.
        if (!aboard || AlreadyArrived(student.ChildId, run, day))
        {
            return window;
        }

        DateTimeOffset from = pickup!.Timestamp < window.Value.Start ? pickup.Timestamp : window.Value.Start;
        return (from, window.Value.End + Tuning.LateRideGrace);
    }

    /// <summary>Predict when the bus next reaches this rider's stop.</summary>
    public ArrivalPrediction? PredictNextArrival(Student student, DateTimeOffset now)
    {
        List<ArrivalPrediction> candidates = [];

        foreach (Run run in (ReadOnlySpan<Run>)[Run.Am, Run.Pm])
        {
            TimeOnly? scheduled = student.ScheduledFor(run);
            if (scheduled is null)
            {
                continue;
            }

            (TimeOnly? learned, int samples, int? spread, int outliers) = LearnedTime(student.ChildId, run);

            // Asked ONCE, here, for all three bases.
            bool arrived = AlreadyArrived(student.ChildId, run, Clock.DateOf(now));

            // 0. A bus PARKED short of the stop is not on its way, wherever it
            //    stands. Both live bases assume it is moving: the route match
            //    reads the spot as "this far along" and the answer slides with
            //    the clock for as long as it stays there. So hold the usual
            //    time, unless even setting off now could not make it -- then
            //    the honest answer is how long the route takes from here.
            if (!arrived
                && IsWatching(student, run, now)
                && ParkedOn(student.ChildId, run, now) is (DateTimeOffset since, double parkedMiles))
            {
                RouteEstimate? fromHere = RouteArrival(student, run, now);
                DateTimeOffset usual = RideHomeFrom(student, run, now)?.Arrival
                    ?? Clock.AtLocal(Clock.DateOf(now), ClockTime(student.ChildId, run, learned, scheduled.Value));
                if (usual < now)
                {
                    usual = now;
                }

                bool routeLater = fromHere is not null && fromHere.Value.Arrival > usual;
                bool haveSpan = _bounds.TryGetValue((student.ChildId, run), out (TimeOnly Earliest, TimeOnly Latest) span);

                candidates.Add(new ArrivalPrediction
                {
                    Run = run,
                    Arrival = routeLater ? fromHere!.Value.Arrival : usual,
                    Source = learned is not null || routeLater ? PredictionSource.Learned : PredictionSource.Scheduled,
                    Basis = routeLater
                        ? PredictionBasis.Route
                        : learned is not null ? PredictionBasis.Historical : PredictionBasis.Scheduled,
                    Samples = samples,
                    SpreadMinutes = spread,
                    Outliers = outliers,
                    Scheduled = scheduled,
                    RouteSamples = routeLater ? fromHere!.Value.Seen : null,
                    Earliest = routeLater ? fromHere!.Value.Earliest
                        : haveSpan ? Clock.AtLocal(Clock.DateOf(now), span.Earliest) : null,
                    Latest = routeLater ? fromHere!.Value.Latest
                        : haveSpan ? Clock.AtLocal(Clock.DateOf(now), span.Latest) : null,
                    Centre = learned ?? scheduled,
                    ParkedSince = since,
                    ParkedMiles = parkedMiles,
                });
                continue;
            }

            // 1. Where the bus has got to along the route beats both the rung
            //    ladder and the clock, because it is the only one of the three
            //    that reconsiders on every position report.
            RouteEstimate? onRoute = RouteBridged(student, run, now);
            if (onRoute is not null && !arrived && IsWatching(student, run, now))
            {
                candidates.Add(new ArrivalPrediction
                {
                    Run = run,
                    Arrival = onRoute.Value.Arrival,
                    Source = PredictionSource.Learned,
                    Basis = PredictionBasis.Route,
                    Closing = ClosingIn(student.ChildId, run, now),
                    Samples = samples,
                    SpreadMinutes = spread,
                    Outliers = outliers,
                    Scheduled = scheduled,
                    RouteSamples = onRoute.Value.Seen,
                    Earliest = onRoute.Value.Earliest,
                    Latest = onRoute.Value.Latest,
                    Centre = learned ?? scheduled,
                });
                continue;
            }

            // 2. Failing that: once inside a rung, when the bus set off no
            //    longer matters. Anchor to the crossing and stop guessing.
            AnchorEstimate? anchored = AnchoredArrival(student.ChildId, run, now);
            if (anchored is not null && !arrived)
            {
                candidates.Add(new ArrivalPrediction
                {
                    Run = run,
                    Arrival = anchored.Value.Arrival,
                    Source = PredictionSource.Learned,
                    Basis = PredictionBasis.Approach,
                    Closing = ClosingIn(student.ChildId, run, now),
                    Samples = samples,
                    SpreadMinutes = spread,
                    Outliers = outliers,
                    Scheduled = scheduled,
                    AnchoredAtMiles = anchored.Value.RungMiles,
                    AnchorSamples = anchored.Value.Samples,
                    Earliest = anchored.Value.Earliest,
                    Latest = anchored.Value.Latest,
                    Centre = learned ?? scheduled,
                });
                continue;
            }

            // 3. The clock. What this run has actually done lately -- the
            //    middle, or in the morning the earliest -- falling back to
            //    the timetable while nothing has been learned.
            TimeOnly predicted = ClockTime(student.ChildId, run, learned, scheduled.Value);
            HashSet<int> service = ServiceDays(student.ChildId);

            for (int offset = 0; offset < Tuning.DaysAhead; offset++)
            {
                DateOnly day = Clock.DateOf(now).AddDays(offset);
                DateTimeOffset moment = Clock.AtLocal(day, predicted);

                // Aboard the bus home, the boarding says more than the time
                // of day does: the usual ride on from when it began.
                (DateTimeOffset Arrival, DateTimeOffset Earliest, DateTimeOffset Latest)? ride =
                    offset == 0 ? RideHomeFrom(student, run, now) : null;
                if (ride is not null)
                {
                    moment = ride.Value.Arrival;
                }

                // A time that has gone by still counts while today's window is
                // open and the bus has not come. Rolling on to tomorrow at that
                // point is what made the afternoon of 15 Sep flap: the estimate
                // kept landing a few minutes ahead, the clock caught up, the
                // prediction jumped to tomorrow morning, the journey collapsed
                // to idle — and the next rung crossing started it all again.
                bool overdue = offset == 0 && StillDue(student, run, now);

                if ((moment > now || overdue)
                    && service.Contains(MondayIsZero(day.DayOfWeek))
                    && !Calendar.IsClosed(day)
                    && !AlreadyArrived(student.ChildId, run, day))
                {
                    _bounds.TryGetValue((student.ChildId, run), out (TimeOnly Earliest, TimeOnly Latest) span);
                    bool haveSpan = _bounds.ContainsKey((student.ChildId, run));

                    candidates.Add(new ArrivalPrediction
                    {
                        Run = run,
                        Arrival = moment,
                        Earliest = ride?.Earliest ?? (haveSpan ? Clock.AtLocal(day, span.Earliest) : null),
                        Latest = ride?.Latest ?? (haveSpan ? Clock.AtLocal(day, span.Latest) : null),
                        Source = learned is not null ? PredictionSource.Learned : PredictionSource.Scheduled,
                        Basis = learned is not null ? PredictionBasis.Historical : PredictionBasis.Scheduled,
                        Samples = samples,
                        SpreadMinutes = spread,
                        Outliers = outliers,
                        Scheduled = scheduled,
                        Centre = learned ?? scheduled,
                    });
                    break;
                }
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        ArrivalPrediction soonest = candidates.MinBy(candidate => candidate.Arrival)!;
        ArrivalPrediction published = Steady(student.ChildId, soonest);

        Remember(student.ChildId, published, now);
        return published;
    }

    /// <summary>Note what was published, so the arrival can be scored against it.</summary>
    private void Remember(long childId, ArrivalPrediction published, DateTimeOffset now)
    {
        // Only while the prediction is about today. Once it rolls on to the next
        // school day it says nothing about the run being watched.
        if (Clock.DateOf(published.Arrival) != Clock.DateOf(now))
        {
            return;
        }

        RunKey key = new(childId, published.Run, Clock.DateOf(now));
        if (!_predicted.TryGetValue(key, out List<(DateTimeOffset At, DateTimeOffset Predicted)>? log))
        {
            log = [];
            _predicted[key] = log;
        }

        log.Add((now, published.Arrival));

        if (log.Count > PredictionLogLimit)
        {
            log.RemoveRange(0, log.Count - PredictionLogLimit);
        }
    }

    /// <summary>
    /// How wrong the estimate was, scored against an arrival that has happened.
    /// </summary>
    /// <remarks>
    /// Scored at the moment a parent would act on it, not at the moment it was
    /// most accurate. Reporting the best number the estimate ever produced would
    /// flatter it; five minutes out is when somebody decides to walk to the kerb.
    /// </remarks>
    private (int? AtFiveMinutes, int? AtArrival) Score(RunKey key, DateTimeOffset arrival)
    {
        if (!_predicted.TryGetValue(key, out List<(DateTimeOffset At, DateTimeOffset Predicted)>? log)
            || log.Count == 0)
        {
            return (null, null);
        }

        List<(DateTimeOffset At, DateTimeOffset Predicted)> before =
            log.Where(entry => entry.At <= arrival).ToList();

        if (before.Count == 0)
        {
            return (null, null);
        }

        int? final = (int)(before[^1].Predicted - arrival).TotalSeconds;

        // The last estimate standing at least five minutes out. Not the nearest
        // to that instant in either direction: one published four minutes before
        // arrival knows things a parent leaving at five minutes did not.
        DateTimeOffset horizon = arrival.AddMinutes(-5);
        (DateTimeOffset At, DateTimeOffset Predicted)? atFive = before
            .Where(entry => entry.At <= horizon)
            .Cast<(DateTimeOffset At, DateTimeOffset Predicted)?>()
            .LastOrDefault();

        int? five = atFive is null ? null : (int)(atFive.Value.Predicted - arrival).TotalSeconds;
        return (five, final);
    }

    /// <summary>
    /// How wrong the estimate standing each whole minute before the arrival
    /// was: the last one published at or before that minute, as a parent
    /// glancing at the phone then would have seen it.
    /// </summary>
    /// <remarks>
    /// Only minutes the log reaches back to: an estimate published at 17:05
    /// says nothing about what the phone showed at 17:00. Minute 0 is the last
    /// estimate before the bus came, so the curve always ends at the arrival.
    /// </remarks>
    public static IReadOnlyList<AccuracyPoint> Accuracy(
        IReadOnlyList<(DateTimeOffset At, DateTimeOffset Predicted)> log, DateTimeOffset arrival)
    {
        List<(DateTimeOffset At, DateTimeOffset Predicted)> before =
            [.. log.Where(entry => entry.At <= arrival).OrderBy(entry => entry.At)];
        List<AccuracyPoint> points = [];
        for (int minutes = Tuning.AccuracyMinutes; minutes >= 0; minutes--)
        {
            DateTimeOffset at = arrival.AddMinutes(-minutes);
            int standing = before.FindLastIndex(entry => entry.At <= at);
            if (standing >= 0)
            {
                points.Add(new AccuracyPoint(minutes, (int)(before[standing].Predicted - arrival).TotalSeconds));
            }
        }

        // Minute 0 is the LAST estimate, even one published seconds before the bus came.
        if (before.Count > 0 && (points.Count == 0 || points[^1].MinutesOut != 0))
        {
            points.Add(new AccuracyPoint(0, (int)(before[^1].Predicted - arrival).TotalSeconds));
        }

        return points;
    }

    /// <summary>A run's accuracy if it was recorded live; a rebuilt one always gives way.</summary>
    private static IReadOnlyList<AccuracyPoint>? Recorded(RunArrival arrival) =>
        arrival.Accuracy.Count > 0 && !arrival.AccuracyRebuilt ? arrival.Accuracy : null;

    private readonly record struct RouteEstimate(
        DateTimeOffset Arrival, int Seen, DateTimeOffset Earliest, DateTimeOffset Latest);

    /// <summary>Estimate arrival from where the bus is on its route.</summary>
    private RouteEstimate? RouteArrival(Student student, Run run, DateTimeOffset now)
    {
        RiderInfo? info = _latest.GetValueOrDefault(student.ChildId);
        if (info?.Bus is not GeoPoint bus)
        {
            return null;
        }

        // Nothing is reporting, so the last position is not a claim about where
        // the bus is, at any age.
        if (info.Status == BusStatusKind.Inactive)
        {
            return null;
        }

        // WHEN this position was true, which is not necessarily now.
        //
        // A stale reading is the last known fix repeated, so measuring the
        // remaining time forward from the CLOCK adds a second of predicted
        // lateness for every second the feed stays frozen — the estimate sliding
        // with the clock, which is the exact failure this whole approach exists
        // to avoid, arriving through a door nobody was watching. A six-minute
        // freeze walked the arrival six minutes later, then snapped back on thaw.
        //
        // Anchoring to the fix instead assumes the bus carried on at the pace
        // past journeys kept from there. That is the honest guess about a stretch
        // nobody watched, and it is also the SAFER one: pushing the arrival later
        // is what puts a child on the kerb after the bus has gone.
        DateTimeOffset observed = info.GpsAgeMinutes is > 0
            ? now - TimeSpan.FromMinutes(info.GpsAgeMinutes.Value)
            : now;

        // Today's journey as it was polled, counted in seconds before the
        // fix: where the bus has been, which gives the way it is going now --
        // so a past sample taken on the other side of a U-turn cannot claim
        // to be where it is -- and how it has been getting along.
        List<TrackPoint> sofar = [];
        if (_approach.TryGetValue(new RunKey(student.ChildId, run, Clock.DateOf(now)), out ApproachRecorder? journey))
        {
            foreach ((DateTimeOffset when, double latitude, double longitude) in journey.Track)
            {
                if (when < observed)
                {
                    sofar.Add(new TrackPoint((int)(observed - when).TotalSeconds, latitude, longitude));
                }
            }
        }

        // NOT FROM A BUS THAT HAS NOT YET BEEN SEEN TO MOVE. A route passes the
        // same roads both ways, and without a heading a fix on the final
        // approach road matches the final approach whichever way the bus is
        // going. On 3 Nov the first fix of the morning came at 07:19, 0.6 miles
        // out and heading AWAY to a layover; matched with no heading it read as
        // three minutes from the stop, and the five-minute alert went out for a
        // bus that arrived at 07:54. The next fix, thirty seconds on, has one.
        // RouteEstimator answers nothing without a heading, and a bus with no
        // journey behind it has none.
        if (sofar.Count == 0)
        {
            return null;
        }

        sofar.Add(new TrackPoint(0, bus.Latitude, bus.Longitude));
        List<TrackPoint> polls = RouteEstimator.Polls(sofar);

        List<IReadOnlyList<TrackPoint>> routes = [.. ArrivalsFor(student.ChildId)
            .Where(past => past.Run == run && !past.Substitute && past.Track.Count > 0)
            .Select(past => past.Track)];

        // What the past journeys had left from here, weighted towards the
        // ones today has kept pace with and read a little below the middle.
        if (RouteEstimator.Estimate(polls, polls.Count - 1, routes) is not RouteEstimator.Reading route)
        {
            return null;
        }

        DateTimeOffset estimate = observed.AddSeconds(route.Remaining);
        if (estimate <= now)
        {
            // By this reckoning the bus is already due, which after a long freeze
            // it may well be. Saying nothing lets a basis anchored to a known
            // instant answer instead.
            return null;
        }

        return new RouteEstimate(
            estimate,
            route.Seen,
            observed.AddSeconds(route.Low),
            observed.AddSeconds(route.High));
    }

    /// <summary>
    /// The route estimate, or for up to <see cref="Tuning.RouteDropoutBridge"/>
    /// after the match drops out, the last one it made -- which still says
    /// when the bus is due, where the usual time of day may be a quarter of an
    /// hour away from it on a late day.
    /// </summary>
    private RouteEstimate? RouteBridged(Student student, Run run, DateTimeOffset now)
    {
        RunKey key = new(student.ChildId, run, Clock.DateOf(now));
        double? miles = _latest.GetValueOrDefault(student.ChildId)?.DistanceMiles;
        if (RouteArrival(student, run, now) is RouteEstimate matched)
        {
            _lastRoute[key] = (now, matched, miles);
            foreach (RunKey stale in _lastRoute.Keys.Where(other => other.Day != key.Day).ToList())
            {
                _lastRoute.Remove(stale);
            }

            return matched;
        }

        // Only a CURRENT fix the match could not place. A stale or inactive
        // feed is not a bus off the usual road, and has its own handling.
        return _latest.GetValueOrDefault(student.ChildId) is { Status: BusStatusKind.Current, Bus: not null }
            && _lastRoute.TryGetValue(key, out (DateTimeOffset At, RouteEstimate Estimate, double? Miles) last)
            && now - last.At <= Tuning.RouteDropoutBridge
            && !(miles > last.Miles + Tuning.RouteDropoutDriftMiles)
            && last.Estimate.Arrival > now
                ? last.Estimate
                : null;
    }

    private readonly record struct AnchorEstimate(
        DateTimeOffset Arrival, double RungMiles, int Samples, DateTimeOffset Earliest, DateTimeOffset Latest);

    /// <summary>
    /// Estimate arrival from the live approach: the tightest rung the bus has
    /// actually been WATCHED crossing, plus the typical leg from it.
    /// </summary>
    private AnchorEstimate? AnchoredArrival(long childId, Run run, DateTimeOffset now)
    {
        if (!_approach.TryGetValue(new RunKey(childId, run, Clock.DateOf(now)), out ApproachRecorder? approach)
            || approach.Crossings.Count == 0)
        {
            return null;
        }

        // Tightest rung first: the closer the bus was when it crossed, the less
        // of the journey is left to vary. Higher index means a smaller distance.
        List<int> legs = [];
        int chosen = -1;

        foreach (int rung in approach.Crossings.Keys.OrderDescending())
        {
            legs = ArrivalsFor(childId)
                .Where(past => past.Run == run && !past.Substitute && past.Legs.ContainsKey(rung))
                .Select(past => past.Legs[rung])
                .Order()
                .ToList();

            if (legs.Count > 0)
            {
                chosen = rung;
                break;
            }
        }

        if (chosen < 0)
        {
            return null;
        }

        DateTimeOffset crossed = approach.Crossings[chosen];
        (IReadOnlyList<int> kept, _) = Statistics.RejectOutliers(legs, Statistics.OutlierFloorMinutes * 60);
        DateTimeOffset estimate = crossed.AddSeconds(Statistics.Median(kept));

        // A bus already overdue against this estimate has arrived, or is about
        // to; leave it be rather than reporting a time in the past.
        if (estimate <= now)
        {
            return null;
        }

        return new AnchorEstimate(
            estimate,
            Tuning.AnchorLadderMiles[chosen],
            kept.Count,
            crossed.AddSeconds(kept[0]),
            crossed.AddSeconds(kept[^1]));
    }

    /// <summary>
    /// The way the bus will most likely drive from here to the rider's stop:
    /// the rest of the most recent past journey that passed this spot going
    /// this way, starting from the bus and ending at the stop. Null when there
    /// is no run being watched, no current fix, no heading yet, or no past
    /// journey that came this way.
    /// </summary>
    /// <remarks>
    /// For asking a traffic service about the bus's OWN route. Left to itself
    /// a router sends a car the fastest way, and a school bus goes round the
    /// estate collecting children; the traffic on a road it never takes says
    /// nothing about it. Matched exactly as the route estimate matches, with a
    /// heading, so a bus heading away to its layover is not handed the final
    /// approach.
    ///
    /// Also says which past run the route came from and what that run had
    /// left from here, so its answer can be set against the same road driven.
    /// </remarks>
    public (Run Run, IReadOnlyList<GeoPoint> Points, DateTimeOffset RouteFrom, int RouteLeft)? RouteAhead(Student student, DateTimeOffset now)
    {
        RiderInfo? info = _latest.GetValueOrDefault(student.ChildId);
        if (info?.Bus is not GeoPoint bus || info.Status != BusStatusKind.Current || student.Stop is not GeoPoint stop)
        {
            return null;
        }

        foreach (Run run in (ReadOnlySpan<Run>)[Run.Am, Run.Pm])
        {
            if (!IsWatching(student, run, now)
                || !_approach.TryGetValue(new RunKey(student.ChildId, run, Clock.DateOf(now)), out ApproachRecorder? journey)
                || journey.Arrived
                || journey.Track.Count == 0)
            {
                continue;
            }

            List<GeoPoint> sofar = journey.Track.Select(point => new GeoPoint(point.Latitude, point.Longitude)).ToList();
            sofar.Add(bus);
            if (Geo.HeadingOf(sofar) is not double heading)
            {
                return null;
            }

            int elapsed = (int)(now - journey.Track[0].When).TotalSeconds;
            foreach (RunArrival past in ArrivalsFor(student.ChildId)
                .Where(past => past.Run == run && !past.Substitute && past.Track.Count >= 2)
                .OrderByDescending(past => past.Arrival))
            {
                int? left = RouteMatcher.NearestRemaining(
                    past.Track, bus.Latitude, bus.Longitude, elapsed, RouteMatcher.MatchRadiusMiles, heading);
                if (left is null)
                {
                    continue;
                }

                IEnumerable<GeoPoint> rest = past.Track
                    .Where(point => point.SecondsBeforeArrival < left.Value)
                    .Select(point => point.Position);
                List<GeoPoint> route = Thin([bus, .. rest, stop], Tuning.TrafficPointSpacingMiles, Tuning.TrafficPointLimit);
                return route.Count >= 2 ? (run, route, past.Arrival, left.Value) : null;
            }

            return null;
        }

        return null;
    }

    /// <summary>Keep one traffic answer against today's run of this rider, if one is being watched.</summary>
    public bool RecordTraffic(long childId, Run run, DateTimeOffset when, TrafficReading reading)
    {
        if (!_approach.TryGetValue(new RunKey(childId, run, Clock.DateOf(when)), out ApproachRecorder? journey)
            || journey.Arrived)
        {
            return false;
        }

        journey.AddTraffic(when, reading);
        return true;
    }

    /// <summary>The newest traffic answer for today's run, if any.</summary>
    public (DateTimeOffset When, TrafficReading Reading)? LatestTraffic(long childId, Run run, DateTimeOffset now) =>
        _approach.TryGetValue(new RunKey(childId, run, Clock.DateOf(now)), out ApproachRecorder? journey)
            ? journey.LatestTraffic
            : null;

    /// <summary>When traffic was last asked about for today's run, if ever.</summary>
    public DateTimeOffset? TrafficAskedAt(long childId, Run run, DateTimeOffset now) =>
        _approach.TryGetValue(new RunKey(childId, run, Clock.DateOf(now)), out ApproachRecorder? journey)
            ? journey.TrafficAskedAt
            : null;

    /// <summary>
    /// Drop points closer than <paramref name="spacing"/> to the last one kept
    /// -- a bus waiting at a stop leaves a pile of them -- then every other
    /// point until there are no more than <paramref name="limit"/>. The first
    /// and last always stay: they are the bus and the stop.
    /// </summary>
    public static List<GeoPoint> Thin(IReadOnlyList<GeoPoint> points, double spacing, int limit)
    {
        if (points.Count <= 2)
        {
            return [.. points];
        }

        List<GeoPoint> kept = [points[0]];
        for (int index = 1; index < points.Count - 1; index++)
        {
            if (Geo.DistanceMiles(kept[^1].Latitude, kept[^1].Longitude, points[index].Latitude, points[index].Longitude) >= spacing)
            {
                kept.Add(points[index]);
            }
        }

        GeoPoint last = points[^1];
        if (kept.Count > 1
            && Geo.DistanceMiles(kept[^1].Latitude, kept[^1].Longitude, last.Latitude, last.Longitude) < spacing)
        {
            kept.RemoveAt(kept.Count - 1);
        }

        kept.Add(last);

        while (kept.Count > limit)
        {
            kept = kept.Where((_, index) => index == 0 || index == kept.Count - 1 || index % 2 == 0).ToList();
        }

        return kept;
    }

    /// <summary>Whether today's approach was last seen getting nearer the stop.</summary>
    private bool ClosingIn(long childId, Run run, DateTimeOffset now) =>
        _approach.TryGetValue(new RunKey(childId, run, Clock.DateOf(now)), out ApproachRecorder? journey)
        && journey.Closing;

    /// <summary>
    /// Whether the bus has stood still, well short of the stop, for long enough
    /// to be parked: since when, and how far out.
    /// </summary>
    /// <remarks>
    /// Judged on the fixes the bus was actually SEEN at, never the stale ones
    /// repeated: a frozen feed is not a bus standing still. Walks back from
    /// the latest fix for as long as each earlier one lies within
    /// <see cref="Tuning.ParkedRadiusMiles"/> of it, so the moment the bus
    /// pulls away the latest fix leaves the cluster and it is moving again.
    /// </remarks>
    private (DateTimeOffset Since, double Miles)? ParkedOn(long childId, Run run, DateTimeOffset now)
    {
        RiderInfo? info = _latest.GetValueOrDefault(childId);
        if (info is null
            || info.Status == BusStatusKind.Inactive
            || info.DistanceMiles is not double miles
            || miles <= Tuning.ParkedBeyondMiles)
        {
            return null;
        }

        if (!_approach.TryGetValue(new RunKey(childId, run, Clock.DateOf(now)), out ApproachRecorder? journey)
            || journey.Arrived
            || journey.Track.Count < 2)
        {
            return null;
        }

        IReadOnlyList<(DateTimeOffset When, double Latitude, double Longitude)> track = journey.Track;
        (DateTimeOffset When, double Latitude, double Longitude) last = track[^1];
        DateTimeOffset since = last.When;

        for (int index = track.Count - 2; index >= 0; index--)
        {
            (DateTimeOffset When, double Latitude, double Longitude) earlier = track[index];
            if (Geo.DistanceMiles(earlier.Latitude, earlier.Longitude, last.Latitude, last.Longitude) > Tuning.ParkedRadiusMiles)
            {
                break;
            }

            since = earlier.When;
        }

        return last.When - since >= Tuning.ParkedAfter ? (since, miles) : null;
    }

    /// <summary>
    /// Hold the published arrival still unless the estimate really moved.
    /// </summary>
    /// <remarks>
    /// Held only while the new estimate is within <see cref="Tuning.ArrivalHoldEarlier"/>
    /// earlier or <see cref="Tuning.ArrivalHoldLater"/> later, AND the held
    /// figure is still inside the band: near the stop the band is narrower
    /// than any flat tolerance, and the figure shown must not sit outside the
    /// range shown beside it. The band alone held far too long on a route
    /// whose band is wide; see <see cref="Tuning.ArrivalHoldLater"/>.
    ///
    /// The band is NOT shifted to match the held arrival. Dragging it to agree
    /// with a held number makes it say something that has not been measured —
    /// the band is your statement of what you know, and it should say it.
    ///
    /// Keyed per rider, run and date. A shared key lets one rider's wobble pin
    /// another's.
    /// </remarks>
    private ArrivalPrediction Steady(long childId, ArrivalPrediction prediction)
    {
        RunKey key = new(childId, prediction.Run, Clock.DateOf(prediction.Arrival));

        if (_published.TryGetValue(key, out DateTimeOffset held) && CloseEnough(prediction, held))
        {
            return prediction with { Arrival = held };
        }

        // Keep only this date's, so this cannot grow without bound.
        foreach (RunKey stale in _published.Keys.Where(candidate => candidate.Day != key.Day).ToList())
        {
            _published.Remove(stale);
        }

        _published[key] = prediction.Arrival;
        return prediction;
    }

    /// <summary>Whether a held arrival is still close to the estimate and inside what is being claimed.</summary>
    private static bool CloseEnough(ArrivalPrediction prediction, DateTimeOffset held) =>
        Holds(
            (int)(prediction.Arrival - held).TotalSeconds,
            prediction.Earliest is DateTimeOffset earliest ? (int)(earliest - held).TotalSeconds : null,
            prediction.Latest is DateTimeOffset latest ? (int)(latest - held).TotalSeconds : null);

    /// <summary>
    /// The hold, in seconds relative to the held figure: <paramref name="moved"/>
    /// is the new estimate minus it, and the band's ends likewise. Shared with
    /// <see cref="AccuracyReplay"/>, so the replay holds exactly as this does.
    /// </summary>
    public static bool Holds(int moved, int? earliest, int? latest)
    {
        if (Math.Abs(moved) <= Tuning.ArrivalHysteresisFloor.TotalSeconds)
        {
            return true;
        }

        bool near = moved < 0
            ? -moved <= Tuning.ArrivalHoldEarlier.TotalSeconds
            : moved <= Tuning.ArrivalHoldLater.TotalSeconds;
        return near && (earliest is not int low || latest is not int high || (low <= 0 && 0 <= high));
    }

    // ------------------------------------------------------------- what we know

    /// <summary>
    /// The typical arrival for a run, its spread, and how many days were cut.
    /// </summary>
    /// <remarks>
    /// Read from the most recent <see cref="Tuning.UsualTimeRuns"/> runs only,
    /// so a change of timetable is followed within days and not weeks.
    ///
    /// Badly late days are discarded before the median is taken. The median
    /// already resists them, but they would still widen the reported spread and,
    /// if several accumulated, drag the prediction — so they are excluded from
    /// the calculation while REMAINING IN HISTORY.
    /// </remarks>
    /// <summary>
    /// The time of day the clock estimate goes by: the usual time, except
    /// that the morning reads the earliest of the same recent runs
    /// (<see cref="Tuning.MorningClockReadsEarliest"/>). Call after
    /// <see cref="LearnedTime"/>, which sets the span this reads.
    /// </summary>
    private TimeOnly ClockTime(long childId, Run run, TimeOnly? learned, TimeOnly scheduled) =>
        learned is null ? scheduled
        : run == Run.Am && Tuning.MorningClockReadsEarliest && _bounds.TryGetValue((childId, run), out (TimeOnly Earliest, TimeOnly Latest) span)
            ? span.Earliest
            : learned.Value;

    public (TimeOnly? Time, int Samples, int? SpreadMinutes, int Outliers) LearnedTime(long childId, Run run)
    {
        List<int> times = ArrivalsFor(childId)
            .Where(past => past.Run == run && !past.Substitute)
            .TakeLast(Tuning.UsualTimeRuns)
            .Select(past =>
            {
                DateTime local = Clock.ToLocal(past.Arrival);
                return (local.Hour * 60) + local.Minute;
            })
            .Order()
            .ToList();

        if (times.Count == 0)
        {
            return (null, 0, null, 0);
        }

        (IReadOnlyList<int> kept, int excluded) = Statistics.RejectOutliers(times);
        int middle = Statistics.Median(kept);
        int spread = kept[^1] - kept[0];

        _bounds[(childId, run)] = (
            new TimeOnly(kept[0] / 60, kept[0] % 60),
            new TimeOnly(kept[^1] / 60, kept[^1] % 60));

        return (new TimeOnly(middle / 60, middle % 60), kept.Count, spread, excluded);
    }

    /// <summary>
    /// When the bus home is due going by WHEN THE RIDER BOARDED: the boarding
    /// scan plus the usual length of the ride. Null unless the rider is aboard
    /// the bus home now and enough rides have been timed.
    /// </summary>
    /// <remarks>
    /// The usual time of day is right while school lets out when it usually
    /// does. On an early dismissal -- 18 Dec 2026 is the first on the calendar
    /// -- the rider boards about two hours early and the usual time would say
    /// "home at 5:20" to a child who is home by half past three. How early is
    /// not something the calendar says, and a storm closes school early with
    /// no calendar at all, so nothing here asks what kind of day it is: the
    /// scan is the fact.
    ///
    /// Replayed over the nineteen afternoons to 3 Dec with a boarding scan and
    /// three earlier rides to go by, the boarding plus the usual ride was
    /// typically 4.5 minutes out against 5.5 for the usual time of day, and
    /// 5.8 against 8.8 on average, so it is used on every afternoon and not
    /// only the early ones.
    /// </remarks>
    public (DateTimeOffset Arrival, DateTimeOffset Earliest, DateTimeOffset Latest)? RideHomeFrom(
        Student student, Run run, DateTimeOffset now)
    {
        if (run != Run.Pm)
        {
            return null;
        }

        ScanEvent? pickup = student.LastScanOf(ScanKind.Pickup);
        ScanEvent? dropoff = student.LastScanOf(ScanKind.Dropoff);
        if (pickup is null
            || pickup.Timestamp > now
            || Clock.DateOf(pickup.Timestamp) != Clock.DateOf(now)
            || Clock.RunOf(pickup.Timestamp) != Run.Pm
            || (dropoff is not null && dropoff.Timestamp >= pickup.Timestamp))
        {
            return null;
        }

        List<int> rides = ArrivalsFor(student.ChildId)
            .Where(past => past.Run == Run.Pm && !past.Substitute && past.Boarded is not null && past.Boarded < past.Arrival)
            .TakeLast(Tuning.UsualTimeRuns)
            .Select(past => (int)(past.Arrival - past.Boarded!.Value).TotalSeconds)
            .Order()
            .ToList();

        if (rides.Count < Tuning.RideHomeMinRuns)
        {
            return null;
        }

        (IReadOnlyList<int> kept, _) = Statistics.RejectOutliers(rides, Statistics.OutlierFloorMinutes * 60);
        return (
            pickup.Timestamp.AddSeconds(Statistics.Median(kept)),
            pickup.Timestamp.AddSeconds(kept[0]),
            pickup.Timestamp.AddSeconds(kept[^1]));
    }

    /// <summary>
    /// Whether the bus has already reached this stop for that run that day.
    /// </summary>
    /// <remarks>
    /// An arrival is not written to history the moment it happens: it is
    /// promoted when its window closes, half an hour or so after the bus has
    /// been and gone. So the PENDING record has to be read too, or every
    /// prediction between the bus arriving and the window shutting still counts
    /// today's run as yet to come — which is what left the morning estimate
    /// re-widening from one minute to fourteen at 07:58 on 15 Sep, a minute
    /// after the bus pulled up.
    /// </remarks>
    public bool AlreadyArrived(long childId, Run run, DateOnly day)
    {
        RunKey key = new(childId, run, day);
        if (_pending.TryGetValue(key, out (double ClosestMiles, DateTimeOffset When) pending)
            && pending.ClosestMiles <= Tuning.ArrivalThresholdMiles)
        {
            return true;
        }

        return ArrivalsFor(childId).Any(past => past.Run == run && Clock.DateOf(past.Arrival) == day);
    }

    /// <summary>
    /// When this afternoon's bus reached the stop, if it has.
    /// </summary>
    /// <remarks>
    /// Read from the pending arrival as well as the promoted ones, because an
    /// arrival is not written to history until its window shuts — half an hour
    /// after the rider is already indoors, which is far too late to be the thing
    /// that ends the journey.
    /// </remarks>
    public DateTimeOffset? RideHomeEnded(long childId, DateTimeOffset now)
    {
        DateOnly day = Clock.DateOf(now);

        if (_pending.TryGetValue(new RunKey(childId, Run.Pm, day), out (double ClosestMiles, DateTimeOffset When) pending)
            && pending.ClosestMiles <= Tuning.ArrivalThresholdMiles)
        {
            return pending.When;
        }

        return ArrivalsFor(childId)
            .Where(past => past.Run == Run.Pm && Clock.DateOf(past.Arrival) == day)
            .Select(past => (DateTimeOffset?)past.Arrival)
            .FirstOrDefault();
    }

    /// <summary>
    /// Whether today's run is past its expected time but has not been yet. The
    /// bus is late, not cancelled, and until its window shuts it is still the
    /// next time the bus comes.
    /// </summary>
    public bool StillDue(Student student, Run run, DateTimeOffset now)
    {
        (DateTimeOffset Start, DateTimeOffset End)? window = RideHomeRunning(
            student, run, Clock.DateOf(now),
            RunWindows.Arrival(Clock, student.ScheduledFor(run), LearnedTime(student.ChildId, run).Time, now));

        return window is not null && now <= window.Value.End;
    }

    /// <summary>
    /// The weekdays this rider's bus is believed to run: weekdays by default,
    /// plus any day an arrival has actually been seen on.
    /// </summary>
    /// <remarks>
    /// Learned rather than hard-coded, so a route that genuinely runs at the
    /// weekend keeps working once it has been observed doing so. The default
    /// cannot be inferred the other way round: a rider who happens not to have
    /// ridden on a Wednesday yet must not lose Wednesdays.
    /// </remarks>
    public HashSet<int> ServiceDays(long childId)
    {
        HashSet<int> days = [.. Enumerable.Range(0, Tuning.SchoolWeek)];
        foreach (RunArrival past in ArrivalsFor(childId))
        {
            days.Add(MondayIsZero(Clock.ToLocal(past.Arrival).DayOfWeek));
        }

        return days;
    }

    /// <summary>Which stage of the run this rider is in right now.</summary>
    public Journey Stage(Student student, DateTimeOffset now, ArrivalPrediction? prediction, DateTimeOffset? schoolArrival)
    {
        RiderInfo? info = _latest.GetValueOrDefault(student.ChildId);
        Run clockRun = Clock.RunOf(now);

        (DateTimeOffset Start, DateTimeOffset End)? approach = RunWindows.Approach(
            Clock, student.ScheduledFor(clockRun), LearnedTime(student.ChildId, clockRun).Time, now);

        return JourneyStageMachine.Evaluate(
            new StageInputs
            {
                Now = now,
                DistanceMiles = info?.DistanceMiles,
                NextArrival = prediction?.Arrival,
                NextRun = prediction?.Run,
                PredictionSource = prediction?.Source,
                SchoolArrival = schoolArrival,
                LastPickup = student.LastScanOf(ScanKind.Pickup)?.Timestamp,
                LastDropoff = student.LastScanOf(ScanKind.Dropoff)?.Timestamp,
                ApproachOpen = RunWindows.IsOpen(approach, now),
                RideHomeEnded = RideHomeEnded(student.ChildId, now),
            },
            Clock);
    }

    // --------------------------------------------------------------- learning

    /// <summary>
    /// Turn closed windows into arrivals. Returns whether anything changed, so
    /// the caller knows to persist.
    /// </summary>
    public bool PromotePending(IReadOnlyDictionary<long, Student> students, DateTimeOffset now)
    {
        bool changed = false;

        // The approach is watched over a wider window than the arrival, so a run
        // can have a recorded approach and no pending arrival at all — a day
        // nobody was collected. Both have to be swept.
        foreach (RunKey key in _pending.Keys.Union(_approach.Keys).ToList())
        {
            if (!students.TryGetValue(key.ChildId, out Student? student))
            {
                _pending.Remove(key);
                _approach.Remove(key);
                continue;
            }

            (DateTimeOffset Start, DateTimeOffset End)? window = RideHomeRunning(
                student, key.Run, key.Day,
                RunWindows.Arrival(Clock, student.ScheduledFor(key.Run), LearnedTime(key.ChildId, key.Run).Time, now));

            bool stillOpen = window is not null && key.Day == Clock.DateOf(now) && now <= window.Value.End;
            if (stillOpen)
            {
                continue;
            }

            _approach.Remove(key, out ApproachRecorder? approach);
            bool hadPending = _pending.Remove(key, out (double ClosestMiles, DateTimeOffset When) pending);

            // A run where the bus never really came — nobody to collect, or a
            // cancelled route — must not be learned as an arrival time.
            if (!hadPending || pending.ClosestMiles > Tuning.ArrivalThresholdMiles)
            {
                continue;
            }

            approach ??= new ApproachRecorder();
            (IReadOnlyDictionary<int, int> legs, IReadOnlyList<TrackPoint> track, int recedes, int stale) =
                approach.Finish(pending.When);

            (int? errorAtFive, int? errorAtArrival) = Score(key, pending.When);
            IReadOnlyList<AccuracyPoint> accuracy = Accuracy(
                _predicted.GetValueOrDefault(key) ?? [], pending.When);
            _predicted.Remove(key);

            List<RunArrival> history = _arrivals.TryGetValue(key.ChildId, out List<RunArrival>? existing)
                ? existing
                : [];

            RunArrival learned = new()
            {
                Run = key.Run,
                Arrival = pending.When,
                ClosestMiles = pending.ClosestMiles,
                Substitute = student.SubstituteBus is not null,
                Legs = legs,
                Track = track,
                Traffic = approach.FinishTraffic(pending.When),
                Recedes = recedes,
                Stale = stale,
                Boarded = BoardingFor(student, key.Run, key.Day),
                ErrorAtFiveMinutes = errorAtFive,
                ErrorAtArrival = errorAtArrival,
                Accuracy = accuracy,
            };

            // Through Merge, never a plain Add: a bus reaches a stop once per
            // run per day, so a second record of the same one is a fault
            // upstream and must not become a second sample.
            _arrivals[key.ChildId] = TrimPerRun(Merge(history, [learned]));
            changed = true;
        }

        return changed;
    }

    private DateTimeOffset? BoardingFor(Student student, Run run, DateOnly day) =>
        student.Scans
            .Where(scan => scan.Kind == ScanKind.Pickup
                && Clock.DateOf(scan.Timestamp) == day
                && Clock.RunOf(scan.Timestamp) == run)
            .Select(scan => (DateTimeOffset?)scan.Timestamp)
            .LastOrDefault();

    /// <summary>
    /// Combine two sets of arrivals, keeping whichever record knows more.
    /// </summary>
    /// <remarks>
    /// A bus reaches a given stop once per run per day, so that PAIR identifies
    /// an arrival — not its timestamp, which differs by microseconds between the
    /// live path and a replay of the same reading. Treating those as separate
    /// arrivals let duplicates accumulate, each counting towards the sample
    /// total, and let a replay carrying a fuller record be discarded as already
    /// known.
    ///
    /// Whether history has been read for an arrival is a property of the
    /// ARRIVAL, not of whichever record won, so it survives from either side.
    /// </remarks>
    private List<RunArrival> Merge(IEnumerable<RunArrival> existing, IEnumerable<RunArrival> fresh)
    {
        // A review done again on a newer basis replaces the old one whichever
        // record wins: else a phone holding the old review hands it back, and
        // the run reads "GPS unreliable" again until it is reviewed once more.
        static RunReview? Newer(RunReview? first, RunReview? second) =>
            first is null ? second
            : second is null ? first
            : second.Basis > first.Basis ? second
            : first;

        Dictionary<(Run, DateOnly), RunArrival> byRunDay = [];

        foreach (RunArrival item in existing.Concat(fresh))
        {
            (Run, DateOnly) key = (item.Run, Clock.DateOf(item.Arrival));
            if (!byRunDay.TryGetValue(key, out RunArrival? current))
            {
                byRunDay[key] = item;
                continue;
            }

            RunArrival winner = Compare(item.Knows, current.Knows) > 0 ? item : current;
            RunArrival loser = ReferenceEquals(winner, item) ? current : item;

            // So is what the worker made of it afterwards. The phone's own
            // record of a run it watched can know more legs than the worker's
            // and still have no matched road or review, which only the worker
            // writes -- and winning must not throw those away.
            byRunDay[key] = winner with
            {
                Replayed = item.Replayed || current.Replayed,
                Road = winner.RoadConfidence is null ? loser.Road : winner.Road,
                RoadConfidence = winner.RoadConfidence ?? loser.RoadConfidence,
                Review = Newer(winner.Review, loser.Review),
                Traffic = winner.Traffic.Count > 0 ? winner.Traffic : loser.Traffic,
                Accuracy = Recorded(winner) ?? Recorded(loser) ?? (winner.Accuracy.Count > 0 ? winner.Accuracy : loser.Accuracy),
                AccuracyRebuilt = (Recorded(winner) ?? Recorded(loser)) is null
                    && (winner.Accuracy.Count > 0 ? winner.AccuracyRebuilt : loser.AccuracyRebuilt),
                ErrorAtFiveMinutes = winner.ErrorAtFiveMinutes ?? loser.ErrorAtFiveMinutes,
                ErrorAtArrival = winner.ErrorAtArrival ?? loser.ErrorAtArrival,
            };
        }

        return byRunDay.Values.OrderBy(item => item.Arrival).ToList();

        static int Compare((int Legs, int Track) left, (int Legs, int Track) right) =>
            left.Legs != right.Legs ? left.Legs.CompareTo(right.Legs) : left.Track.CompareTo(right.Track);
    }

    /// <summary>Keep the most recent arrivals of EACH run, counted separately.</summary>
    private static List<RunArrival> TrimPerRun(List<RunArrival> history)
    {
        List<RunArrival> kept = [];

        foreach (Run run in (ReadOnlySpan<Run>)[Run.Am, Run.Pm])
        {
            List<RunArrival> matching = history.Where(item => item.Run == run).ToList();
            if (matching.Count > Tuning.ArrivalHistoryLimit)
            {
                matching = matching[^Tuning.ArrivalHistoryLimit..];
            }

            kept.AddRange(matching);
        }

        kept.Sort((left, right) => left.Arrival.CompareTo(right.Arrival));
        return kept;
    }

    /// <summary>Monday as 0, matching the weekday numbering the ladder was learned with.</summary>
    private static int MondayIsZero(DayOfWeek day) => ((int)day + 6) % 7;
}
