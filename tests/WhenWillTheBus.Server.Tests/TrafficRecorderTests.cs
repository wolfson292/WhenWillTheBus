// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WhenWillTheBus.Core.Prediction;
using WhenWillTheBus.Server.Travel;

namespace WhenWillTheBus.Server.Tests;

/// <summary>How the route ahead is asked about, and what Apple Maps is sent and answers.</summary>
public sealed class TrafficRecorderTests
{
    private static List<GeoPoint> East(int points) =>
        [.. Enumerable.Range(0, points).Select(step => new GeoPoint(26.52, -81.90 + (step * 0.002)))];

    [Fact]
    public void TheRouteIsCutIntoEqualLegsFromTheBusToTheStop()
    {
        List<GeoPoint> route = East(61);

        IReadOnlyList<(GeoPoint From, GeoPoint To)> legs = TrafficRecorder.Legs(route, 6);

        Assert.Equal(6, legs.Count);
        Assert.Equal(route[0], legs[0].From);
        Assert.Equal(route[^1], legs[^1].To);

        // Joined end to end, each leg starting where the last one stopped.
        for (int index = 1; index < legs.Count; index++)
        {
            Assert.Equal(legs[index - 1].To, legs[index].From);
        }

        Assert.All(legs, leg => Assert.InRange(leg.To.Longitude - leg.From.Longitude, 0.016, 0.024));
    }

    [Fact]
    public void AShortRouteIsFewerLegsNeverEmptyOnes()
    {
        IReadOnlyList<(GeoPoint From, GeoPoint To)> legs = TrafficRecorder.Legs(East(3), 6);

        Assert.Equal(2, legs.Count);
        Assert.All(legs, leg => Assert.NotEqual(leg.From, leg.To));
    }

    [Fact]
    public void ALegEveryThirdOfAMileUpToTheLimit()
    {
        // 0.002 degrees of longitude here is about 0.124 miles.
        Assert.Equal(1, TrafficRecorder.LegCount(East(2)));
        Assert.Equal(25, TrafficRecorder.LegCount(East(61)));
        Assert.Equal(60, TrafficRecorder.LegCount(East(1000)));
    }

    [Fact]
    public void NoLegsWithoutTwoPoints() => Assert.Empty(TrafficRecorder.Legs(East(1), 6));

    [Fact]
    public void ApplesAnswerIsRead()
    {
        AppleEta? eta = AppleMaps.ParseEta("""
            {"etas":[{"destination":{"latitude":26.5,"longitude":-81.9},"transportType":"AUTOMOBILE",
              "distanceMeters":3218,"expectedTravelTimeSeconds":660,"staticTravelTimeSeconds":540}]}
            """);

        Assert.Equal(new AppleEta(660, 540, 3218 / 1609.344), eta);
    }

    [Fact]
    public void NoEtaIsNoAnswer() => Assert.Null(AppleMaps.ParseEta("""{"etas":[]}"""));

    [Fact]
    public void TheTokenIsSignedForTheServerApiWithTheMapsKey()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string path = Path.Combine(Path.GetTempPath(), $"maps-{Guid.NewGuid():N}.p8");
        File.WriteAllText(path, key.ExportPkcs8PrivateKeyPem());

        try
        {
            AppleMaps maps = new(
                new NoClients(),
                Options.Create(new TravelOptions { AppleMapsKeyId = "ABC123DEFG", AppleMapsTeamId = "DEF123GHIJ", AppleMapsKeyPath = path }),
                NullLogger<AppleMaps>.Instance);
            Assert.True(maps.Configured);

            DateTimeOffset issued = new(2026, 11, 12, 13, 0, 0, TimeSpan.Zero);
            string[] parts = maps.SignedToken(issued).Split('.');

            JsonElement header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0])).RootElement;
            Assert.Equal("ES256", header.GetProperty("alg").GetString());
            Assert.Equal("ABC123DEFG", header.GetProperty("kid").GetString());
            Assert.Equal("JWT", header.GetProperty("typ").GetString());

            JsonElement claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1])).RootElement;
            Assert.Equal("DEF123GHIJ", claims.GetProperty("iss").GetString());
            Assert.Equal("server_api", claims.GetProperty("scope").GetString());
            Assert.Equal(issued.ToUnixTimeSeconds(), claims.GetProperty("iat").GetInt64());
            Assert.True(claims.GetProperty("exp").GetInt64() > issued.ToUnixTimeSeconds());

            Assert.True(key.VerifyData(
                Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"),
                Base64Url.DecodeFromChars(parts[2]),
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void NotConfiguredWithoutTheKeyFile()
    {
        AppleMaps maps = new(
            new NoClients(),
            Options.Create(new TravelOptions { AppleMapsKeyId = "ABC123DEFG", AppleMapsTeamId = "DEF123GHIJ", AppleMapsKeyPath = "/nonexistent/MapsKey.p8" }),
            NullLogger<AppleMaps>.Instance);

        Assert.False(maps.Configured);
    }

    private sealed class NoClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("no network in tests");
    }
}
