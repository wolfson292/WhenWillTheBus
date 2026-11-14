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
public static class AccuracyChart
{
    private const int Width = 440, Height = 210;
    private const int Left = 52, Right = 14, Top = 14, Bottom = 30;

    public static string Render(IReadOnlyList<RunArrival> arrivals, Run run)
    {
        string title = run == Run.Am ? "Morning" : "Afternoon";
        IReadOnlyList<AccuracyRow> rows = AccuracyCurve.Build(arrivals.Where(arrival => arrival.Run == run));
        if (rows.Count < 2)
        {
            return $"""
                <figure class="chart"><figcaption>{title}</figcaption>
                <p class="empty">Not enough runs yet. Recorded minute by minute from 16 Nov 2026; it needs two runs.</p>
                </figure>
                """;
        }

        int furthest = rows[0].MinutesOut;
        int runs = rows.Max(row => row.Runs);
        double reach = Math.Max(2, Math.Ceiling(rows.Max(row => Math.Max(Math.Abs(row.LowSeconds), Math.Abs(row.HighSeconds))) / 60.0));

        double X(int minutes) => Left + ((furthest - minutes) * (Width - Left - Right) / (double)Math.Max(1, furthest));
        double Y(int seconds) => Top + ((reach - (seconds / 60.0)) * (Height - Top - Bottom) / (2 * reach));
        string P(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

        StringBuilder svg = new();
        svg.Append(CultureInfo.InvariantCulture, $"""
            <figure class="chart"><figcaption>{title} <span class="dim">· {runs} run(s)</span></figcaption>
            <svg viewBox="0 0 {Width} {Height}" role="img" aria-label="{title} estimate error by minutes before arrival">
            """);

        // Gridlines: whole minutes either side of zero, and every five minutes out.
        int step = reach > 6 ? (int)Math.Ceiling(reach / 3) : reach > 3 ? 2 : 1;
        reach = Math.Ceiling(reach / step) * step;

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

        // The band most runs fell in, then the middle of them.
        string upper = string.Join(' ', rows.Select(row => $"{P(X(row.MinutesOut))},{P(Y(row.HighSeconds))}"));
        string lower = string.Join(' ', rows.Reverse().Select(row => $"{P(X(row.MinutesOut))},{P(Y(row.LowSeconds))}"));
        svg.Append(CultureInfo.InvariantCulture, $"""<polygon class="band" points="{upper} {lower}"/>""");
        svg.Append(CultureInfo.InvariantCulture,
            $"""<polyline class="mid" points="{string.Join(' ', rows.Select(row => $"{P(X(row.MinutesOut))},{P(Y(row.MidSeconds))}"))}"/>""");

        svg.Append("</svg>");

        AccuracyRow? five = rows.Cast<AccuracyRow?>().FirstOrDefault(row => row!.Value.MinutesOut == 5);
        string summary = five is AccuracyRow at
            ? $"Five minutes out: typically {P(at.TypicalSeconds / 60.0)} min off; 8 runs in 10 between "
              + $"{Signed(at.LowSeconds)} and {Signed(at.HighSeconds)}."
            : "Shaded: where 8 runs in 10 fell.";
        svg.Append(CultureInfo.InvariantCulture,
            $"""<p class="meta">Line: the usual error. {summary} Late means the bus came before the estimate said.</p></figure>""");
        return svg.ToString();
    }

    private static string Signed(int seconds) =>
        seconds == 0 ? "on time"
        : seconds > 0 ? $"{(seconds / 60.0).ToString("F1", CultureInfo.InvariantCulture)} min late"
        : $"{(-seconds / 60.0).ToString("F1", CultureInfo.InvariantCulture)} min early";
}
