// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core;
using WhenWillTheBus.Core.Model;
using WhenWillTheBus.Core.Prediction;
using WhenWillTheBus.Server.Api;

namespace WhenWillTheBus.Server.Tests;

/// <summary>The worker page's graph of how close the estimate was, minute by minute.</summary>
public sealed class AccuracyChartTests
{
    private static RunArrival Afternoon(int day, int drift) => new()
    {
        Run = Run.Pm,
        Arrival = new DateTimeOffset(2026, 11, 16 + day, 22, 20, 0, TimeSpan.Zero),
        ClosestMiles = 0.05,
        Accuracy = [.. Enumerable.Range(0, 31).Reverse().Select(minutes => new AccuracyPoint(minutes, minutes * drift))],
    };

    [Fact]
    public void TheGraphRunsToTheArrivalWithAnOnTimeLine()
    {
        string html = AccuracyChart.Render([Afternoon(0, 10), Afternoon(1, -6), Afternoon(2, 4)], Run.Pm);

        Assert.Contains("<polyline class=\"mid\"", html, StringComparison.Ordinal);
        Assert.Contains("<polygon class=\"band\"", html, StringComparison.Ordinal);
        Assert.Contains(">arrived<", html, StringComparison.Ordinal);
        Assert.Contains(">on time<", html, StringComparison.Ordinal);
        Assert.Contains("3 run(s)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyTheAskedRunIsDrawn() =>
        Assert.Contains("Not enough runs yet", AccuracyChart.Render([Afternoon(0, 10), Afternoon(1, -6)], Run.Am), StringComparison.Ordinal);

    private static string DayPage(string? day)
    {
        LocalClock clock = new(TimeZoneInfo.Utc);
        PredictionEngine engine = new(clock);
        engine.LoadHistory(7, [Afternoon(0, 10), Afternoon(1, -6), Afternoon(2, 4) with { Accuracy = [], ErrorAtFiveMinutes = 200 }]);
        Dictionary<long, Student> students = new() { [7] = new Student { ChildId = 7, Name = "Rider" } };
        return ManagementPage.RenderAccuracy(students, engine, clock, day is null ? null : DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void TheChosenDaysRunIsDrawnOverTheOthers()
    {
        string html = DayPage("2026-11-17");

        Assert.Contains("Tuesday 17 November 2026", html, StringComparison.Ordinal);
        Assert.Contains("<polyline class=\"day\"", html, StringComparison.Ordinal);
        Assert.Contains("<polyline class=\"mid behind\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownDayShowsTheLatestAndEveryDayIsListed()
    {
        string html = DayPage("2020-01-01");

        Assert.Contains("Wednesday 18 November 2026", html, StringComparison.Ordinal);
        Assert.Contains("accuracy?day=2026-11-16", html, StringComparison.Ordinal);
        Assert.Contains("accuracy?day=2026-11-17", html, StringComparison.Ordinal);
        Assert.Contains("accuracy?day=2026-11-18", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ADayFromBeforeTheGraphSaysWhatWasKept() =>
        Assert.Contains("five minutes out it was 3.3 min late", DayPage("2026-11-18"), StringComparison.Ordinal);
}
