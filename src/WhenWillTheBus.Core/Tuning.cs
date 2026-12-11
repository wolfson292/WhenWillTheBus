// SPDX-License-Identifier: GPL-3.0-or-later

namespace WhenWillTheBus.Core;

/// <summary>
/// Every tuning constant, with what it cost to learn. All distances in MILES:
/// the API's kilometre accounts are converted once, at the boundary.
/// </summary>
public static class Tuning
{
    /// <summary>
    /// The API advertises a 15-second refresh. 30 keeps the marker useful at
    /// half the request rate against somebody else's service.
    /// </summary>
    public static readonly TimeSpan BusPollInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Roster and scan history change a handful of times a day. Known to be too
    /// slow around afternoon loading — see the open work in the handoff.
    /// </summary>
    public static readonly TimeSpan ScanPollInterval = TimeSpan.FromSeconds(300);

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How close the bus must come for a pass to count as "it stopped here". A
    /// run where nobody boards can stay half a mile out, so a loose threshold
    /// would learn arrivals that never happened.
    /// </summary>
    public const double ArrivalThresholdMiles = 0.3;

    /// <summary>
    /// The bus passes the stop on unrelated routes at other times — observed
    /// touching the stop at 06:13 for an 07:56 pickup. Only arrivals within
    /// this far either side of the run's LEARNED centre are recognised.
    /// </summary>
    public static readonly TimeSpan RunWindow = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How much longer an afternoon run is watched while the rider is aboard and
    /// the bus has not reached the stop. A substitute ran 30+ minutes late on
    /// 28 Oct; an hour covers that with room, and still ends a run whose
    /// arrival was simply missed.
    /// </summary>
    public static readonly TimeSpan LateRideGrace = TimeSpan.FromMinutes(60);

    /// <summary>
    /// Watching has to start well before the arrival window opens, or the outer
    /// rungs are never seen being crossed.
    /// </summary>
    /// <remarks>
    /// The window used to be centred on the timetable, and the afternoon
    /// timetable here reads 17:48 against a real arrival around 17:20 — so the
    /// window opened at 17:18, by which time the bus had already crossed the 3,
    /// 2 and 1 mile rungs. Every one was discarded and the estimate fell back
    /// to the clock median all afternoon.
    /// </remarks>
    public static readonly TimeSpan ApproachLead = TimeSpan.FromMinutes(45);

    /// <summary>
    /// A ladder of anchors, not one. Each rung records how long the rest of the
    /// journey took from that distance, and the estimate re-anchors to the
    /// tightest rung the bus has been WATCHED crossing.
    /// </summary>
    /// <remarks>
    /// A single 1.0-mile anchor left everything above it running on the clock
    /// median: on 3 Sep the bus was 2.2 miles out and 6 minutes away while the
    /// estimate still said 15.
    /// </remarks>
    public static readonly double[] AnchorLadderMiles = [3.0, 2.0, 1.0, 0.5];

    /// <summary>
    /// How far OUTSIDE a rung the previous reading must have been for the next
    /// one to count as crossing it inward.
    /// </summary>
    /// <remarks>
    /// The bus parks at exactly 3.0 miles, which is the outer rung, so a bare
    /// "was above, now at or below" is satisfied sooner or later by GPS jitter
    /// while the bus stands still — and the recede hysteresis cannot undo it,
    /// because a few metres of wobble never reaches 3.45. Two per cent of three
    /// miles is about 320 feet: far more than a fix wanders, far less than a
    /// bus travels between polls.
    /// </remarks>
    public const double CrossingMargin = 1.02;

    /// <summary>
    /// A crossing is discarded once the bus is back outside that rung by this
    /// factor, which is loose enough to ignore GPS jitter.
    /// </summary>
    /// <remarks>
    /// On 11 Sep the bus sat at 2.7 miles at 17:05, drifted back out to 3.8
    /// serving other stops, then came in for real at 17:13 — anchoring on the
    /// first touch would have been eight minutes wrong.
    /// </remarks>
    public const double RecedeHysteresis = 1.15;

    /// <summary>
    /// How close the bus must come before the morning bus counts as having SET
    /// OFF, which is when the worker starts the card on the phone by itself.
    /// </summary>
    /// <remarks>
    /// The morning bus waits between 3.03 and 3.12 miles out and leaves 8 to 14
    /// minutes before it reaches the stop: on 7 Oct it read 3.08, 3.07, 2.99,
    /// then 2.68 a minute later, and arrived eight minutes after that. Inside
    /// the outer rung by more than a fix wanders while the bus stands still,
    /// and crossed within a poll of it actually moving.
    ///
    /// Cutting this close matters because nobody opens the app on a school
    /// morning. On 7 Oct the app was opened by hand at 07:48, its card never
    /// reached the worker, and the only estimate the card ever had was one
    /// made before the bus had moved.
    /// </remarks>
    public const double DepartedMiles = 2.9;

    /// <summary>How long before the bus is due the "time to go" alert is sent.</summary>
    public static readonly TimeSpan FinalAlertLead = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long before the morning bus is due the "get ready" alert is sent,
    /// going by the estimate alone.
    /// </summary>
    /// <remarks>
    /// From 16 Nov the morning bus shows itself only about five minutes out,
    /// so the five-minute alert is also the first sign of it, and it came
    /// four to five and a half minutes ahead in the week to 11 Dec. Ten
    /// minutes from the estimate is time to find shoes. Only in the morning:
    /// in the afternoon the boarding scan is the heads-up, an hour ahead.
    /// </remarks>
    public static readonly TimeSpan GetReadyLead = TimeSpan.FromMinutes(10);

    /// <summary>How often to ask a traffic service about the rest of a run being watched.</summary>
    /// <remarks>
    /// About 80 a school day at once a minute -- a morning window of twenty
    /// minutes and an afternoon of an hour; see TrafficLegMiles for the calls each costs.
    /// </remarks>
    public static readonly TimeSpan TrafficEvery = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The closest two points sent to a traffic service may be. A bus waiting
    /// at a stop leaves a pile of fixes that only confuse a route reconstruction.
    /// </summary>
    public const double TrafficPointSpacingMiles = 0.05;

    /// <summary>The most points of route sent to a traffic service at once.</summary>
    public const int TrafficPointLimit = 150;

    /// <summary>
    /// How long each leg of the route ahead is, for a service that takes no
    /// route of its own. Short enough that the fastest way between the two ends
    /// is the bus's road, so the sum follows the bus round every estate.
    /// </summary>
    /// <remarks>
    /// Replayed on 13 Nov against that afternoon's run, from 56 minutes out:
    /// six equal legs came to 13 miles and 24 minutes for a run of 21 miles
    /// that took 56, because each leg took the short way past the bus's loops.
    /// Legs between the stops the bus was seen standing at did little better,
    /// 17 miles: at a fix every thirty seconds most stops are never seen. A
    /// leg every quarter to a third of a mile along a past run came to 20-25
    /// miles, and from 24 minutes out to within three minutes of the real time,
    /// before anything was added for the stops themselves.
    /// </remarks>
    public const double TrafficLegMiles = 0.3;

    /// <summary>
    /// The most legs asked about at once. A 21-mile afternoon is about seventy;
    /// past the cap the legs simply grow longer. Sixty a minute for about 80
    /// minutes a school day is under 5,000 calls, against Apple's 25,000.
    /// </summary>
    public const int TrafficLegLimit = 60;

    /// <summary>How old a traffic answer may be and still steer an estimate: one ask and one poll.</summary>
    public static readonly TimeSpan TrafficFreshFor = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Past runs with traffic recorded the same way before either traffic
    /// estimate answers. Three is a median that one odd day cannot carry.
    /// </summary>
    public const int TrafficMinRuns = 3;

    /// <summary>Recorded answers a past run needs to count as one of those.</summary>
    public const int TrafficMinSamples = 5;

    /// <summary>
    /// How long the bus must stand still before it counts as parked rather than
    /// stopped. Longer than a red light or a stop for another child, short
    /// enough to catch a layover well before it has done any damage.
    /// </summary>
    /// <remarks>
    /// From Mon 2 Nov the morning bus began reporting forty minutes early and
    /// waiting 2.6 miles out, inside <see cref="DepartedMiles"/>, from about
    /// 07:17 to 07:43. Every past journey had passed that spot moving, about
    /// seven minutes from the stop, so the route match said "seven minutes" for
    /// as long as it stood there. The five-minute alert went out at 07:19 on
    /// 3 Nov and 07:23 on 4 Nov, for buses that came at 07:54 and 08:00.
    /// </remarks>
    public static readonly TimeSpan ParkedAfter = TimeSpan.FromMinutes(3);

    /// <summary>
    /// How far the fixes may wander while the bus counts as standing still:
    /// about eighty metres, several times GPS scatter and well under a block.
    /// </summary>
    public const double ParkedRadiusMiles = 0.05;

    /// <summary>
    /// Nearer than this a bus standing still is not parked, it is working: a
    /// stop for another child, or waiting at the rider's own stop. Both layovers
    /// seen so far, the depot at 3.0 miles and the 2.6-mile wait from 2 Nov,
    /// are well outside it.
    /// </summary>
    public const double ParkedBeyondMiles = 1.0;

    /// <summary>
    /// How far a new estimate may say EARLIER before the published one follows
    /// it. See <see cref="ArrivalHoldLater"/>.
    /// </summary>
    public static readonly TimeSpan ArrivalHoldEarlier = TimeSpan.FromSeconds(45);

    /// <summary>
    /// How far a new estimate may say LATER before the published one follows
    /// it. Wider than <see cref="ArrivalHoldEarlier"/> because a late number is
    /// the costly one, and is not to be reached for on one poll.
    /// </summary>
    /// <remarks>
    /// The route match is accurate and noisy at once: measured on 16 Sep the
    /// target swung across twelve minutes (17:18–17:30), changing every 30–60
    /// seconds, while the bus arrived within a minute of where the median had
    /// sat the whole time. Publishing every wobble made the display jitter and
    /// drove 25 notification pushes in 20 minutes -- hence a hold at all.
    ///
    /// It used to hold for as long as the number stayed inside the band, and
    /// on this route the band is wide: replayed over 58 runs, 26 of the 30
    /// readings more than three minutes off at 15, 10, 5 or 3 minutes out were
    /// a number held long after the estimate had moved. On 13 Nov the morning
    /// phone showed 8.2 minutes late five minutes out while the route said
    /// 1.7. Holding only within 45 s earlier and 90 s later, and still only
    /// inside the band, took those readings from 30 to 21, the late ones from
    /// 26 to 10, the typical error from 0.90 to 0.73 minutes, at 3.8 changes of
    /// the shown time in the last 20 minutes against 2.6.
    /// </remarks>
    public static readonly TimeSpan ArrivalHoldLater = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Where among the past journeys' remaining times the route estimate is
    /// read: a little below the middle, because the middle leans late.
    /// </summary>
    /// <remarks>
    /// See <see cref="Prediction.RouteEstimator"/>. Replayed over the runs
    /// before 15 Oct, anything from 0.30 to 0.40 did as well as each other and
    /// better than a half; lower than that gained nothing more there and cost
    /// minutes on the slow mornings of November, where early is already the
    /// error.
    /// </remarks>
    public const double RouteQuantile = 0.35;

    /// <summary>
    /// The nearest look back at how the bus has been getting on. Nearer than
    /// this, one stop for another child is the whole of the difference
    /// between a past journey and today.
    /// </summary>
    public static readonly TimeSpan PaceLookbackFrom = TimeSpan.FromSeconds(90);

    /// <summary>The farthest look back at how the bus has been getting on.</summary>
    public static readonly TimeSpan PaceLookbackTo = TimeSpan.FromSeconds(180);

    /// <summary>
    /// How far a past journey's implied arrival may have moved over that look
    /// back before it counts for much less: each tolerance adrift divides its
    /// weight by e. One poll, which is as finely as a fix places the bus.
    /// </summary>
    public static readonly TimeSpan PaceTolerance = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the last route estimate stands in when the route match drops
    /// out mid-run, before the rungs and the clock take over.
    /// </summary>
    /// <remarks>
    /// The match drops out where a past journey drove the same road twice --
    /// a loop -- and it cannot tell which pass the bus is on, and then fell
    /// straight to the usual time of day: on a late day a quarter of an hour
    /// wrong. On 3 Nov nineteen past afternoons passed the bus and none would
    /// place it, and the estimate sat 33 minutes early for minutes at a time.
    ///
    /// Replayed over 58 runs: ten minutes halves the runs with such jumps
    /// (14 to 7), leaves no run more than two minutes worse at 15, 10, 5 or 3
    /// minutes out, and longer gains nothing. Telling the passes of a loop
    /// apart by where the bus last matched was tried as well and made the
    /// estimate worse on four runs by up to 12 minutes, so it is not done.
    /// </remarks>
    public static readonly TimeSpan RouteDropoutBridge = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How much farther from the stop than when the route last placed it the
    /// bus may be and still be bridged. A bus driving AWAY is not on the route
    /// the last estimate assumed: on 2 Nov the morning bus passed 0.8 miles
    /// from the stop, then drove out to 5.4 miles and parked, and bridging held
    /// "nearly here" for ten minutes where the usual time was right.
    /// </summary>
    public const double RouteDropoutDriftMiles = 0.5;

    /// <summary>Below this, nothing is worth republishing however tight the band gets.</summary>
    public static readonly TimeSpan ArrivalHysteresisFloor = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The narrowest a route-matched band may claim to be. On 17 Sep a
    /// two-sample match reported earliest and latest as the same instant —
    /// uncertainty of zero, from a sample of two.
    /// </summary>
    public static readonly TimeSpan RouteBandFloor = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Capped by count: about 100 minutes at a 30-second poll, comfortably more
    /// than the ~70-minute afternoon run. When the cap bites, the samples
    /// NEAREST the arrival are kept — that is the part the estimate hangs on.
    /// </summary>
    public const int TrackSampleLimit = 200;

    /// <summary>A little over a metre. Seven decimals would triple the store to record GPS noise.</summary>
    public const int CoordinatePrecision = 5;

    /// <summary>
    /// Kept per run, not shared. A combined cap lets the two daily runs compete,
    /// so a stretch of missed afternoons quietly evicts mornings that were still
    /// worth learning from. 30 each is roughly six school weeks.
    /// </summary>
    public const int ArrivalHistoryLimit = 30;

    /// <summary>
    /// How many of the most recent runs the usual time of day is the median
    /// of. Fewer than are kept, because the timetable moves.
    /// </summary>
    /// <remarks>
    /// It was all thirty kept runs. From 16 Nov the morning bus came at
    /// 07:46-07:50 where it had come around 08:00, and three weeks later the
    /// usual time still read 07:58: ten school mornings each 9 to 13 minutes
    /// late until the bus showed itself, about five minutes before it came.
    /// Replayed over every run to 4 Dec, the last five were typically 3.4
    /// minutes out in the morning against 6.0 and within half a minute by the
    /// fourth morning of the new time, and 2.9 against 3.6 in the afternoon.
    /// Eight and ten did worse than five on both runs. An odd number, so the
    /// median is a time the bus actually came, and two odd days in a week
    /// still leave three to outvote them.
    /// </remarks>
    public const int UsualTimeRuns = 5;

    /// <summary>
    /// Whether the morning CLOCK estimate goes by the earliest of the recent
    /// runs rather than their middle. The afternoon keeps the middle.
    /// </summary>
    /// <remarks>
    /// Late is the dangerous direction, and in the morning the clock is all
    /// there is until the bus shows itself five minutes out. Replayed over the
    /// mornings 30 Nov to 11 Dec with the five runs before each: the middle
    /// showed the bus more than two minutes later than it came on 5 of 10,
    /// the earliest on 1 of 10, and never more than five minutes early, at a
    /// typical 2.8 minutes off against 1.4 -- mostly early, which is waiting
    /// at the kerb rather than missing the bus. Over the whole term, 4 of 26
    /// against 11. The second-earliest sat between them on lateness and no
    /// better on anything else. Afternoons read earlier picks 5 to 11 minutes
    /// early more often than not, and are mostly timed from the boarding scan
    /// anyway, so they keep the middle. The usual time SHOWN, and the windows
    /// that are centred on it, stay the middle in both runs.
    /// </remarks>
    public const bool MorningClockReadsEarliest = true;

    /// <summary>
    /// How many runs of the same kind, nearest in date, a finished run is
    /// reviewed against: its usual time, distance and roads.
    /// </summary>
    /// <remarks>
    /// It was every kept run. From 16 Nov the morning bus showed itself only
    /// about 1.2 miles out, and every one of those mornings was set against a
    /// usual distance of 3.5 miles from October and judged "GPS unreliable,
    /// left off the map" -- twenty mornings in a row, so the new route never
    /// drew. Nearest in date rather than last, so a backlog run is judged by
    /// its own weeks, and five for the reason <see cref="UsualTimeRuns"/> is.
    /// </remarks>
    public const int ReviewPeerRuns = 5;

    /// <summary>
    /// Timed rides home needed before the boarding scan plus the usual ride
    /// stands in for the usual time of day. Three, as for every other median
    /// here: two cannot say which of them is the odd one.
    /// </summary>
    public const int RideHomeMinRuns = 3;

    /// <summary>Half a mile: far enough that a walk across school grounds does not count.</summary>
    public const double AboardMovedMiles = 0.5;

    /// <summary>
    /// A school bus is about twelve metres long and a GPS fix is good to eight,
    /// so a quarter mile is generous. It is not trying to prove which seat.
    /// </summary>
    public const double AboardTogetherMiles = 0.25;

    /// <summary>How long "arrived" is worth saying before the day goes quiet again.</summary>
    public static readonly TimeSpan ArrivedDwell = TimeSpan.FromMinutes(3);

    /// <summary>
    /// How far past a learned end-of-ride the "aboard" stage may still run.
    /// </summary>
    /// <remarks>
    /// The scan that ends a ride is the school's, not ours, and it arrives when
    /// it arrives -- so a ride running late must not be read as a ride that
    /// ended. It cannot be unbounded either: an early fault left a morning
    /// progress bar filling for two hours after the rider was in class.
    /// </remarks>
    public static readonly TimeSpan RideOverrun = TimeSpan.FromMinutes(45);

    /// <summary>
    /// How long an aboard stage may run when NOTHING has been learned about the
    /// ride yet, and there is therefore no target to overrun.
    /// </summary>
    /// <remarks>
    /// Generous, because it is bounding the one case with no evidence at all:
    /// the observed morning ride here is 83 minutes, and a cap that cut it off
    /// mid-journey would be the very fault this is here to prevent.
    /// </remarks>
    public static readonly TimeSpan UnlearnedRide = TimeSpan.FromHours(2);

    /// <summary>
    /// The API reports fix age in whole minutes, so a fix instant computed
    /// straight from the clock wobbles across minute boundaries. A new instant
    /// must beat the standing one by more than this to replace it.
    /// </summary>
    public static readonly TimeSpan GpsFixHysteresis = TimeSpan.FromSeconds(90);

    /// <summary>
    /// How far ahead to look for the next run. A Friday evening has to reach
    /// Monday, and a week covers any holiday the history has taught us about.
    /// </summary>
    public const int DaysAhead = 8;

    /// <summary>
    /// How far before each arrival the estimate's error is kept, minute by
    /// minute: a little longer than the afternoon approach is watched.
    /// </summary>
    public const int AccuracyMinutes = 60;

    /// <summary>Monday to Friday, before anything has been learned.</summary>
    public const int SchoolWeek = 5;

    /// <summary>Local hour dividing the morning run from the afternoon one.</summary>
    public const int NoonHour = 12;
}
