// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Prediction;

namespace WhenWillTheBus.Core.Tests;

/// <summary>
/// When the published arrival follows a new estimate: readily when it says
/// earlier, more slowly when it says later, and never while the figure shown
/// would sit outside the range shown beside it.
/// </summary>
public sealed class ArrivalHoldTests
{
    [Fact]
    public void AWobbleUnderThirtySecondsIsAlwaysHeld() => Assert.True(PredictionEngine.Holds(-25, 60, 120));

    [Fact]
    public void EarlierIsFollowedSoonerThanLater()
    {
        Assert.True(PredictionEngine.Holds(-40, null, null));
        Assert.False(PredictionEngine.Holds(-60, null, null));
        Assert.True(PredictionEngine.Holds(60, null, null));
        Assert.False(PredictionEngine.Holds(100, null, null));
    }

    [Fact]
    public void AWideBandNoLongerHoldsAStaleFigure() =>
        // 13 Nov: the band ran from 10 minutes early to 9 late, so 6.5 minutes
        // of movement was held. Now it is followed.
        Assert.False(PredictionEngine.Holds(-390, -600, 540));

    [Fact]
    public void AFigureOutsideTheBandIsNotHeldEvenWhenClose() =>
        // The new band runs from 40 s to 150 s after the held figure.
        Assert.False(PredictionEngine.Holds(80, 40, 150));
}
