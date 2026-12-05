// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text;
using System.Text.Json;
using WhenWillTheBus.Core.Api;
using WhenWillTheBus.Core.Model;

namespace WhenWillTheBus.Server.HomeAssistant;

/// <summary>One retained MQTT message.</summary>
public sealed record MqttMessage(string Topic, string Payload);

/// <summary>
/// What Home Assistant is told about each rider: the discovery configs that
/// create the entities, and the state they read. Pure, so the shape is pinned
/// by tests rather than found out on the dashboard.
/// </summary>
/// <remarks>
/// THE ENTITY IDS ARE A CONTRACT. The family dashboard on the hall frame reads
/// sensor.whenwillthebus_&lt;first name&gt;_* by name, so they are keyed on the
/// rider's first name, not the WheresTheBus child id -- that id changed
/// overnight once already (27 Oct), and every entity keyed on it would have
/// been orphaned and replaced by a "_2" twin.
/// </remarks>
public static class HomeAssistantMessages
{
    private static readonly string[] Stages =
        ["idle", "to_stop", "at_stop", "to_school", "at_school", "from_school", "home"];

    /// <summary>"Willow Eliza Wolf" -> "willow". Lowercase letters and digits only.</summary>
    public static string Slug(Student student)
    {
        string first = student.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "rider";
        var slug = new StringBuilder();
        foreach (char c in first.Normalize(NormalizationForm.FormD).ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                slug.Append(c);
            }
        }

        return slug.Length > 0 ? slug.ToString() : "rider" + student.ChildId.ToString(CultureInfo.InvariantCulture);
    }

    public static string AvailabilityTopic(HomeAssistantOptions options) => $"{options.TopicRoot}/status";

    public static string StateTopic(HomeAssistantOptions options, string slug) => $"{options.TopicRoot}/{slug}/state";

    public static string BusTopic(HomeAssistantOptions options, string slug) => $"{options.TopicRoot}/{slug}/bus";

    /// <summary>The five entities for one rider, as retained discovery configs.</summary>
    public static IReadOnlyList<MqttMessage> Discovery(HomeAssistantOptions options, Student student)
    {
        string slug = Slug(student);
        string first = student.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? student.Name;
        string state = StateTopic(options, slug);

        var device = new Dictionary<string, object?>
        {
            ["identifiers"] = new[] { $"whenwillthebus_{slug}" },
            ["name"] = $"{first}'s bus",
            ["manufacturer"] = "WhenWillTheBus",
            ["model"] = student.SchoolName,
        };

        Dictionary<string, object?> Common(string key, string name, string icon) => new()
        {
            ["name"] = name,
            ["unique_id"] = $"whenwillthebus_{slug}_{key}",
            ["icon"] = icon,
            ["availability_topic"] = AvailabilityTopic(options),
            ["device"] = device,
        };

        var nextArrival = Common("next_arrival", "Next arrival", "mdi:bus-clock");
        nextArrival["default_entity_id"] = $"sensor.whenwillthebus_{slug}_next_arrival";
        nextArrival["device_class"] = "timestamp";
        nextArrival["state_topic"] = state;
        // "None" is Home Assistant's own word for "no value": the sensor goes
        // unknown rather than failing to parse a timestamp.
        nextArrival["value_template"] = "{{ value_json.next_arrival if value_json.next_arrival else 'None' }}";
        nextArrival["json_attributes_topic"] = state;
        nextArrival["json_attributes_template"] =
            "{{ {'run': value_json.run, 'prediction_source': value_json.prediction_source, "
            + "'scheduled': value_json.scheduled, 'earliest': value_json.earliest, "
            + "'latest': value_json.latest} | tojson }}";

        var journey = Common("journey", "Journey", "mdi:bus-marker");
        journey["default_entity_id"] = $"sensor.whenwillthebus_{slug}_journey";
        journey["device_class"] = "enum";
        journey["options"] = Stages;
        journey["state_topic"] = state;
        journey["value_template"] = "{{ value_json.journey }}";

        var distance = Common("distance_to_stop", "Distance to stop", "mdi:map-marker-distance");
        distance["default_entity_id"] = $"sensor.whenwillthebus_{slug}_distance_to_stop";
        distance["device_class"] = "distance";
        distance["state_class"] = "measurement";
        distance["unit_of_measurement"] = "mi";
        distance["suggested_display_precision"] = 1;
        distance["state_topic"] = state;
        distance["value_template"] = "{{ value_json.distance_to_stop if value_json.distance_to_stop is not none else 'None' }}";

        var busNumber = Common("bus_number", "Bus number", "mdi:bus-school");
        busNumber["default_entity_id"] = $"sensor.whenwillthebus_{slug}_bus_number";
        busNumber["state_topic"] = state;
        busNumber["value_template"] = "{{ value_json.bus_number if value_json.bus_number else 'None' }}";
        busNumber["json_attributes_topic"] = state;
        busNumber["json_attributes_template"] =
            "{{ {'bus_status': value_json.bus_status, 'gps_age_minutes': value_json.gps_age_minutes, "
            + "'stop_address': value_json.stop_address} | tojson }}";

        var tracker = Common("bus", "Bus", "mdi:bus-school");
        tracker["default_entity_id"] = $"device_tracker.whenwillthebus_{slug}_bus";
        tracker["json_attributes_topic"] = BusTopic(options, slug);
        tracker["source_type"] = "gps";

        string prefix = options.DiscoveryPrefix;
        return
        [
            Config($"{prefix}/sensor/whenwillthebus_{slug}/next_arrival/config", nextArrival),
            Config($"{prefix}/sensor/whenwillthebus_{slug}/journey/config", journey),
            Config($"{prefix}/sensor/whenwillthebus_{slug}/distance_to_stop/config", distance),
            Config($"{prefix}/sensor/whenwillthebus_{slug}/bus_number/config", busNumber),
            Config($"{prefix}/device_tracker/whenwillthebus_{slug}/bus/config", tracker),
        ];
    }

    /// <summary>The rider's state topic: everything the sensors read, in one message.</summary>
    /// <remarks>
    /// Distance and GPS come only from a FRESH reading. Between windows the
    /// worker does not ask WheresTheBus at all, and a distance from this
    /// morning shown at four in the afternoon is worse than none.
    /// </remarks>
    public static MqttMessage State(
        HomeAssistantOptions options,
        Student student,
        Journey journey,
        ArrivalPrediction? prediction,
        RiderInfo? info)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            WriteTime(writer, "next_arrival", prediction?.Arrival);
            writer.WriteString("run", prediction is null ? null : prediction.Run == Run.Am ? "am" : "pm");
            writer.WriteString("prediction_source", prediction is null ? null
                : prediction.Source == PredictionSource.Learned ? "learned" : "scheduled");
            writer.WriteString("scheduled", prediction?.Scheduled?.ToString("HH:mm", CultureInfo.InvariantCulture));
            WriteTime(writer, "earliest", prediction?.Earliest);
            WriteTime(writer, "latest", prediction?.Latest);
            writer.WriteString("journey", Name(journey.Stage));

            if (info?.DistanceMiles is double miles)
            {
                writer.WriteNumber("distance_to_stop", Math.Round(miles, 2));
            }
            else
            {
                writer.WriteNull("distance_to_stop");
            }

            writer.WriteString("bus_number", student.SubstituteBus ?? student.BusNumber);
            writer.WriteString("bus_status", info is null ? null : Name(info.Status));

            if (info?.GpsAgeMinutes is int age)
            {
                writer.WriteNumber("gps_age_minutes", age);
            }
            else
            {
                writer.WriteNull("gps_age_minutes");
            }

            writer.WriteString("stop_address", student.StopAddress);
            writer.WriteEndObject();
        }

        return new MqttMessage(StateTopic(options, Slug(student)), Encoding.UTF8.GetString(buffer.ToArray()));
    }

    /// <summary>The bus position for the device tracker, or null with no fresh fix.</summary>
    public static MqttMessage? Bus(HomeAssistantOptions options, Student student, RiderInfo? info)
    {
        if (info?.Bus is not { } bus)
        {
            return null;
        }

        string payload = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["latitude"] = bus.Latitude,
            ["longitude"] = bus.Longitude,
            ["gps_accuracy"] = 0,
        });

        return new MqttMessage(BusTopic(options, Slug(student)), payload);
    }

    private static MqttMessage Config(string topic, Dictionary<string, object?> config) =>
        new(topic, JsonSerializer.Serialize(config.Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value)));

    private static void WriteTime(Utf8JsonWriter writer, string name, DateTimeOffset? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value.Value.ToString("O", CultureInfo.InvariantCulture));
        }
    }

    private static string Name(JourneyStage stage) => stage switch
    {
        JourneyStage.ToStop => "to_stop",
        JourneyStage.AtStop => "at_stop",
        JourneyStage.ToSchool => "to_school",
        JourneyStage.AtSchool => "at_school",
        JourneyStage.FromSchool => "from_school",
        JourneyStage.Home => "home",
        _ => "idle",
    };

    private static string Name(BusStatusKind status) => status.ToString().ToLowerInvariant();
}
