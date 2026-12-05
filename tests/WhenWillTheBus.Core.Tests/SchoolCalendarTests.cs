// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Calendar;
using WhenWillTheBus.Core.Model;
using WhenWillTheBus.Core.Notifications;
using WhenWillTheBus.Core.Prediction;

namespace WhenWillTheBus.Core.Tests;

/// <summary>
/// The district's days off, and what they stop: in Thanksgiving week of 2026
/// "5 minutes away" went out at 07:54 on five mornings with no school.
/// </summary>
public sealed class SchoolCalendarTests
{
    private static PredictionEngine WithRecentMornings(SchoolCalendar? calendar)
    {
        PredictionEngine engine = new(EngineFixtures.Clock, calendar);
        engine.LoadHistory(
            EngineFixtures.ChildId,
            [
                EngineFixtures.PastMorning(EngineFixtures.LocalAt(2026, 11, 18, 7, 59)),
                EngineFixtures.PastMorning(EngineFixtures.LocalAt(2026, 11, 19, 7, 59)),
                EngineFixtures.PastMorning(EngineFixtures.LocalAt(2026, 11, 20, 7, 59)),
            ]);

        return engine;
    }

    [Theory]
    [InlineData(2026, 9, 7)]    // Labor Day
    [InlineData(2026, 10, 19)]  // Professional duty day
    [InlineData(2026, 11, 23)]  // Thanksgiving break, first day
    [InlineData(2026, 11, 26)]  // Thanksgiving Day
    [InlineData(2026, 12, 21)]  // Winter break, first day
    [InlineData(2026, 12, 25)]
    [InlineData(2027, 1, 1)]    // Winter break, last day
    [InlineData(2027, 1, 4)]    // Professional duty day
    [InlineData(2027, 3, 26)]   // Good Friday
    [InlineData(2027, 5, 28)]   // The day after the last day
    [InlineData(2027, 7, 6)]    // Summer
    [InlineData(2027, 8, 9)]    // The day before the first day
    [InlineData(2028, 4, 17)]   // Easter Monday
    public void LeeCounty_HasNoSchool(int year, int month, int day)
    {
        Assert.True(SchoolCalendar.LeeCounty.IsClosed(new DateOnly(year, month, day)));
    }

    [Theory]
    [InlineData(2026, 11, 20)]  // The Friday before Thanksgiving break
    [InlineData(2026, 11, 30)]  // The Monday after it
    [InlineData(2026, 12, 18)]  // Early dismissal is still a school day
    [InlineData(2027, 1, 5)]    // Back from winter break
    [InlineData(2027, 5, 27)]   // Students' last day
    [InlineData(2027, 8, 10)]   // Students' first day
    [InlineData(2029, 1, 10)]   // Past the end of the calendar: assumed open
    public void LeeCounty_HasSchool(int year, int month, int day)
    {
        Assert.False(SchoolCalendar.LeeCounty.IsClosed(new DateOnly(year, month, day)));
    }

    [Fact]
    public void EarlyDismissal_IsKnown()
    {
        Assert.True(SchoolCalendar.LeeCounty.IsEarlyDismissal(new DateOnly(2026, 12, 18)));
        Assert.False(SchoolCalendar.LeeCounty.IsEarlyDismissal(new DateOnly(2026, 12, 17)));
    }

    [Theory]
    [InlineData("2026-11-23,2026-11-27,shut,Thanksgiving")]
    [InlineData("2026-11-27,2026-11-23,closed,Backwards")]
    [InlineData("Nov 23,Nov 27,closed,Thanksgiving")]
    public void ARowThatCannotBeRead_IsAnError(string row)
    {
        Assert.Throws<FormatException>(() => SchoolCalendar.Parse("first,last,kind,note\n" + row));
    }

    /// <summary>On Thanksgiving morning the next bus is Monday's.</summary>
    [Fact]
    public void UsualTime_SkipsADayWithNoSchool()
    {
        PredictionEngine engine = WithRecentMornings(SchoolCalendar.LeeCounty);

        ArrivalPrediction? prediction = engine.PredictNextArrival(
            EngineFixtures.MorningOnly, EngineFixtures.LocalAt(2026, 11, 26, 7, 54));

        Assert.NotNull(prediction);
        Assert.Equal(new DateOnly(2026, 11, 30), EngineFixtures.Clock.DateOf(prediction.Arrival));
    }

    /// <summary>
    /// The alert itself, 07:54 on Thanksgiving Day: sent without a calendar,
    /// which is what happened, and not sent with one.
    /// </summary>
    [Theory]
    [InlineData(false, RunAlert.Started | RunAlert.FiveMinutes)]
    [InlineData(true, RunAlert.None)]
    public void FiveMinuteAlert_IsNotSentOnADayWithNoSchool(bool withCalendar, RunAlert expected)
    {
        PredictionEngine engine = WithRecentMornings(withCalendar ? SchoolCalendar.LeeCounty : null);
        DateTimeOffset now = EngineFixtures.LocalAt(2026, 11, 26, 7, 54);

        ArrivalPrediction? prediction = engine.PredictNextArrival(EngineFixtures.MorningOnly, now);
        Journey journey = engine.Stage(EngineFixtures.MorningOnly, now, prediction, null);

        Assert.Equal(expected, RunAlerts.Due(journey, null, now, RunAlert.None, prediction));
    }

    /// <summary>
    /// From 16 Nov 2026 the bus came ten minutes earlier, and three weeks on
    /// the median of thirty runs had moved two minutes.
    /// </summary>
    [Fact]
    public void UsualTime_FollowsAChangeOfTimetableWithinAWeek()
    {
        PredictionEngine engine = new(EngineFixtures.Clock);
        List<RunArrival> mornings = [];
        for (int day = 1; day <= 20; day++)
        {
            mornings.Add(EngineFixtures.PastMorning(EngineFixtures.LocalAt(2026, 10, day, 8, 0)));
        }

        mornings.Add(EngineFixtures.PastMorning(EngineFixtures.LocalAt(2026, 11, 16, 7, 49)));
        mornings.Add(EngineFixtures.PastMorning(EngineFixtures.LocalAt(2026, 11, 17, 7, 49)));
        engine.LoadHistory(EngineFixtures.ChildId, mornings);
        Assert.Equal(new TimeOnly(8, 0), engine.LearnedTime(EngineFixtures.ChildId, Run.Am).Time);

        engine.LoadHistory(EngineFixtures.ChildId, [EngineFixtures.PastMorning(EngineFixtures.LocalAt(2026, 11, 18, 7, 50))]);

        // The last five are 08:00, 08:00, 07:49, 07:49, 07:50: the third new morning carries it.
        (TimeOnly? learned, int samples, _, _) = engine.LearnedTime(EngineFixtures.ChildId, Run.Am);
        Assert.Equal(new TimeOnly(7, 50), learned);
        Assert.Equal(Tuning.UsualTimeRuns, samples);
    }
}
