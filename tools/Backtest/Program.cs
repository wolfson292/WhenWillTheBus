// SPDX-License-Identifier: GPL-3.0-or-later

// Replays recorded runs through the real route matcher and scores how far the
// estimate was out at fixed horizons before the bus actually came, with and
// without an endogenous "pace ratio" for today's traffic.
//
// Usage:
//   dotnet run --project tools/Backtest -- <copy of history.json> [--earlier] [--traffic]
//
// --traffic scores the two Apple Maps estimates in TrafficEstimator instead
// of the pace ratio, at each recorded traffic answer. --earlier is the
// verdict there, since it is what the live worker would have known. Neither
// is wired into the live estimate until, five minutes out over at least 15
// runs of each kind, it beats the route match by 0.2 min typical, adds no
// late misses, keeps p90 within 0.1 min and bias within 0.3, and wins on at
// least 60% of runs -- without losing more than 0.2 min at 10 and 15 minutes.
//
// Each run is judged against the OTHER runs of the same kind (morning or
// afternoon), never against itself: the reference implementation shipped a
// backtest that scored each journey against a history containing that same
// journey, and every answer was right by construction. With --earlier, only
// runs from before it count, so no run is judged with knowledge of later days.
//
// The history file holds a child's real route. Read it from a local copy and
// keep it out of the repository (.gitignore already refuses *history*.json).
//
// Result on 10 Nov 2026, 52 runs: the pace ratio did not beat the plain route
// estimate at any horizon, and the versions that can push an estimate LATER
// roughly tripled the too-late misses five minutes out. See the README.
using WhenWillTheBus.Core.Model;
using WhenWillTheBus.Core.Prediction;
using WhenWillTheBus.Core.Storage;

if (args.Length == 0 || !File.Exists(args[0]))
{
    Console.Error.WriteLine("usage: Backtest <copy of history.json> [--earlier]");
    return 1;
}

bool earlierOnly = args.Contains("--earlier");
bool trafficMode = args.Contains("--traffic");
List<RunArrival> all = HistoryStore.Deserialise(File.ReadAllText(args[0]))
    .SelectMany(rider => rider.Arrivals)
    .Where(run => !run.Substitute && run.Track.Count > 1)
    .OrderBy(run => run.Arrival)
    .ToList();

if (trafficMode)
{
    return Traffic(all, earlierOnly);
}

// Seconds before the real arrival at which the estimate is scored. Five
// minutes is when a parent decides whether to walk out of the door.
int[] horizons = [900, 600, 300, 180];

// How far back today's pace is measured. The handoff asked for 5-10 minutes,
// with a robust comparison rather than two thirty-second endpoints.
double[] windows = [300, 420, 600];

const double Fastest = 0.85;
const double Slowest = 1.25;

// Each variant turns the plain estimate (seconds left) and today's pace ratio
// into a new estimate. "Add" adjusts only the first N seconds of what is left,
// the horizon-additive form; "fast-only" lets the ratio bring an estimate
// EARLIER but never later, since late is what leaves a child on the kerb.
List<(string Name, Func<int, double?, int> Apply)> variants =
[
    ("baseline", (left, _) => left),
    ("both ways, mult", (left, ratio) => ratio is double r ? (int)(left * Math.Clamp(r, Fastest, Slowest)) : left),
    ("both ways, add 5m", (left, ratio) => ratio is double r ? left + (int)((Math.Clamp(r, Fastest, Slowest) - 1) * Math.Min(left, 300)) : left),
    ("both ways, add 10m", (left, ratio) => ratio is double r ? left + (int)((Math.Clamp(r, Fastest, Slowest) - 1) * Math.Min(left, 600)) : left),
    ("fast-only, mult", (left, ratio) => ratio is double r && r < 1 ? (int)(left * Math.Max(r, Fastest)) : left),
    ("fast-only, add 10m", (left, ratio) => ratio is double r && r < 1 ? left + (int)((Math.Max(r, Fastest) - 1) * Math.Min(left, 600)) : left),
];

foreach (double window in windows)
{
    List<Dictionary<int, List<int>>> errors = variants
        .Select(_ => horizons.ToDictionary(horizon => horizon, _ => new List<int>()))
        .ToList();
    List<double> ratios = [];
    int replayed = 0;

    foreach (RunArrival today in all)
    {
        List<RunArrival> others = all
            .Where(other => other.Run == today.Run && other != today
                && (!earlierOnly || other.Arrival < today.Arrival))
            .ToList();
        if (others.Count < RouteMatcher.MinimumRouteSamples)
        {
            continue;
        }

        replayed++;
        IReadOnlyList<TrackPoint> track = today.Track;

        // One estimate per recorded fix, as the engine would have made it there.
        List<(int Truth, int? Left, double? Ratio)> estimates = [];
        for (int index = 1; index < track.Count; index++)
        {
            int? left = Remaining(others, track, index);
            double? ratio = left is null ? null : Pace(others, track, index, window);
            estimates.Add((track[index].SecondsBeforeArrival, left, ratio));
            if (ratio is double r)
            {
                ratios.Add(r);
            }
        }

        foreach (int horizon in horizons)
        {
            // The last estimate made at or before the horizon, within a minute of it.
            (int Truth, int? Left, double? Ratio) at = estimates
                .Where(estimate => estimate.Left is not null
                    && estimate.Truth >= horizon && estimate.Truth - horizon <= 60)
                .OrderBy(estimate => estimate.Truth)
                .FirstOrDefault();
            if (at.Left is not int plain)
            {
                continue;
            }

            for (int variant = 0; variant < variants.Count; variant++)
            {
                errors[variant][horizon].Add(variants[variant].Apply(plain, at.Ratio) - at.Truth);
            }
        }
    }

    Console.WriteLine();
    Console.WriteLine(
        $"=== pace over {window / 60:F0} min, {(earlierOnly ? "earlier runs only" : "every other run")}: "
        + $"{replayed} runs replayed; pace ratio p10/50/90 = "
        + $"{Percentile(ratios, 10):F2}/{Percentile(ratios, 50):F2}/{Percentile(ratios, 90):F2}");
    Console.WriteLine("    error in minutes; positive = estimate LATE; 'late' counts misses over 2 min late");
    Console.WriteLine($"{"variant",-20}" + string.Concat(horizons.Select(h => $"| {h / 60,2}m:  n  typ  p90 late  bias ")));

    for (int variant = 0; variant < variants.Count; variant++)
    {
        Console.Write($"{variants[variant].Name,-20}");
        foreach (int horizon in horizons)
        {
            List<int> found = errors[variant][horizon];
            if (found.Count == 0)
            {
                Console.Write("|      n/a".PadRight(33));
                continue;
            }

            double typical = found.Average(error => Math.Abs(error)) / 60;
            double p90 = Percentile(found.Select(error => (double)Math.Abs(error)).ToList(), 90) / 60;
            int late = found.Count(error => error > 120);
            double bias = found.Average() / 60;
            Console.Write($"| {found.Count,6} {typical,4:F1} {p90,4:F1} {late,4} {bias,5:+0.0;-0.0} ");
        }

        Console.WriteLine();
    }
}

return 0;

static double Percentile(List<double> values, int percent)
{
    if (values.Count == 0)
    {
        return double.NaN;
    }

    List<double> sorted = values.Order().ToList();
    return sorted[Math.Min(sorted.Count - 1, (int)Math.Round(percent / 100.0 * (sorted.Count - 1)))];
}

// The engine's route estimate from today's fix: the median of what each past
// journey still had to run from there, outliers rejected the same way.
static int? Remaining(List<RunArrival> others, IReadOnlyList<TrackPoint> track, int index)
{
    List<int> left = [.. LeftPerJourney(others, track, index).Values];
    if (left.Count < RouteMatcher.MinimumRouteSamples)
    {
        return null;
    }

    left.Sort();
    (IReadOnlyList<int> usual, _) = Statistics.RejectOutliers(left, Statistics.OutlierFloorMinutes * 60);
    return Statistics.Median(usual);
}

// What each past journey still had to run at today's fix, matched the way
// PredictionEngine.RouteArrival does: with a heading, and none without one.
static Dictionary<RunArrival, int> LeftPerJourney(List<RunArrival> others, IReadOnlyList<TrackPoint> track, int index)
{
    Dictionary<RunArrival, int> result = [];
    double? heading = Geo.HeadingOf([.. track.Take(index + 1).Select(point => point.Position)]);
    if (heading is null)
    {
        return result;
    }

    TrackPoint here = track[index];
    int elapsed = track[0].SecondsBeforeArrival - here.SecondsBeforeArrival;
    foreach (RunArrival past in others)
    {
        int? left = RouteMatcher.NearestRemaining(
            past.Track, here.Latitude, here.Longitude, elapsed, RouteMatcher.MatchRadiusMiles, heading);
        if (left is not null)
        {
            result[past] = left.Value;
        }
    }

    return result;
}

// Today's time over the last `window` seconds against each past journey's time
// over the same stretch: per journey first, then the median across journeys,
// never a difference of the aggregates.
static double? Pace(List<RunArrival> others, IReadOnlyList<TrackPoint> track, int index, double window)
{
    int now = track[index].SecondsBeforeArrival;
    int then = -1;
    for (int earlier = index - 1; earlier >= 0; earlier--)
    {
        if (track[earlier].SecondsBeforeArrival - now >= window)
        {
            then = earlier;
            break;
        }
    }

    if (then < 1)
    {
        return null;
    }

    double actual = track[then].SecondsBeforeArrival - now;
    Dictionary<RunArrival, int> leftNow = LeftPerJourney(others, track, index);
    Dictionary<RunArrival, int> leftThen = LeftPerJourney(others, track, then);

    List<double> perJourney = [];
    foreach ((RunArrival past, int left) in leftNow)
    {
        // A journey that hardly moved over this stretch has no pace to compare.
        if (leftThen.TryGetValue(past, out int earlierLeft) && earlierLeft - left >= 60)
        {
            perJourney.Add(actual / (earlierLeft - left));
        }
    }

    return perJourney.Count < RouteMatcher.MinimumRouteSamples ? null : Percentile(perJourney, 50);
}


// Replays each recorded traffic answer as the worker would have used it, and
// scores the route match alone, Apple + overhead, and route match + surprise.
static int Traffic(List<RunArrival> all, bool earlierOnly)
{
    int[] horizons = [2700, 1800, 900, 600, 300, 180];
    string[] names = ["baseline", "apple + overhead", "apple + overhead >15m", "route + surprise"];
    List<Dictionary<int, List<(RunArrival Run, int Error)>>> errors = names
        .Select(_ => horizons.ToDictionary(horizon => horizon, _ => new List<(RunArrival, int)>()))
        .ToList();
    int[] answered = new int[names.Length];
    int replayed = 0, asked = 0;

    foreach (RunArrival today in all.Where(TrafficEstimator.Trains))
    {
        long todayFrom = today.Arrival.ToUnixTimeSeconds();
        List<RunArrival> others = all
            .Where(other => other.Run == today.Run && other != today
                && (!earlierOnly || other.Arrival < today.Arrival))
            .ToList();

        // Leave-one-out: a past answer asked along TODAY's track already knows how today went.
        List<RunArrival> trainers = others
            .Select(other => other with { Traffic = [.. other.Traffic.Where(sample => sample.RouteFrom != todayFrom)] })
            .ToList();
        Dictionary<RunArrival, RunArrival> trainerOf = others.Zip(trainers).ToDictionary(pair => pair.First, pair => pair.Second);
        if (others.Count < RouteMatcher.MinimumRouteSamples)
        {
            continue;
        }

        replayed++;
        IReadOnlyList<TrackPoint> track = today.Track;
        (double Raw, double Ratio)? previous = null;
        List<(int Truth, int?[] Left)> estimates = [];

        foreach (TrafficSample sample in TrafficEstimator.Comparable(today).OrderByDescending(sample => sample.SecondsBeforeArrival))
        {
            // The fix the worker had when it asked: the last one at or before the ask, within 30 s.
            int index = -1;
            for (int at = 0; at < track.Count; at++)
            {
                if (track[at].SecondsBeforeArrival >= sample.SecondsBeforeArrival)
                {
                    index = at;
                }
            }

            if (index < 1 || track[index].SecondsBeforeArrival - sample.SecondsBeforeArrival > 30)
            {
                continue;
            }

            asked++;
            int sinceFix = track[index].SecondsBeforeArrival - sample.SecondsBeforeArrival;
            int? plain = Remaining(others, track, index) is int fromFix ? fromFix - sinceFix : null;
            TrafficReading reading = new(
                sample.TravelSeconds, sample.NoTrafficSeconds, sample.DelaySeconds, sample.Miles,
                sample.Method, sample.Legs, sample.RouteFrom, sample.RouteLeft);

            int? apple = TrafficEstimator.AppleOverhead(reading, trainers);
            if (apple is int a && plain is int p && TrafficEstimator.Implausible(a, p))
            {
                apple = null;
            }

            (double Raw, double Ratio)? surprise = TrafficEstimator.SurpriseRaw(
                reading, LeftPerJourney(others, track, index).Select(pair => (trainerOf[pair.Key], pair.Value)));
            int adjust = TrafficEstimator.Surprise(surprise, previous);
            previous = surprise;

            if (plain is int basis)
            {
                answered[1] += apple is null ? 0 : 1;
                answered[2] += apple is not null && basis > 900 ? 1 : 0;
                answered[3] += adjust != 0 ? 1 : 0;
            }

            estimates.Add((sample.SecondsBeforeArrival,
            [
                plain,
                apple ?? plain,
                apple is int long_ && plain > 900 ? long_ : plain,
                plain + adjust,
            ]));
        }

        foreach (int horizon in horizons)
        {
            (int Truth, int?[] Left) at = estimates
                .Where(estimate => estimate.Left[0] is not null
                    && estimate.Truth >= horizon && estimate.Truth - horizon <= 60)
                .OrderBy(estimate => estimate.Truth)
                .FirstOrDefault();
            if (at.Left is null)
            {
                continue;
            }

            for (int variant = 0; variant < names.Length; variant++)
            {
                errors[variant][horizon].Add((today, at.Left[variant]!.Value - at.Truth));
            }
        }
    }

    Console.WriteLine(
        $"=== Apple Maps traffic, {(earlierOnly ? "earlier runs only" : "every other run")}: "
        + $"{replayed} runs, {asked} answers replayed");
    Console.WriteLine("    error in minutes; positive = estimate LATE; 'late' counts misses over 2 min late;");
    Console.WriteLine("    'won' = share of runs a variant beat the baseline at that horizon; 'used' = answers it changed");
    Console.WriteLine($"{"variant",-22}{"used",6} " + string.Concat(horizons.Select(h => $"| {h / 60,2}m:  n  typ  p90 late  bias  won ")));
    for (int variant = 0; variant < names.Length; variant++)
    {
        Console.Write($"{names[variant],-22}{answered[variant],6} ");
        foreach (int horizon in horizons)
        {
            List<(RunArrival Run, int Error)> found = errors[variant][horizon];
            if (found.Count == 0)
            {
                Console.Write("|        n/a".PadRight(39));
                continue;
            }

            List<int> values = [.. found.Select(item => item.Error)];
            double typical = values.Average(error => Math.Abs(error)) / 60;
            double p90 = Percentile([.. values.Select(error => (double)Math.Abs(error))], 90) / 60;
            int late = values.Count(error => error > 120);
            double bias = Math.Round(values.Average() / 60, 1) + 0.0; // never "-0.0"
            Dictionary<RunArrival, int> baseline = errors[0][horizon].ToDictionary(item => item.Run, item => item.Error);
            double won = found.Count(item => Math.Abs(item.Error) < Math.Abs(baseline[item.Run])) / (double)found.Count;
            Console.Write($"| {found.Count,6} {typical,4:F1} {p90,4:F1} {late,4} {bias,5:+0.0;-0.0} {won,4:P0} ");
        }

        Console.WriteLine();
    }

    return 0;
}
