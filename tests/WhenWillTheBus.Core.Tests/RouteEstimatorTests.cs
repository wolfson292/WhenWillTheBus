// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Model;
using WhenWillTheBus.Core.Prediction;

namespace WhenWillTheBus.Core.Tests;

/// <summary>
/// The mornings the bus crawls. One road, due east to the stop, forty legs
/// long. Most mornings every leg takes thirty seconds; some mornings legs
/// twenty to thirty take ninety each. A bus that has been crawling there is
/// on one of those mornings, and the estimate should say so while it still
/// matters -- and should not say so of a bus that is sailing through.
/// </summary>
public sealed class RouteEstimatorTests
{
    private const int Legs = 40;
    private const int CrawlFrom = 20;
    private const int CrawlTo = 30;
    private const int Poll = 30;

    private static readonly Student Rider = EngineFixtures.MorningOnly;

    /// <summary>Where the bus is each thirty seconds, in legs along the road, until it reaches the stop.</summary>
    private static List<double> Journey(bool crawls, double fromLeg = 0)
    {
        List<double> legs = [fromLeg];
        while (legs[^1] < Legs - 1e-9)
        {
            double here = legs[^1];
            bool crawling = crawls && here >= CrawlFrom - 1e-9 && here < CrawlTo - 1e-9;
            legs.Add(Math.Min(Legs, here + (crawling ? 1.0 / 3 : 1.0)));
        }

        return legs;
    }

    private static GeoPoint At(double leg) =>
        new(EngineFixtures.Latitude, EngineFixtures.WestEnd + (leg * EngineFixtures.LegLongitude));

    /// <summary>A whole past journey as its track: seconds before the arrival at each fix.</summary>
    private static List<TrackPoint> Track(bool crawls)
    {
        List<double> legs = Journey(crawls);
        return [.. legs.Select((leg, tick) =>
            new TrackPoint((legs.Count - 1 - tick) * Poll, At(leg).Latitude, At(leg).Longitude))];
    }

    /// <summary>Four quick mornings and two that crawled.</summary>
    private static List<IReadOnlyList<TrackPoint>> Past() =>
        [Track(false), Track(false), Track(true), Track(false), Track(true), Track(false)];

    /// <summary>
    /// Today as polled from leg ten until the bus is at <paramref name="untilLeg"/>,
    /// counted in seconds ago.
    /// </summary>
    private static List<TrackPoint> Today(bool crawls, double untilLeg)
    {
        List<double> legs = [.. Journey(crawls, 10).TakeWhile(leg => leg <= untilLeg + 1e-9)];
        return [.. legs.Select((leg, tick) =>
            new TrackPoint((legs.Count - 1 - tick) * Poll, At(leg).Latitude, At(leg).Longitude))];
    }

    /// <summary>Seconds a journey still has from a leg.</summary>
    private static int Left(bool crawls, double leg) => (Journey(crawls, leg).Count - 1) * Poll;

    [Fact]
    public void ABusThatHasBeenCrawling_IsReadAgainstTheMorningsThatCrawled()
    {
        List<TrackPoint> today = Today(crawls: true, untilLeg: 25);

        RouteEstimator.Reading? reading = RouteEstimator.Estimate(today, today.Count - 1, Past());

        Assert.NotNull(reading);
        Assert.Equal(450, Left(crawls: false, 25));
        Assert.Equal(750, Left(crawls: true, 25));
        Assert.InRange(reading.Value.Remaining, 720, 780);
        Assert.Equal(6, reading.Value.Seen);
    }

    /// <summary>The quick mornings are still in the range: they happened, and the band says what is known.</summary>
    [Fact]
    public void TheRangeStillCoversEveryPastJourney()
    {
        List<TrackPoint> today = Today(crawls: true, untilLeg: 25);

        RouteEstimator.Reading reading = RouteEstimator.Estimate(today, today.Count - 1, Past())!.Value;

        Assert.InRange(reading.Low, 420, 480);
        Assert.InRange(reading.High, 750, 810);
    }

    [Fact]
    public void ABusSailingThroughTheSameStretch_IsNotReadAsCrawling()
    {
        List<TrackPoint> today = Today(crawls: false, untilLeg: 25);

        RouteEstimator.Reading? reading = RouteEstimator.Estimate(today, today.Count - 1, Past());

        Assert.NotNull(reading);
        Assert.InRange(reading.Value.Remaining, 420, 480);
    }

    /// <summary>
    /// Before the stretch nothing tells the mornings apart, and the guess is
    /// the EARLY side of them: saying later is what leaves a child at the kerb.
    /// </summary>
    [Fact]
    public void BeforeAnythingTellsThemApart_TheEstimateLeansEarly()
    {
        List<TrackPoint> today = Today(crawls: true, untilLeg: 18);
        List<IReadOnlyList<TrackPoint>> halfAndHalf =
            [Track(false), Track(true), Track(false), Track(true), Track(false), Track(true)];

        RouteEstimator.Reading? reading = RouteEstimator.Estimate(today, today.Count - 1, halfAndHalf);

        // The middle of three quick mornings and three slow would be halfway
        // between them.
        Assert.NotNull(reading);
        Assert.Equal(Left(crawls: false, 18), reading.Value.Remaining);
        Assert.Equal(600, Left(crawls: true, 18) - Left(crawls: false, 18));
    }

    /// <summary>An estimate is made from what had been seen by then, never from what came after.</summary>
    [Fact]
    public void NothingAfterThePollIsRead()
    {
        List<TrackPoint> whole = Today(crawls: true, untilLeg: 28);
        int index = whole.Count - 6;
        List<TrackPoint> cut = [.. whole.Take(index + 1)];

        Assert.Equal(
            RouteEstimator.Estimate(cut, index, Past()),
            RouteEstimator.Estimate(whole, index, Past()));
    }

    /// <summary>A replay that remembers what it has already asked gets the answers it would have without.</summary>
    [Fact]
    public void RememberingEarlierPolls_ChangesNothing()
    {
        List<TrackPoint> today = Today(crawls: true, untilLeg: 28);
        List<IReadOnlyList<TrackPoint>> past = Past();
        Dictionary<int, int?[]?> memo = [];

        for (int index = 0; index < today.Count; index++)
        {
            Assert.Equal(
                RouteEstimator.Estimate(today, index, past),
                RouteEstimator.Estimate(today, index, past, memo));
        }
    }

    [Fact]
    public void ABusNotYetSeenToMove_HasNoRouteEstimate()
    {
        List<TrackPoint> today = [.. Today(crawls: false, untilLeg: 25).TakeLast(1)];

        Assert.Null(RouteEstimator.Estimate(today, 0, Past()));
    }

    [Fact]
    public void OnePastJourney_IsNotEnough()
    {
        List<TrackPoint> today = Today(crawls: false, untilLeg: 25);

        Assert.Null(RouteEstimator.Estimate(today, today.Count - 1, [Track(false)]));
    }

    // ------------------------------------------------------ weighted quantile

    [Theory]
    [InlineData(new[] { 100, 200, 300 }, 200.0)]
    [InlineData(new[] { 100, 200, 300, 400 }, 250.0)]
    [InlineData(new[] { 300, 100 }, 200.0)]
    [InlineData(new[] { 100 }, 100.0)]
    public void AtAHalfWithEqualWeights_ItIsTheMedian(int[] values, double expected)
    {
        List<(int, double)> weighted = [.. values.Select(value => (value, 1.0))];

        Assert.Equal(expected, RouteEstimator.WeightedQuantile(weighted, 0.5), 6);
    }

    [Fact]
    public void BelowAHalf_ItIsBelowTheMedian_AndNeverBelowTheLeast()
    {
        List<(int, double)> weighted = [(100, 1.0), (200, 1.0), (300, 1.0), (400, 1.0), (500, 1.0)];

        Assert.Equal(225.0, RouteEstimator.WeightedQuantile(weighted, 0.35), 6);
        Assert.Equal(100.0, RouteEstimator.WeightedQuantile(weighted, 0.0), 6);
        Assert.Equal(500.0, RouteEstimator.WeightedQuantile(weighted, 1.0), 6);
    }

    [Fact]
    public void WeightDecidesIt_NotTheCount()
    {
        List<(int, double)> weighted = [(100, 0.05), (110, 0.05), (120, 0.05), (130, 0.05), (700, 1.0), (720, 1.0)];

        Assert.InRange(RouteEstimator.WeightedQuantile(weighted, Tuning.RouteQuantile), 600, 720);
    }

    // ------------------------------------------------------------------ polls

    [Fact]
    public void AStandingGap_IsFilledWithAPollEveryThirtySeconds()
    {
        GeoPoint here = At(10);
        GeoPoint next = At(11);
        List<TrackPoint> track =
        [
            new(300, here.Latitude, here.Longitude),
            new(180, here.Latitude, here.Longitude),
            new(150, next.Latitude, next.Longitude),
        ];

        List<TrackPoint> polls = RouteEstimator.Polls(track);

        Assert.Equal([300, 270, 240, 210, 180, 150], polls.Select(poll => poll.SecondsBeforeArrival));
        Assert.All(polls.Take(5), poll => Assert.Equal(here, poll.Position));
    }

    [Fact]
    public void AGapTheBusMovedAcross_IsLeftAsItIs()
    {
        List<TrackPoint> track =
        [
            new(300, At(10).Latitude, At(10).Longitude),
            new(180, At(11).Latitude, At(11).Longitude),
        ];

        Assert.Equal(track, RouteEstimator.Polls(track));
    }

    // ------------------------------------------------------- the live engine

    private static RunArrival Morning(int day, bool crawls) => new()
    {
        Run = Run.Am,
        Arrival = EngineFixtures.LocalAt(2026, 9, day, 8, 0),
        ClosestMiles = 0.05,
        Track = Track(crawls),
    };

    /// <summary>The engine, watching today's bus from leg ten at 07:30 until it is at <paramref name="untilLeg"/>.</summary>
    private static (PredictionEngine Engine, DateTimeOffset Now) Watched(bool crawls, double untilLeg)
    {
        PredictionEngine engine = new(EngineFixtures.Clock);
        engine.LoadHistory(
            EngineFixtures.ChildId,
            [
                Morning(8, false), Morning(9, false), Morning(10, true),
                Morning(11, false), Morning(14, true), Morning(15, false),
            ]);

        DateTimeOffset now = EngineFixtures.LocalAt(2026, 9, 17, 7, 30);
        foreach (double leg in Journey(crawls, 10).TakeWhile(leg => leg <= untilLeg + 1e-9))
        {
            now = now.AddSeconds(Poll);
            engine.Observe(Rider, EngineFixtures.Reading(At(leg), Geo.DistanceMiles(At(leg), At(Legs))), now);
        }

        return (engine, now);
    }

    [Fact]
    public void TheLiveEstimate_FollowsACrawlingBus()
    {
        (PredictionEngine engine, DateTimeOffset now) = Watched(crawls: true, untilLeg: 25);

        ArrivalPrediction? prediction = engine.PredictNextArrival(Rider, now);

        Assert.NotNull(prediction);
        Assert.Equal(PredictionBasis.Route, prediction.Basis);
        Assert.InRange((prediction.Arrival - now).TotalSeconds, 720, 780);
    }

    [Fact]
    public void TheLiveEstimate_DoesNotSlowABusThatIsNotCrawling()
    {
        (PredictionEngine engine, DateTimeOffset now) = Watched(crawls: false, untilLeg: 25);

        ArrivalPrediction? prediction = engine.PredictNextArrival(Rider, now);

        Assert.NotNull(prediction);
        Assert.Equal(PredictionBasis.Route, prediction.Basis);
        Assert.InRange((prediction.Arrival - now).TotalSeconds, 420, 480);
    }

    /// <summary>The replay is the live estimate run again: one function, so one answer.</summary>
    [Fact]
    public void TheReplay_SaysWhatTheLiveEstimateSaid()
    {
        (PredictionEngine engine, DateTimeOffset now) = Watched(crawls: true, untilLeg: 25);
        ArrivalPrediction live = engine.PredictNextArrival(Rider, now)!;

        // The same morning once it is over: it reached the stop 750 seconds on.
        RunArrival today = new()
        {
            Run = Run.Am,
            Arrival = now.AddSeconds(Left(crawls: true, 25)),
            ClosestMiles = 0.05,
            Track = [.. Journey(true, 10).Select((leg, tick) => new TrackPoint(
                ((Journey(true, 10).Count - 1 - tick) * Poll), At(leg).Latitude, At(leg).Longitude))],
        };

        AccuracyReplay.Poll replayed = AccuracyReplay
            .Trace(today, engine.ArrivalsFor(EngineFixtures.ChildId), EngineFixtures.Clock)
            .First(poll => poll.SecondsBefore == Left(crawls: true, 25));

        Assert.Equal("route", replayed.Basis);
        Assert.Equal((int)(live.Arrival - today.Arrival).TotalSeconds, replayed.Said);
    }
}
