// SPDX-License-Identifier: GPL-3.0-or-later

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
}
