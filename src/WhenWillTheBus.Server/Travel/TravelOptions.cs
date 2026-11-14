// SPDX-License-Identifier: GPL-3.0-or-later

namespace WhenWillTheBus.Server.Travel;

/// <summary>Drive times, for "can I get to the stop before the bus?".</summary>
public sealed class TravelOptions
{
    public const string Section = "Travel";

    /// <summary>
    /// Live traffic, asked for one trip at the moment it is asked about and
    /// never otherwise. A SECRET: WWTB_Travel__TomTomApiKey in the stack.
    /// Unset, drive times are empty-road times from <see cref="RoadsUrl"/>.
    /// </summary>
    public string? TomTomApiKey { get; set; }

    /// <summary>The household's OSRM, for empty-road times and as the fallback.</summary>
    public string? RoadsUrl { get; set; }

    /// <summary>
    /// The Apple Maps key's 10-character id, from Certificates, Identifiers &amp;
    /// Profiles &gt; Keys. With <see cref="AppleMapsTeamId"/> and the key file,
    /// turns on live traffic from Apple Maps. Not a secret; the .p8 is.
    /// </summary>
    public string? AppleMapsKeyId { get; set; }

    /// <summary>The Apple Developer team that owns the Maps key.</summary>
    public string? AppleMapsTeamId { get; set; }

    /// <summary>Where the Maps .p8 is mounted. A SECRET: never baked into the image.</summary>
    public string AppleMapsKeyPath { get; set; } = "/run/secrets/MapsKey.p8";

    /// <summary>
    /// The most traffic calls the worker makes on its own in one day: well
    /// under Apple's 25,000 a day for the team, so the recording can never eat
    /// the allowance the rest of the team draws on.
    /// </summary>
    public int TrafficDailyLimit { get; set; } = 8000;

    /// <summary>How early to be at the stop before the bus is due.</summary>
    public TimeSpan Margin { get; set; } = TimeSpan.FromMinutes(2);
}
