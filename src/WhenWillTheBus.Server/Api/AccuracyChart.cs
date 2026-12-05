// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text;
using WhenWillTheBus.Core.Model;
using WhenWillTheBus.Core.Prediction;

namespace WhenWillTheBus.Server.Api;

/// <summary>
/// The worker page's accuracy graph: how far off the estimate was at each
/// minute before the bus came, ending at the arrival. Inline SVG, so the page
/// stays one document with nothing fetched from anywhere.
/// </summary>
/// <remarks>
/// Over every run it draws the usual error and the band 8 runs in 10 fell in.
/// Given one day's run as well, it draws that run's own line over them, so a
/// bad day can be seen against what is normal.
/// </remarks>
public static class AccuracyChart
{
    private const int Width = 440, Height = 210;
    private const int Left = 64, Right = 14, Top = 14, Bottom = 30;

    /// <param name="arrivals">Every learned arrival of the rider; only <paramref name="run"/>'s are used.</param>
    /// <param name="day">One run to draw on its own over the others, or null for the overall picture.</param>
    /// <param name="arrivedAt">That run's arrival, as local time to show.</param>
    public static string Render(IReadOnlyList<RunArrival> arrivals, Run run, RunArrival? day = null, string? arrivedAt = null)
    {
        string title = run == Run.Am ? "Morning" : "Afternoon";
        IReadOnlyList<AccuracyRow> rows = AccuracyCurve.Build(arrivals.Where(arrival => arrival.Run == run));
        IReadOnlyList<AccuracyPoint> own = day?.Accuracy ?? [];

        if (day is not null && own.Count == 0)
        {
            return $"""
                <figure class="chart"><figcaption>{title}</figcaption>
                <p class="empty">{(day.Accuracy.Count == 0 && day.ErrorAtFiveMinutes is int five
                    ? $"Recorded before the minute-by-minute graph: five minutes out it was {Signed(five)}."
                    : "Nothing was recorded minute by minute for this run.")}</p>
                </figure>
                """;
        }

        if (day is null && rows.Count < 2)
        {
            return $"""
                <figure class="chart"><figcaption>{title}</figcaption>
                <p class="empty">Not enough runs yet. Recorded minute by minute from 16 Nov 2026; it needs two runs.</p>
                </figure>
                """;
        }

        int furthest = Math.Max(rows.Count > 0 ? rows[0].MinutesOut : 0, own.Count > 0 ? own.Max(point => point.MinutesOut) : 0);
        double widest = Math.Max(
            rows.Count > 0 ? rows.Max(row => Math.Max(Math.Abs(row.LowSeconds), Math.Abs(row.HighSeconds))) : 0,
            own.Count > 0 ? own.Max(point => Math.Abs(point.ErrorSeconds)) : 0);
        if (own.Count > 0)
        {
            widest = Math.Max(widest, Math.Max(Math.Abs(day!.ErrorAtFiveMinutes ?? 0), Math.Abs(day.ErrorAtArrival ?? 0)));
        }

        double reach = Math.Max(2, Math.Ceiling(widest / 60.0));
        int step = reach > 6 ? (int)Math.Ceiling(reach / 3) : reach > 3 ? 2 : 1;
        reach = Math.Ceiling(reach / step) * step;

        double X(int minutes) => Left + ((furthest - minutes) * (Width - Left - Right) / (double)Math.Max(1, furthest));
        double Y(int seconds) => Top + ((reach - (seconds / 60.0)) * (Height - Top - Bottom) / (2 * reach));
        string P(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

        string count = day is not null
            ? $"arrived {Escape(arrivedAt ?? day.Arrival.ToString("HH:mm", CultureInfo.InvariantCulture))}"
            : Runs(arrivals, run, rows);
        StringBuilder svg = new();
        svg.Append(CultureInfo.InvariantCulture, $"""
            <figure class="chart"><figcaption>{title} <span class="dim">· {count}</span></figcaption>
            <svg viewBox="0 0 {Width} {Height}" role="img" aria-label="{title} estimate error by minutes before arrival">
            """);

        // Counted out from zero, so "on time" is always a line of its own.
        for (int minute = -(int)reach; minute <= reach; minute += step)
        {
            double y = Y(minute * 60);
            string label = minute == 0 ? "on time" : minute > 0 ? $"{minute}m late" : $"{-minute}m early";
            svg.Append(CultureInfo.InvariantCulture,
                $"""<line class="{(minute == 0 ? "zero" : "grid")}" x1="{Left}" x2="{Width - Right}" y1="{P(y)}" y2="{P(y)}"/>""");
            svg.Append(CultureInfo.InvariantCulture,
                $"""<text class="axis" x="{Left - 6}" y="{P(y + 4)}" text-anchor="end">{label}</text>""");
        }

        int tick = furthest > 30 ? 10 : 5;
        for (int minute = 0; minute <= furthest; minute += tick)
        {
            svg.Append(CultureInfo.InvariantCulture,
                $"""<text class="axis" x="{P(X(minute))}" y="{Height - 10}" text-anchor="{(minute == 0 ? "end" : "middle")}">{(minute == 0 ? "arrived" : $"{minute}m")}</text>""");
        }

        // The band most runs fell in, then the middle of them -- faded behind a single day.
        string fade = day is null ? string.Empty : " behind";
        if (rows.Count >= 2)
        {
            string upper = string.Join(' ', rows.Select(row => $"{P(X(row.MinutesOut))},{P(Y(row.HighSeconds))}"));
            string lower = string.Join(' ', rows.Reverse().Select(row => $"{P(X(row.MinutesOut))},{P(Y(row.LowSeconds))}"));
            svg.Append(CultureInfo.InvariantCulture, $"""<polygon class="band{fade}" points="{upper} {lower}"/>""");
            svg.Append(CultureInfo.InvariantCulture,
                $"""<polyline class="mid{fade}" points="{string.Join(' ', rows.Select(row => $"{P(X(row.MinutesOut))},{P(Y(row.MidSeconds))}"))}"/>""");
        }

        if (own.Count > 0)
        {
            // What the phone actually showed, where it was recorded: the truth the line is checked against.
            foreach ((int minutes, int? error) in new[] { (5, day!.ErrorAtFiveMinutes), (0, day.ErrorAtArrival) })
            {
                if (error is int seen && Math.Abs(seen) <= reach * 60)
                {
                    svg.Append(CultureInfo.InvariantCulture,
                        $"""<circle class="rec" cx="{P(X(minutes))}" cy="{P(Y(seen))}" r="4"><title>Phone showed {Signed(seen)}</title></circle>""");
                }
            }

            svg.Append(CultureInfo.InvariantCulture,
                $"""<polyline class="day{(day!.AccuracyRebuilt ? " rebuilt" : string.Empty)}" points="{string.Join(' ', own.Select(point => $"{P(X(point.MinutesOut))},{P(Y(point.ErrorSeconds))}"))}"/>""");
        }

        svg.Append("</svg>");
        svg.Append(CultureInfo.InvariantCulture, $"""<p class="meta">{Summary(rows, day)} Late means the bus came before the estimate said.</p></figure>""");
        return svg.ToString();
    }

    private static string Summary(IReadOnlyList<AccuracyRow> rows, RunArrival? day)
    {
        AccuracyRow? usual = rows.Cast<AccuracyRow?>().FirstOrDefault(row => row!.Value.MinutesOut == 5);
        if (day is not null)
        {
            AccuracyPoint? five = day.Accuracy.Cast<AccuracyPoint?>().FirstOrDefault(point => point!.Value.MinutesOut == 5);
            string that = (day.ErrorAtFiveMinutes, five) switch
            {
                (int seen, AccuracyPoint line) when day.AccuracyRebuilt && Math.Abs(seen - line.ErrorSeconds) > 60 =>
                    $"Five minutes out the phone showed {Signed(seen)} (the rebuilt line says {Signed(line.ErrorSeconds)})",
                (int seen, _) => $"Five minutes out the phone showed {Signed(seen)}",
                (null, AccuracyPoint line) => $"Five minutes out it was {Signed(line.ErrorSeconds)}",
                _ => "It had no estimate five minutes out",
            };
            string against = usual is AccuracyRow normal
                ? $"; usually {(normal.TypicalSeconds / 60.0).ToString("F1", CultureInfo.InvariantCulture)} min off."
                : ".";
            string how = day.AccuracyRebuilt
                ? " Dashed: the estimate as it works now, replayed over this run's track with the runs before it -- not what the phone showed then."
                : string.Empty;
            string dots = day.ErrorAtFiveMinutes is not null || day.ErrorAtArrival is not null
                ? " Dots: what the phone actually showed."
                : string.Empty;
            return $"Bright line: this run. Faded: every run.{dots} {that}{against}{how}";
        }

        return usual is AccuracyRow row
            ? $"Line: the usual error. Five minutes out: typically {(row.TypicalSeconds / 60.0).ToString("F1", CultureInfo.InvariantCulture)} min off; "
              + $"8 runs in 10 between {Signed(row.LowSeconds)} and {Signed(row.HighSeconds)}."
            : "Line: the usual error. Shaded: where 8 runs in 10 fell.";
    }

    /// <summary>How many runs the band is drawn from, and how many of those were rebuilt.</summary>
    private static string Runs(IReadOnlyList<RunArrival> arrivals, Run run, IReadOnlyList<AccuracyRow> rows)
    {
        int rebuilt = arrivals.Count(arrival => arrival.Run == run && !arrival.Substitute
            && arrival.Accuracy.Count > 0 && arrival.AccuracyRebuilt);
        string total = $"{rows.Max(row => row.Runs)} run(s)";
        return rebuilt == 0 ? total : $"{total}, {rebuilt} replayed with today's estimate";
    }

    private static string Signed(int seconds) =>
        Math.Abs(seconds) < 30 ? "on time"
        : seconds > 0 ? $"{(seconds / 60.0).ToString("F1", CultureInfo.InvariantCulture)} min late"
        : $"{(-seconds / 60.0).ToString("F1", CultureInfo.InvariantCulture)} min early";

    private static string Escape(string text) => System.Net.WebUtility.HtmlEncode(text);
}
