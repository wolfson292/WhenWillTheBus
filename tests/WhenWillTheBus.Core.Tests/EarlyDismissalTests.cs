// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Api;
using WhenWillTheBus.Core.Model;
using WhenWillTheBus.Core.Prediction;

namespace WhenWillTheBus.Core.Tests;

/// <summary>
/// An afternoon that starts hours early is followed from the boarding scan.
/// </summary>
/// <remarks>
/// 18 Dec 2026 is an early dismissal. The afternoon run was built round the
/// usual time of day, about 5:20 PM: a bus home by half past three would have
/// been "due at 5:20" all the way, its arrival outside the window and so never
/// an arrival, and the ride never ended or learned.
/// </remarks>
public sealed class EarlyDismissalTests
{
    private static DateTimeOffset At(int hour, int minute) => EngineFixtures.LocalAt(2026, 12, 18, hour, minute);

    /// <summary>Boarded at 2:02 PM where it is usually 4:15.</summary>
    private static Student Rider(bool home = false) => EngineFixtures.MorningOnly with
    {
        PmScheduled = new TimeOnly(17, 20),
        Scans = home
            ? [new ScanEvent(At(14, 2), "school", ScanKind.Pickup, null), new ScanEvent(At(15, 7), "stop", ScanKind.Dropoff, null)]
            : [new ScanEvent(At(14, 2), "school", ScanKind.Pickup, null)],
    };

    /// <summary>Five ordinary afternoons: aboard at 4:15, home at 5:20, a ride of 65 minutes.</summary>
    private static PredictionEngine WithUsualAfternoons()
    {
        PredictionEngine engine = new(EngineFixtures.Clock);
        engine.LoadHistory(
            EngineFixtures.ChildId,
            Enumerable.Range(11, 5).Select(day => new RunArrival
            {
                Run = Run.Pm,
                Arrival = EngineFixtures.LocalAt(2026, 12, day, 17, 20),
                Boarded = EngineFixtures.LocalAt(2026, 12, day, 16, 15),
                ClosestMiles = 0.1,
            }));

        return engine;
    }

    [Fact]
    public void TheBusIsWatchedFromTheBoarding()
    {
        Assert.True(WithUsualAfternoons().IsWatching(Rider(), Run.Pm, At(14, 10)));
    }

    /// <summary>The boarding plus the usual ride, not the usual time of day.</summary>
    [Fact]
    public void HomeIsDueAnHourAfterBoarding()
    {
        ArrivalPrediction? prediction = WithUsualAfternoons().PredictNextArrival(Rider(), At(14, 10));

        Assert.NotNull(prediction);
        Assert.Equal(Run.Pm, prediction.Run);
        Assert.Equal(At(15, 7), prediction.Arrival);
    }

    /// <summary>Before anybody has boarded there is only the usual time to go by.</summary>
    [Fact]
    public void BeforeBoardingItIsStillTheUsualTime()
    {
        Student waiting = Rider() with { Scans = [] };

        ArrivalPrediction? prediction = WithUsualAfternoons().PredictNextArrival(waiting, At(13, 0));

        Assert.NotNull(prediction);
        Assert.Equal(At(17, 20), prediction.Arrival);
    }

    [Fact]
    public void TheEarlyArrivalCountsAndIsLearned()
    {
        PredictionEngine engine = WithUsualAfternoons();
        Student rider = Rider();

        engine.FoldReading(rider, At(15, 0), 2.4);
        engine.FoldReading(rider, At(15, 6), 0.1);

        Assert.True(engine.AlreadyArrived(rider.ChildId, Run.Pm, new DateOnly(2026, 12, 18)));

        Student home = Rider(home: true);
        engine.PromotePending(new Dictionary<long, Student> { [home.ChildId] = home }, At(18, 0));

        RunArrival learned = engine.ArrivalsFor(rider.ChildId)[^1];
        Assert.Equal(At(15, 6), learned.Arrival);
    }

    /// <summary>Nothing to watch between the drop-off and the usual window two hours later.</summary>
    [Fact]
    public void WatchingStopsWithTheDropOff()
    {
        Assert.False(WithUsualAfternoons().IsWatching(Rider(home: true), Run.Pm, At(15, 30)));
    }

    /// <summary>One early afternoon is an odd day, and Monday's usual time is still 5:20.</summary>
    [Fact]
    public void TheUsualTimeIsNotDraggedEarly()
    {
        PredictionEngine engine = WithUsualAfternoons();
        engine.LoadHistory(
            EngineFixtures.ChildId,
            [new RunArrival { Run = Run.Pm, Arrival = At(15, 6), Boarded = At(14, 2), ClosestMiles = 0.1 }]);

        (TimeOnly? learned, _, _, int outliers) = engine.LearnedTime(EngineFixtures.ChildId, Run.Pm);

        Assert.Equal(new TimeOnly(17, 20), learned);
        Assert.Equal(1, outliers);
    }
}
