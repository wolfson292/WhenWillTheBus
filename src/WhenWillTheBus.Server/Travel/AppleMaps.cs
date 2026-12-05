// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Text;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using WhenWillTheBus.Core.Prediction;

namespace WhenWillTheBus.Server.Travel;

/// <summary>One drive as Apple Maps sees it: with today's traffic and without.</summary>
public readonly record struct AppleEta(int TravelSeconds, int StaticSeconds, double Miles);

/// <summary>
/// Apple Maps Server API, for live-traffic drive times: signs a token with the
/// team's Maps key, trades it for an access token, and asks for ETAs.
/// </summary>
/// <remarks>
/// Chosen on 12 Nov 2026 over TomTom, whose key could not be obtained. It
/// comes with the Apple Developer membership the app already needs, allows
/// 25,000 calls a day per team, and its ETA answers carry both the time in
/// current traffic and the time on empty roads -- the two numbers recording
/// is for.
///
/// A SINGLETON, for the same reason as <c>ApnsTokenProvider</c>: the access
/// token lasts thirty minutes and must outlive one request. Its URLs carry
/// where the bus is, so the named client's request logging is held at Warning.
/// </remarks>
public sealed class AppleMaps(IHttpClientFactory factory, IOptions<TravelOptions> options, ILogger<AppleMaps> logger)
{
    public const string Client = "AppleMaps";

    private static readonly Uri Base = new("https://maps-api.apple.com/");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private ECDsa? _key;
    private string? _access;
    private DateTimeOffset _expires = DateTimeOffset.MinValue;

    /// <summary>Whether a Maps key is configured and present.</summary>
    public bool Configured =>
        !string.IsNullOrWhiteSpace(options.Value.AppleMapsKeyId)
        && !string.IsNullOrWhiteSpace(options.Value.AppleMapsTeamId)
        && File.Exists(options.Value.AppleMapsKeyPath);

    /// <summary>The drive from one place to another as Apple sees it now; null where it has no answer.</summary>
    public async Task<AppleEta?> EtaAsync(GeoPoint from, GeoPoint to, CancellationToken token)
    {
        string access = await AccessTokenAsync(token).ConfigureAwait(false);
        Uri url = new(Base, string.Create(CultureInfo.InvariantCulture,
            $"v1/etas?origin={from.Latitude:F5},{from.Longitude:F5}&destinations={to.Latitude:F5},{to.Longitude:F5}"));

        using HttpRequestMessage request = new(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);

        using HttpResponseMessage response = await factory.CreateClient(Client)
            .SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            // Revoked or rotated underneath us: mint afresh next time.
            _access = null;
        }

        response.EnsureSuccessStatusCode();
        return ParseEta(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
    }

    /// <summary>The first ETA in Apple's answer; null where there is none.</summary>
    public static AppleEta? ParseEta(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("etas", out JsonElement etas) || etas.GetArrayLength() == 0)
        {
            return null;
        }

        JsonElement eta = etas[0];
        int travel = eta.GetProperty("expectedTravelTimeSeconds").GetInt32();
        int still = eta.TryGetProperty("staticTravelTimeSeconds", out JsonElement empty) ? empty.GetInt32() : travel;
        double miles = eta.TryGetProperty("distanceMeters", out JsonElement metres) ? metres.GetDouble() / 1609.344 : 0;
        return new AppleEta(travel, still, miles);
    }

    private async Task<string> AccessTokenAsync(CancellationToken token)
    {
        if (_access is not null && DateTimeOffset.UtcNow < _expires)
        {
            return _access;
        }

        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_access is not null && DateTimeOffset.UtcNow < _expires)
            {
                return _access;
            }

            using HttpRequestMessage request = new(HttpMethod.Get, new Uri(Base, "v1/token"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", SignedToken(DateTimeOffset.UtcNow));

            using HttpResponseMessage response = await factory.CreateClient(Client)
                .SendAsync(request, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            using JsonDocument document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            _access = document.RootElement.GetProperty("accessToken").GetString()
                ?? throw new InvalidOperationException("Apple Maps returned no access token");
            int lifetime = document.RootElement.TryGetProperty("expiresInSeconds", out JsonElement seconds)
                ? seconds.GetInt32()
                : 1800;

            // A minute early, so a request never carries a token that lapses on the way.
            _expires = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, lifetime - 60));
            logger.LogInformation("Apple Maps access token renewed for {Minutes} min", lifetime / 60);
            return _access;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The signed token Apple trades for an access token: ES256, scope server_api.</summary>
    public string SignedToken(DateTimeOffset issued)
    {
        TravelOptions settings = options.Value;
        string header = ToBase64Url($$"""{"alg":"ES256","kid":"{{settings.AppleMapsKeyId}}","typ":"JWT"}""");
        string claims = ToBase64Url(
            $$"""{"iss":"{{settings.AppleMapsTeamId}}","iat":{{issued.ToUnixTimeSeconds()}},"exp":{{issued.AddHours(1).ToUnixTimeSeconds()}},"scope":"server_api"}""");
        string signingInput = $"{header}.{claims}";

        _key ??= LoadKey(settings);

        // IEEE P1363 (r||s) is what JWS ES256 wants, as for APNs.
        byte[] signature = _key.SignData(
            Encoding.ASCII.GetBytes(signingInput),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{signingInput}.{ToBase64Url(signature)}";
    }

    private static ECDsa LoadKey(TravelOptions settings)
    {
        ECDsa key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(settings.AppleMapsKeyPath));
        return key;
    }

    private static string ToBase64Url(string value) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(value));

    private static string ToBase64Url(byte[] value) => Base64Url.EncodeToString(value);
}
