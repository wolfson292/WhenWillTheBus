// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using Microsoft.Extensions.Options;
using WhenWillTheBus.Core;
using WhenWillTheBus.Core.Model;
using WhenWillTheBus.Core.Prediction;

namespace WhenWillTheBus.Server.Travel;

/// <summary>
/// Asks Apple Maps, once a minute while a run is watched, how long the rest of
/// the bus's usual route would take in today's traffic, and keeps the answer
/// with the run. Records only: nothing reads it yet.
/// </summary>
/// <remarks>
/// On 10 Nov a backtest found that the bus's own pace over the last few
/// minutes does not improve the estimate -- it is mostly stops for other
/// children -- and that ordinary traffic is already in the past journeys the
/// estimate is built from. What history cannot know is the unusual day: a
/// crash or a closure on the route. Whether a traffic service sees those in
/// time to help can only be judged against runs where its answer was recorded,
/// so it is recorded first and scored with tools/Backtest before anything
/// trusts it.
///
/// Apple's ETA takes no route to follow, and left to itself it sends a car the
/// fastest way while a school bus goes round the estate. So the route ahead
/// (<see cref="PredictionEngine.RouteAhead"/>) is cut into short legs and each
/// is asked about on its own: between two points a third of a mile apart on
/// the bus's road, the fastest way IS the bus's road. What it still leaves
/// out is the time standing at stops.
/// </remarks>
public sealed class TrafficRecorder(
    AppleMaps apple,
    PredictionEngine engine,
    LocalClock clock,
    IOptions<TravelOptions> options,
    ILogger<TrafficRecorder> logger)
{
    private DateOnly _day;
    private int _callsToday;

    /// <summary>Ask about this rider's run if it is time to, and keep the answer.</summary>
    public async Task RecordAsync(Student student, DateTimeOffset now, CancellationToken token)
    {
        if (!apple.Configured
            || engine.RouteAhead(student, now) is not (Run run, IReadOnlyList<GeoPoint> route, DateTimeOffset routeFrom, int routeLeft))
        {
            return;
        }

        if (engine.TrafficAskedAt(student.ChildId, run, now) is DateTimeOffset last
            && now - last < Tuning.TrafficEvery - TimeSpan.FromSeconds(5))
        {
            return;
        }

        IReadOnlyList<(GeoPoint From, GeoPoint To)> legs = Legs(route, LegCount(route));
        DateOnly today = clock.DateOf(now);
        if (today != _day)
        {
            _day = today;
            _callsToday = 0;
        }

        if (legs.Count == 0 || _callsToday + legs.Count > options.Value.TrafficDailyLimit)
        {
            return;
        }

        _callsToday += legs.Count;

        try
        {
            // A few at a time: sixty in a row would hold the poll up for
            // longer than a poll lasts.
            using SemaphoreSlim gate = new(Concurrency);
            AppleEta?[] answers = await Task.WhenAll(legs.Select(async leg =>
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    return await apple.EtaAsync(leg.From, leg.To, token).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(false);

            // All or nothing: a sum missing a leg is a shorter route, not a reading.
            if (answers.Any(answer => answer is null))
            {
                return;
            }

            int travel = answers.Sum(answer => answer!.Value.TravelSeconds);
            int still = answers.Sum(answer => answer!.Value.StaticSeconds);
            double miles = answers.Sum(answer => answer!.Value.Miles);

            engine.RecordTraffic(
                student.ChildId,
                run,
                now,
                new TrafficReading(
                    travel,
                    still,
                    Math.Max(0, travel - still),
                    miles,
                    TrafficMethod.Dense,
                    legs.Count,
                    routeFrom.ToUnixTimeSeconds(),
                    routeLeft));
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException
            or InvalidOperationException or KeyNotFoundException or IOException or System.Security.Cryptography.CryptographicException)
        {
            // A recording that misses a minute costs nothing; a poll held up by
            // it could cost a Lock Screen update.
            logger.LogWarning("Traffic not recorded: {Message}", error.Message);
        }
    }

    /// <summary>How many Apple calls run at once for one reading.</summary>
    private const int Concurrency = 8;

    /// <summary>
    /// How many legs a route is cut into: one every
    /// <see cref="Tuning.TrafficLegMiles"/>, at most <see cref="Tuning.TrafficLegLimit"/>.
    /// </summary>
    public static int LegCount(IReadOnlyList<GeoPoint> route)
    {
        double length = 0;
        for (int index = 1; index < route.Count; index++)
        {
            length += Geo.DistanceMiles(
                route[index - 1].Latitude, route[index - 1].Longitude, route[index].Latitude, route[index].Longitude);
        }

        return Math.Clamp((int)Math.Ceiling(length / Tuning.TrafficLegMiles), 1, Tuning.TrafficLegLimit);
    }

    /// <summary>
    /// Cut a route into at most <paramref name="count"/> legs of about equal
    /// length, each running from one of its points to a later one, the first
    /// starting at the bus and the last ending at the stop.
    /// </summary>
    public static IReadOnlyList<(GeoPoint From, GeoPoint To)> Legs(IReadOnlyList<GeoPoint> route, int count)
    {
        if (route.Count < 2 || count < 1)
        {
            return [];
        }

        double[] along = new double[route.Count];
        for (int index = 1; index < route.Count; index++)
        {
            along[index] = along[index - 1] + Geo.DistanceMiles(
                route[index - 1].Latitude, route[index - 1].Longitude, route[index].Latitude, route[index].Longitude);
        }

        // Each break is the first point at or past an equal share of the length.
        List<int> breaks = [0];
        for (int leg = 1; leg < count; leg++)
        {
            double target = along[^1] * leg / count;
            int at = Array.FindIndex(along, distance => distance >= target);
            if (at > breaks[^1] && at < route.Count - 1)
            {
                breaks.Add(at);
            }
        }

        breaks.Add(route.Count - 1);
        return breaks.Zip(breaks.Skip(1), (from, to) => (route[from], route[to])).ToList();
    }
}
