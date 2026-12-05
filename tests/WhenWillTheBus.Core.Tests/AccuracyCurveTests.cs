// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Model;
using WhenWillTheBus.Core.Prediction;
using WhenWillTheBus.Core.Storage;

namespace WhenWillTheBus.Core.Tests;

/// <summary>How close the estimate was, minute by minute, down to the arrival.</summary>
public sealed class AccuracyCurveTests
{
    private static readonly DateTimeOffset Arrival = new(2026, 11, 16, 22, 20, 0, TimeSpan.Zero);

    [Fact]
    public void EachMinuteTakesTheEstimateStandingThenAndTheCurveEndsAtTheArrival()
    {
        // Published 10 min out saying 3 min late, 4 min out saying 1 min late,
        // and 20 s before the bus came saying 10 s early.
        List<(DateTimeOffset, DateTimeOffset)> log =
        [
            (Arrival.AddMinutes(-10), Arrival.AddMinutes(3)),
            (Arrival.AddMinutes(-4), Arrival.AddMinutes(1)),
            (Arrival.AddSeconds(-20), Arrival.AddSeconds(-10)),
            (Arrival.AddMinutes(1), Arrival.AddMinutes(9)),
        ];

        IReadOnlyList<AccuracyPoint> points = PredictionEngine.Accuracy(log, Arrival);

        Assert.Equal(11, points.Count);
        Assert.Equal(new AccuracyPoint(10, 180), points[0]);
        Assert.Equal(new AccuracyPoint(5, 180), points[5]);
        Assert.Equal(new AccuracyPoint(4, 60), points[6]);
        Assert.Equal(new AccuracyPoint(1, 60), points[9]);
        Assert.Equal(new AccuracyPoint(0, -10), points[^1]);
    }

    [Fact]
    public void NothingPublishedIsNoCurve() => Assert.Empty(PredictionEngine.Accuracy([], Arrival));

    [Fact]
    public void RowsRunFromFurthestOutToZero()
    {
        RunArrival Afternoon(params int[] errors) => new()
        {
            Run = Run.Pm,
            Arrival = Arrival,
            ClosestMiles = 0.05,
            Accuracy = [.. errors.Select((error, index) => new AccuracyPoint(errors.Length - 1 - index, error))],
        };

        IReadOnlyList<AccuracyRow> rows = AccuracyCurve.Build(
        [
            Afternoon(600, 120, 0),
            Afternoon(-300, 60, 30),
            Afternoon(240, -60, -30),
            Afternoon(9999, 9999) with { Substitute = true },
        ]);

        Assert.Equal([2, 1, 0], rows.Select(row => row.MinutesOut));
        Assert.Equal(new AccuracyRow(2, 3, 300, -300, 240, 600), rows[0]);
        Assert.Equal(new AccuracyRow(0, 3, 30, -30, 0, 30), rows[^1]);
    }

    [Fact]
    public void AMinuteOnlyOneRunReachedIsLeftOut()
    {
        RunArrival far = new()
        {
            Run = Run.Am, Arrival = Arrival, ClosestMiles = 0.05,
            Accuracy = [new AccuracyPoint(30, 600), new AccuracyPoint(0, 0)],
        };
        RunArrival near = far with { Accuracy = [new AccuracyPoint(0, 20)] };

        Assert.Equal([0], AccuracyCurve.Build([far, near]).Select(row => row.MinutesOut));
    }

    [Fact]
    public void TheCurveSurvivesTheStoreAndTheExport()
    {
        RunArrival run = EngineFixtures.PastMorning(EngineFixtures.LocalAt(2026, 11, 16, 8, 0)) with
        {
            Accuracy = [new AccuracyPoint(2, 95), new AccuracyPoint(1, -12), new AccuracyPoint(0, 0)],
        };

        string stored = HistoryStore.Serialise([new StoredRider { ChildId = 7, Arrivals = [run] }]);
        Assert.Equal(run.Accuracy, Assert.Single(Assert.Single(HistoryStore.Deserialise(stored)).Arrivals).Accuracy);

        Assert.Contains("\"accuracy\":[[2,95],[1,-12],[0,0]]", HistoryExport.ToBundle([(7, [run])]), StringComparison.Ordinal);
    }
}
