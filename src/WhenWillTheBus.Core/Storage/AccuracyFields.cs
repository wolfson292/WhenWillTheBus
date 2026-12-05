// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using WhenWillTheBus.Core.Api;
using WhenWillTheBus.Core.Model;
using WhenWillTheBus.Core.Prediction;

namespace WhenWillTheBus.Core.Storage;

/// <summary>
/// The minute-by-minute estimate error of a run, as "accuracy":
/// [[minutes out, error seconds], ...] -- one shape for the store and the
/// export, so the phone draws the same curve the worker does.
/// </summary>
public static class AccuracyFields
{
    public static void Write(Utf8JsonWriter writer, RunArrival arrival)
    {
        if (arrival.Accuracy.Count == 0)
        {
            return;
        }

        writer.WriteStartArray("accuracy");
        foreach (AccuracyPoint point in arrival.Accuracy)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(point.MinutesOut);
            writer.WriteNumberValue(point.ErrorSeconds);
            writer.WriteEndArray();
        }

        writer.WriteEndArray();
        if (arrival.AccuracyRebuilt)
        {
            writer.WriteBoolean("accuracy_rebuilt", true);
        }
    }

    public static bool Rebuilt(JsonElement item) => item.Bool("accuracy_rebuilt");

    public static IReadOnlyList<AccuracyPoint> Read(JsonElement item) =>
        [.. item.Array("accuracy")
            .Where(point => point.ValueKind == JsonValueKind.Array && point.GetArrayLength() >= 2)
            .Select(point => point.EnumerateArray().ToArray())
            .Where(parts => parts[0].ValueKind == JsonValueKind.Number && parts[1].ValueKind == JsonValueKind.Number)
            .Select(parts => new AccuracyPoint(parts[0].GetInt32(), parts[1].GetInt32()))];
}
