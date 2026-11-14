// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Model;
using WhenWillTheBus.Core.Prediction;
using WhenWillTheBus.Core.Storage;

namespace WhenWillTheBus.Core.Tests;

/// <summary>
/// Live traffic is asked about along the bus's own route, kept with the run,
/// and survives the file -- recorded so a backtest can judge it later.
/// </summary>
public sealed class TrafficRecordingTests
{
    private static readonly GeoPoint Stop = new(EngineFixtures.Latitude, EngineFixtures.WestEnd + (40 * EngineFixtures.LegLongitude));

    private static readonly Student Rider = EngineFixtures.MorningOnly with { Stop = Stop };

    private static PredictionEngine Engine()
    {
        PredictionEngine engine = new(EngineFixtures.Clock);
        engine.LoadHistory(
            EngineFixtures.ChildId,
            [
                EngineFixtures.PastMorning(EngineFixtures.LocalAt(2026, 9, 15, 8, 0)),
                EngineFixtures.PastMorning(EngineFixtures.LocalAt(2026, 9, 16, 8, 2)),
            ]);
        return engine;
    }

    [Fact]
    public void TheRouteAheadRunsFromTheBusAlongThePastJourneyToTheStop()
    {
        PredictionEngine engine = Engine();
        DateTimeOffset now = EngineFixtures.LocalAt(2026, 9, 17, 7, 50);
        EngineFixtures.SeenMoving(engine, 600, 2.0, now);

        (Run run, IReadOnlyList<GeoPoint> route, _, _) = engine.RouteAhead(Rider, now)!.Value;

        Assert.Equal(Run.Am, run);
        Assert.Equal(EngineFixtures.WhereItWasWith(600), route[0]);
        Assert.Equal(Stop, route[^1]);

        // Only what is still ahead, heading east, and never back past the bus.
        Assert.All(route.Skip(1), point => Assert.True(point.Longitude > route[0].Longitude));
        Assert.True(route.Count >= 10);
    }

    [Fact]
    public void NoRouteFromASingleFixWithNoHeading()
    {
        PredictionEngine engine = Engine();
        DateTimeOffset now = EngineFixtures.LocalAt(2026, 9, 17, 7, 50);
        engine.Observe(EngineFixtures.MorningOnly, EngineFixtures.Reading(EngineFixtures.WhereItWasWith(600), 2.0), now);

        Assert.Null(engine.RouteAhead(Rider, now));
    }

    [Fact]
    public void NoRouteWithoutAStopToDriveTo()
    {
        PredictionEngine engine = Engine();
        DateTimeOffset now = EngineFixtures.LocalAt(2026, 9, 17, 7, 50);
        EngineFixtures.SeenMoving(engine, 600, 2.0, now);

        Assert.Null(engine.RouteAhead(EngineFixtures.MorningOnly, now));
    }

    [Fact]
    public void TrafficIsKeptWithTheRunTimedBackFromTheArrival()
    {
        ApproachRecorder approach = new();
        DateTimeOffset asked = EngineFixtures.LocalAt(2026, 9, 17, 7, 50);
        approach.AddTraffic(asked, new TrafficReading(660, 540, 120, 2.31));

        TrafficSample sample = Assert.Single(approach.FinishTraffic(asked.AddMinutes(11)));

        Assert.Equal(new TrafficSample(660, 660, 540, 120, 2.31), sample);
    }

    [Fact]
    public void NothingIsKeptOnceTheBusHasArrived()
    {
        ApproachRecorder approach = new();
        DateTimeOffset at = EngineFixtures.LocalAt(2026, 9, 17, 8, 0);
        approach.Sample(Tuning.AnchorLadderMiles, at, 0.01, Tuning.ArrivalThresholdMiles);

        approach.AddTraffic(at.AddMinutes(1), new TrafficReading(60, 60, 0, 0.1));

        Assert.Empty(approach.FinishTraffic(at.AddMinutes(2)));
    }

    [Fact]
    public void TrafficSurvivesTheFile()
    {
        RunArrival run = EngineFixtures.PastMorning(EngineFixtures.LocalAt(2026, 9, 15, 8, 0)) with
        {
            Traffic =
            [
                new TrafficSample(600, 660, 540, 120, 2.31),
                new TrafficSample(540, 590, 480, 110, 2.05, TrafficMethod.Dense, 7, 1_762_900_000, 610),
            ],
        };

        string json = HistoryStore.Serialise([new StoredRider { ChildId = 7, Arrivals = [run] }]);

        Assert.Equal(run.Traffic, Assert.Single(Assert.Single(HistoryStore.Deserialise(json)).Arrivals).Traffic);
    }

    [Fact]
    public void ARunWithoutTrafficWritesNoTrafficField()
    {
        string json = HistoryStore.Serialise([new StoredRider
        {
            ChildId = 7,
            Arrivals = [EngineFixtures.PastMorning(EngineFixtures.LocalAt(2026, 9, 15, 8, 0))],
        }]);

        Assert.DoesNotContain("traffic", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ThinningDropsAPileOfFixesAndKeepsBothEnds()
    {
        GeoPoint start = new(40.74, -74.05);
        GeoPoint end = new(40.74, -74.00);
        List<GeoPoint> points = [start, .. Enumerable.Repeat(new GeoPoint(40.74, -74.03), 20), end];

        List<GeoPoint> thinned = PredictionEngine.Thin(points, 0.05, 150);

        Assert.Equal([start, new GeoPoint(40.74, -74.03), end], thinned);
    }

    [Fact]
    public void ThinningKeepsUnderTheLimit()
    {
        List<GeoPoint> points = [.. Enumerable.Range(0, 400).Select(step => new GeoPoint(40.74, -74.05 + (step * 0.002)))];

        List<GeoPoint> thinned = PredictionEngine.Thin(points, 0.05, 150);

        Assert.True(thinned.Count <= 150);
        Assert.Equal(points[0], thinned[0]);
        Assert.Equal(points[^1], thinned[^1]);
    }
}
