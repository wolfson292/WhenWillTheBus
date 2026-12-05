// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Model;
using WhenWillTheBus.Core.Prediction;

namespace WhenWillTheBus.Core.Tests;

/// <summary>How Apple's time for the route ahead becomes an arrival.</summary>
public sealed class TrafficEstimatorTests
{
    private static readonly DateTimeOffset Day = new(2026, 11, 16, 22, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// A past afternoon whose samples each ran <paramref name="overhead"/>
    /// seconds beyond Apple's time, the roads <paramref name="ratio"/> times
    /// slower than empty, from 10 miles out down to 1.
    /// </summary>
    private static RunArrival Past(int day, int overhead, double ratio = 1.2, int method = TrafficMethod.Dense) => new()
    {
        Run = Run.Pm,
        Arrival = Day.AddDays(-day),
        ClosestMiles = 0.05,
        Traffic = [.. Enumerable.Range(1, 10).Select(mile =>
        {
            int still = mile * 100;
            int travel = (int)(still * ratio);
            return new TrafficSample(travel + overhead, travel, still, travel - still, mile, method, mile * 3, 1_000 + day, 0);
        })],
    };

    private static TrafficReading Now(int travel, int still, double miles) =>
        new(travel, still, travel - still, miles, TrafficMethod.Dense, 20, 1, 0);

    [Fact]
    public void AppleTimeNowPlusTheMedianRunsOverhead()
    {
        RunArrival[] trainers = [Past(1, 300), Past(2, 420), Past(3, 600)];

        Assert.Equal(1000 + 420, TrafficEstimator.AppleOverhead(Now(1000, 800, 5), trainers));
    }

    [Fact]
    public void NoOverheadFromFewerThanThreeRuns() =>
        Assert.Null(TrafficEstimator.AppleOverhead(Now(1000, 800, 5), [Past(1, 300), Past(2, 420)]));

    [Fact]
    public void AnswersMadeTheOldWayTeachNothing() =>
        Assert.Null(TrafficEstimator.AppleOverhead(
            Now(1000, 800, 5), [Past(1, 300, method: TrafficMethod.Unknown), Past(2, 420), Past(3, 600)]));

    [Fact]
    public void ASubstituteTeachesNothing() =>
        Assert.Null(TrafficEstimator.AppleOverhead(
            Now(1000, 800, 5), [Past(1, 300) with { Substitute = true }, Past(2, 420), Past(3, 600)]));

    [Fact]
    public void OnlyRoutesOfAboutTheSameLengthAreCompared()
    {
        // 30 miles is outside every past run's samples.
        Assert.Null(TrafficEstimator.AppleOverhead(Now(4000, 3000, 30), [Past(1, 300), Past(2, 420), Past(3, 600)]));
    }

    [Fact]
    public void ASampleAskedAlongTheReplayedRunIsLeftOut()
    {
        // Past(1)'s samples were all asked along run 1001's track.
        Assert.Null(TrafficEstimator.AppleOverhead(
            Now(1000, 800, 5), [Past(1, 300), Past(2, 420), Past(3, 600)], excludeRouteFrom: 1001));
    }

    [Fact]
    public void TooShortARouteIsNoAnswer() =>
        Assert.Null(TrafficEstimator.AppleOverhead(Now(50, 40, 0.2), [Past(1, 300), Past(2, 420), Past(3, 600)]));

    [Fact]
    public void TheSurpriseIsTodaysExtraDrivingOverTheUsual()
    {
        // Each past run had 600 s left at the matched point: its 5-mile sample
        // (travel 600, overhead 0) sits right there, roads 1.2x empty.
        (RunArrival, int)[] matched = [(Past(1, 0), 600), (Past(2, 0), 600), (Past(3, 0), 600)];

        (double raw, double ratio) = TrafficEstimator.SurpriseRaw(Now(900, 500, 5), matched)!.Value;

        Assert.Equal(500 * (1.8 - 1.2), raw, 6);
        Assert.Equal(1.5, ratio, 6);
    }

    [Fact]
    public void NoSurpriseWithoutAnAnswerNearTheMatchedPoint() =>
        Assert.Null(TrafficEstimator.SurpriseRaw(
            Now(900, 500, 5), [(Past(1, 0), 5000), (Past(2, 0), 5000), (Past(3, 0), 5000)]));

    [Fact]
    public void ALaterSurpriseNeedsTwoAnswersInARowAndOnlyHalfIsBelieved()
    {
        Assert.Equal(0, TrafficEstimator.Surprise((300, 1.5), null));
        Assert.Equal(0, TrafficEstimator.Surprise((300, 1.5), (100, 1.5)));
        Assert.Equal(150, TrafficEstimator.Surprise((300, 1.5), (250, 1.4)));
        Assert.Equal(300, TrafficEstimator.Surprise((900, 2.0), (900, 2.0)));
    }

    [Fact]
    public void ALaterSurpriseNeedsTheRoadsClearlySlower() =>
        Assert.Equal(0, TrafficEstimator.Surprise((300, 1.1), (300, 1.1)));

    [Fact]
    public void AnEarlierSurpriseIsTakenAtOnceUpToTwoMinutes()
    {
        Assert.Equal(0, TrafficEstimator.Surprise((-40, 0.9), null));
        Assert.Equal(-90, TrafficEstimator.Surprise((-90, 0.8), null));
        Assert.Equal(-120, TrafficEstimator.Surprise((-400, 0.6), null));
    }

    [Fact]
    public void FarFromTheRouteMatchIsImplausible()
    {
        Assert.False(TrafficEstimator.Implausible(1300, 1200));
        Assert.True(TrafficEstimator.Implausible(1700, 1200));
        Assert.False(TrafficEstimator.Implausible(4000, 3400));
        Assert.True(TrafficEstimator.Implausible(4500, 3400));
    }
}
