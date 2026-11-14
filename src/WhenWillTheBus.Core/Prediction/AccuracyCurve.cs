// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Model;

namespace WhenWillTheBus.Core.Prediction;

/// <summary>
/// How close the estimate has been at each minute before the bus came, over
/// past runs of one kind: one row a minute, ending at the arrival.
/// </summary>
/// <param name="MinutesOut">Minutes before the real arrival.</param>
/// <param name="Runs">Runs that had an estimate standing then.</param>
/// <param name="TypicalSeconds">Median distance from the real arrival, either way.</param>
/// <param name="LowSeconds">10th percentile of the signed error: the earliest it usually said.</param>
/// <param name="MidSeconds">Median signed error. Positive means it said later than the bus came.</param>
/// <param name="HighSeconds">90th percentile of the signed error: the latest it usually said.</param>
public readonly record struct AccuracyRow(
    int MinutesOut, int Runs, int TypicalSeconds, int LowSeconds, int MidSeconds, int HighSeconds);

/// <summary>Builds the rows behind the accuracy graph on the phone and the worker's page.</summary>
public static class AccuracyCurve
{
    /// <summary>A minute is drawn only where at least this many runs had an estimate then.</summary>
    public const int MinRuns = 2;

    /// <summary>
    /// ...and at least this share of the runs the curve is drawn from, so its
    /// far end is not two or three odd days: a morning parked forty minutes
    /// out drew a line thirty minutes wrong where nobody else was watched.
    /// </summary>
    public const double MinShare = 0.3;

    /// <summary>
    /// One row per minute from the furthest out that enough runs reach down to
    /// 0, oldest minute first. Substitute buses are left out: their time is
    /// their own and the estimate is not expected to know it.
    /// </summary>
    public static IReadOnlyList<AccuracyRow> Build(IEnumerable<RunArrival> arrivals)
    {
        Dictionary<int, List<int>> byMinute = [];
        foreach (RunArrival arrival in arrivals.Where(arrival => !arrival.Substitute))
        {
            foreach (AccuracyPoint point in arrival.Accuracy)
            {
                if (!byMinute.TryGetValue(point.MinutesOut, out List<int>? errors))
                {
                    byMinute[point.MinutesOut] = errors = [];
                }

                errors.Add(point.ErrorSeconds);
            }
        }

        int most = byMinute.Count == 0 ? 0 : byMinute.Values.Max(errors => errors.Count);
        int needed = Math.Max(MinRuns, (int)Math.Ceiling(MinShare * most));
        List<AccuracyRow> rows = [];
        foreach ((int minutes, List<int> errors) in byMinute.OrderByDescending(pair => pair.Key))
        {
            if (errors.Count < needed)
            {
                continue;
            }

            errors.Sort();
            List<int> distance = [.. errors.Select(Math.Abs).Order()];
            rows.Add(new AccuracyRow(
                minutes,
                errors.Count,
                Percentile(distance, 50),
                Percentile(errors, 10),
                Percentile(errors, 50),
                Percentile(errors, 90)));
        }

        return rows;
    }

    /// <summary>Nearest-rank percentile of an already sorted list.</summary>
    private static int Percentile(List<int> sorted, int percent) =>
        sorted[Math.Clamp((int)Math.Round(percent / 100.0 * (sorted.Count - 1)), 0, sorted.Count - 1)];
}
