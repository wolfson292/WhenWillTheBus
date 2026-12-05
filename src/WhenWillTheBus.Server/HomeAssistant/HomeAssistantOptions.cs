// SPDX-License-Identifier: GPL-3.0-or-later

namespace WhenWillTheBus.Server.HomeAssistant;

/// <summary>Publishing each rider's bus to Home Assistant over MQTT.</summary>
/// <remarks>
/// This replaces the ha-wheresthebus integration's entities: Home Assistant
/// no longer polls WheresTheBus itself, it hears what this worker already
/// knows. Blank <see cref="Host"/> turns the whole thing off.
/// </remarks>
public sealed class HomeAssistantOptions
{
    public const string Section = "HomeAssistant";

    /// <summary>The broker Home Assistant's MQTT integration uses.</summary>
    public string? Host { get; set; }

    public int Port { get; set; } = 1883;

    public string? Username { get; set; }

    /// <summary>A SECRET: WWTB_HomeAssistant__Password in the stack.</summary>
    public string? Password { get; set; }

    /// <summary>Home Assistant's MQTT discovery prefix.</summary>
    public string DiscoveryPrefix { get; set; } = "homeassistant";

    /// <summary>Where this worker's own state and availability topics live.</summary>
    public string TopicRoot { get; set; } = "whenwillthebus";

    public bool Enabled => !string.IsNullOrWhiteSpace(Host);
}
