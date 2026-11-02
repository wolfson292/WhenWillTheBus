// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using WhenWillTheBus.Core.Api;
using WhenWillTheBus.Core.Model;
using WhenWillTheBus.Core.Prediction;
using WhenWillTheBus.Server.HomeAssistant;

namespace WhenWillTheBus.Server.Tests;

/// <summary>
/// The hall frame's dashboard reads these entities by name. A renamed entity
/// is a blank line on a card with nothing logged anywhere, so the names and
/// the payload shape are pinned here.
/// </summary>
public sealed class HomeAssistantMessagesTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 16, 40, 0, TimeSpan.FromHours(-5));

    private static readonly HomeAssistantOptions Options = new() { Host = "broker" };

    private static Student Willow(long childId = 19457625) => new()
    {
        ChildId = childId,
        Name = "Willow Eliza Wolf",
        BusNumber = "2563",
        SchoolName = "Cypress Lake MS",
        StopAddress = "PINE RD & BEAULIEU CT",
    };

    private static ArrivalPrediction Prediction() => new()
    {
        Run = Run.Pm,
        Arrival = Now.AddMinutes(45),
        Source = PredictionSource.Learned,
        Basis = PredictionBasis.Historical,
        Scheduled = new TimeOnly(17, 50),
        Earliest = Now.AddMinutes(40),
        Latest = Now.AddMinutes(50),
    };

    private static JsonElement Json(string payload) => JsonDocument.Parse(payload).RootElement;

    [Fact]
    public void TheEntityIds_AreKeyedOnTheFirstName_NotTheChildId()
    {
        // WheresTheBus renumbered Willow overnight on 27 Oct. Keyed on the id,
        // every entity would have been orphaned and replaced by a "_2" twin.
        string[] before = HomeAssistantMessages.Discovery(Options, Willow(18279838))
            .Select(m => Json(m.Payload).GetProperty("default_entity_id").GetString()!).ToArray();
        string[] after = HomeAssistantMessages.Discovery(Options, Willow(19457625))
            .Select(m => Json(m.Payload).GetProperty("default_entity_id").GetString()!).ToArray();

        Assert.Equal(before, after);
        Assert.Equal(
            [
                "sensor.whenwillthebus_willow_next_arrival",
                "sensor.whenwillthebus_willow_journey",
                "sensor.whenwillthebus_willow_distance_to_stop",
                "sensor.whenwillthebus_willow_bus_number",
                "device_tracker.whenwillthebus_willow_bus",
            ],
            after);
    }

    [Fact]
    public void EveryEntity_GoesUnavailableWithTheWorker()
    {
        foreach (MqttMessage config in HomeAssistantMessages.Discovery(Options, Willow()))
        {
            Assert.StartsWith("homeassistant/", config.Topic);
            Assert.EndsWith("/config", config.Topic);
            Assert.Equal("whenwillthebus/status", Json(config.Payload).GetProperty("availability_topic").GetString());
        }
    }

    [Fact]
    public void TheJourney_IsAnEnumOfTheDashboardsStageNames()
    {
        JsonElement journey = Json(HomeAssistantMessages.Discovery(Options, Willow())
            .Single(m => m.Topic.Contains("/journey/")).Payload);

        Assert.Equal("enum", journey.GetProperty("device_class").GetString());
        Assert.Equal(
            ["idle", "to_stop", "at_stop", "to_school", "at_school", "from_school", "home"],
            journey.GetProperty("options").EnumerateArray().Select(o => o.GetString()));
    }

    [Fact]
    public void TheState_CarriesThePredictionAndStage()
    {
        MqttMessage state = HomeAssistantMessages.State(
            Options, Willow(), new Journey { Stage = JourneyStage.FromSchool }, Prediction(),
            new RiderInfo { DistanceMiles = 3.217, Status = BusStatusKind.Current, GpsAgeMinutes = 0, Bus = new GeoPoint(26.5, -81.88) });

        Assert.Equal("whenwillthebus/willow/state", state.Topic);
        JsonElement json = Json(state.Payload);
        Assert.Equal(Now.AddMinutes(45), json.GetProperty("next_arrival").GetDateTimeOffset());
        Assert.Equal("pm", json.GetProperty("run").GetString());
        Assert.Equal("learned", json.GetProperty("prediction_source").GetString());
        Assert.Equal("17:50", json.GetProperty("scheduled").GetString());
        Assert.Equal("from_school", json.GetProperty("journey").GetString());
        Assert.Equal(3.22, json.GetProperty("distance_to_stop").GetDouble());
        Assert.Equal("2563", json.GetProperty("bus_number").GetString());
        Assert.Equal("current", json.GetProperty("bus_status").GetString());
    }

    [Fact]
    public void BetweenRuns_ThereIsNoDistanceAndNoBusPosition()
    {
        // No fresh reading outside a window. A distance from this morning shown
        // in the afternoon would be worse than none.
        MqttMessage state = HomeAssistantMessages.State(Options, Willow(), Journey.Idle, Prediction(), info: null);

        JsonElement json = Json(state.Payload);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("distance_to_stop").ValueKind);
        Assert.Equal("idle", json.GetProperty("journey").GetString());
        Assert.Null(HomeAssistantMessages.Bus(Options, Willow(), info: null));
    }

    [Fact]
    public void NoPrediction_LeavesTheArrivalEmptyRatherThanInvented()
    {
        JsonElement json = Json(HomeAssistantMessages.State(Options, Willow(), Journey.Idle, null, null).Payload);

        Assert.Equal(JsonValueKind.Null, json.GetProperty("next_arrival").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("run").ValueKind);
    }

    [Fact]
    public void ASubstituteBus_IsTheNumberShown()
    {
        JsonElement json = Json(HomeAssistantMessages.State(
            Options, Willow() with { SubstituteBus = "2611" }, Journey.Idle, null, null).Payload);

        Assert.Equal("2611", json.GetProperty("bus_number").GetString());
    }

    [Theory]
    [InlineData("Willow Eliza Wolf", "willow")]
    [InlineData("Zoë Smith", "zoe")]
    [InlineData("  Ana-Lucía ", "analucia")]
    public void TheSlug_IsTheFirstNameInPlainLowercase(string name, string slug) =>
        Assert.Equal(slug, HomeAssistantMessages.Slug(Willow() with { Name = name }));
}
