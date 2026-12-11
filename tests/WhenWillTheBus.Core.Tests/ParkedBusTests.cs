// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Model;
using WhenWillTheBus.Core.Notifications;
using WhenWillTheBus.Core.Prediction;

namespace WhenWillTheBus.Core.Tests;

/// <summary>
/// The mornings of 2-4 Nov. The bus began reporting forty minutes early, drove
/// out to a spot 2.6 miles from the stop and waited there until about 07:43.
/// Every past journey had passed that spot moving, so the route match read it
/// as a few minutes out for as long as it stood there, and the five-minute
/// alert went out at 07:19 and 07:23 for buses that came at 07:54 and 08:00.
/// </summary>
public sealed class ParkedBusTests
{
    private static readonly Student Rider = EngineFixtures.MorningOnly;

    /// <summary>Two past mornings, at 08:00 and 08:02: the usual time is 08:01.</summary>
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

    private static DateTimeOffset At(int hour, int minute) => EngineFixtures.LocalAt(2026, 9, 17, hour, minute);

    /// <summary>Drive in to the spot fifteen minutes out, then stand there until <paramref name="until"/>.</summary>
    private static void ParkFifteenMinutesOut(PredictionEngine engine, DateTimeOffset from, DateTimeOffset until)
    {
        EngineFixtures.SeenMoving(engine, 900, 2.6, from);
        for (DateTimeOffset now = from.AddSeconds(30); now <= until; now = now.AddSeconds(30))
        {
            engine.Observe(Rider, EngineFixtures.Reading(EngineFixtures.WhereItWasWith(900), 2.6), now);
        }
    }

    [Fact]
    public void ABusThatHasJustArrived_IsNotYetParked()
    {
        PredictionEngine engine = Engine();
        ParkFifteenMinutesOut(engine, At(7, 34), At(7, 35));

        ArrivalPrediction? prediction = engine.PredictNextArrival(Rider, At(7, 35));

        Assert.NotNull(prediction);
        Assert.False(prediction.Parked);
        Assert.Equal(PredictionBasis.Route, prediction.Basis);
    }

    /// <summary>
    /// Standing still is not counting down. It waits at the clock's time: in
    /// the morning the earliest of the recent runs (Tuning.MorningClockReadsEarliest).
    /// </summary>
    [Fact]
    public void AParkedBus_HoldsTheUsualTime()
    {
        PredictionEngine engine = Engine();
        ParkFifteenMinutesOut(engine, At(7, 34), At(7, 40));

        ArrivalPrediction? prediction = engine.PredictNextArrival(Rider, At(7, 40));

        Assert.NotNull(prediction);
        Assert.True(prediction.Parked);
        Assert.Equal(At(7, 34), prediction.ParkedSince);
        Assert.Equal(2.6, prediction.ParkedMiles);
        Assert.Equal(PredictionBasis.Historical, prediction.Basis);
        Assert.Equal(At(8, 0), prediction.Arrival);
    }

    /// <summary>
    /// Still parked when even setting off now would be late: the honest time is
    /// the route from where it stands, not the usual time it can no longer make.
    /// </summary>
    [Fact]
    public void AParkedBusPastItsTime_IsDueTheRouteFromWhereItStands()
    {
        PredictionEngine engine = Engine();
        ParkFifteenMinutesOut(engine, At(7, 34), At(7, 55));

        ArrivalPrediction? prediction = engine.PredictNextArrival(Rider, At(7, 55));

        Assert.NotNull(prediction);
        Assert.True(prediction.Parked);
        Assert.Equal(PredictionBasis.Route, prediction.Basis);
        Assert.InRange(prediction.Arrival, At(8, 9), At(8, 11));
    }

    [Fact]
    public void OnceItPullsAway_ItIsOnItsWayAgain()
    {
        PredictionEngine engine = Engine();
        ParkFifteenMinutesOut(engine, At(7, 34), At(7, 43));

        DateTimeOffset off = At(7, 43).AddSeconds(30);
        engine.Observe(Rider, EngineFixtures.Reading(EngineFixtures.WhereItWasWith(870), 2.4), off);
        ArrivalPrediction? prediction = engine.PredictNextArrival(Rider, off);

        Assert.NotNull(prediction);
        Assert.False(prediction.Parked);
        Assert.True(prediction.Closing);
        Assert.Equal(PredictionBasis.Route, prediction.Basis);
        Assert.InRange(prediction.Arrival, off.AddMinutes(14), off.AddMinutes(15));
    }

    /// <summary>Standing still near the stop is a bus working, not parked.</summary>
    [Fact]
    public void StandingStillNearTheStop_IsNotParked()
    {
        PredictionEngine engine = Engine();
        EngineFixtures.SeenMoving(engine, 120, 0.6, At(7, 50));
        for (DateTimeOffset now = At(7, 50).AddSeconds(30); now <= At(7, 55); now = now.AddSeconds(30))
        {
            engine.Observe(Rider, EngineFixtures.Reading(EngineFixtures.WhereItWasWith(120), 0.6), now);
        }

        ArrivalPrediction? prediction = engine.PredictNextArrival(Rider, At(7, 55));

        Assert.NotNull(prediction);
        Assert.False(prediction.Parked);
    }

    /// <summary>
    /// 3 Nov, 07:19: the first fix of the morning, on the final approach road
    /// and heading away. With no heading it matched the final approach.
    /// </summary>
    [Fact]
    public void TheFirstFix_DoesNotCarryARouteEstimate()
    {
        PredictionEngine engine = Engine();
        engine.Observe(Rider, EngineFixtures.Reading(EngineFixtures.WhereItWasWith(120), 0.6), At(7, 35));

        ArrivalPrediction? prediction = engine.PredictNextArrival(Rider, At(7, 35));

        Assert.NotNull(prediction);
        Assert.NotEqual(PredictionBasis.Route, prediction.Basis);
    }

    // --------------------------------------------------------------- alerts

    private static Journey Approaching(DateTimeOffset target) =>
        new() { Stage = JourneyStage.ToStop, Target = target, JourneyId = "20260917-am" };

    private static ArrivalPrediction Estimate(
        PredictionBasis basis, DateTimeOffset arrival, bool closing = true, DateTimeOffset? parkedSince = null) => new()
        {
            Run = Run.Am,
            Arrival = arrival,
            Source = PredictionSource.Learned,
            Basis = basis,
            Closing = closing,
            ParkedSince = parkedSince,
            ParkedMiles = parkedSince is null ? null : 2.6,
        };

    /// <summary>Parked inside the departure ring, due "now" by the clock: still nothing to say.</summary>
    [Fact]
    public void AParkedBus_SendsNeitherAlert()
    {
        ArrivalPrediction parked = Estimate(PredictionBasis.Historical, At(8, 1), parkedSince: At(7, 30));

        RunAlert due = RunAlerts.Due(Approaching(At(8, 1)), 2.6, At(7, 58), RunAlert.None, parked);

        Assert.Equal(RunAlert.None, due);
    }

    /// <summary>Moving, inside the ring, but driving OUT to wait: not on its way.</summary>
    [Fact]
    public void ABusDrivingAway_HasNotSetOff()
    {
        ArrivalPrediction away = Estimate(PredictionBasis.Route, At(7, 50), closing: false);

        RunAlert due = RunAlerts.Due(Approaching(At(7, 50)), 2.5, At(7, 24), RunAlert.None, away);

        Assert.Equal(RunAlert.None, due);
    }

    /// <summary>The usual time says nothing about whether the bus has moved.</summary>
    [Fact]
    public void TheUsualTime_DoesNotSayItHasSetOff()
    {
        ArrivalPrediction usual = Estimate(PredictionBasis.Historical, At(8, 1));

        RunAlert due = RunAlerts.Due(Approaching(At(8, 1)), 2.3, At(7, 20), RunAlert.None, usual);

        Assert.Equal(RunAlert.None, due);
    }

    [Fact]
    public void ABusComingIn_HasSetOff()
    {
        ArrivalPrediction coming = Estimate(PredictionBasis.Route, At(7, 54));

        RunAlert due = RunAlerts.Due(Approaching(At(7, 54)), 2.4, At(7, 44), RunAlert.None, coming);

        Assert.Equal(RunAlert.Started, due);
    }

    [Fact]
    public void ABusComingIn_FiveMinutesOut_GetsTheFiveMinuteAlert()
    {
        ArrivalPrediction coming = Estimate(PredictionBasis.Route, At(7, 54));

        RunAlert due = RunAlerts.Due(Approaching(At(7, 54)), 1.4, At(7, 49), RunAlert.Started, coming);

        Assert.Equal(RunAlert.FiveMinutes, due);
    }
}
