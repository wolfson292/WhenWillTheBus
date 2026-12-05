// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;
using WhenWillTheBus.Core.Api;
using WhenWillTheBus.Core.Model;

namespace WhenWillTheBus.Server.HomeAssistant;

/// <summary>
/// Tells Home Assistant about each rider's bus, over MQTT with discovery.
/// </summary>
/// <remarks>
/// NEVER ALLOWED TO HOLD UP A POLL. Home Assistant is a nice-to-have next to
/// the Live Activity; a broker that is down or slow is logged and skipped, and
/// the next tick tries again.
/// </remarks>
public sealed class HomeAssistantPublisher(
    IOptions<HomeAssistantOptions> options,
    ILogger<HomeAssistantPublisher> logger) : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // Republished even when unchanged, so a retained message lost on the broker
    // (a wiped volume, a restart without persistence) heals by itself.
    private static readonly TimeSpan Refresh = TimeSpan.FromMinutes(5);

    private readonly HomeAssistantOptions _options = options.Value;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _announced = [];
    private readonly Dictionary<string, (string Payload, DateTimeOffset At)> _sent = [];

    private IMqttClient? _client;
    private DateTimeOffset _lastFailureLogged = DateTimeOffset.MinValue;

    public async Task PublishAsync(
        Student student,
        Journey journey,
        ArrivalPrediction? prediction,
        RiderInfo? info,
        DateTimeOffset now,
        CancellationToken token)
    {
        if (!_options.Enabled)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(Timeout);

        await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            IMqttClient client = await ConnectAsync(timeout.Token).ConfigureAwait(false);
            string slug = HomeAssistantMessages.Slug(student);

            if (_announced.Add(slug))
            {
                foreach (MqttMessage config in HomeAssistantMessages.Discovery(_options, student))
                {
                    await SendAsync(client, config, timeout.Token).ConfigureAwait(false);
                }

                logger.LogInformation("Announced {Rider}'s bus to Home Assistant", slug);
            }

            await SendIfChangedAsync(client, HomeAssistantMessages.State(_options, student, journey, prediction, info), now, timeout.Token)
                .ConfigureAwait(false);

            if (HomeAssistantMessages.Bus(_options, student, info) is { } bus)
            {
                await SendIfChangedAsync(client, bus, now, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            // Once a quarter of an hour: a broker that is down for a day should
            // not fill the log at the polling rate.
            if (now - _lastFailureLogged > TimeSpan.FromMinutes(15))
            {
                logger.LogWarning(error, "Could not publish to Home Assistant at {Host}:{Port}", _options.Host, _options.Port);
                _lastFailureLogged = now;
            }

            await DropAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IMqttClient> ConnectAsync(CancellationToken token)
    {
        if (_client is { IsConnected: true })
        {
            return _client;
        }

        await DropAsync().ConfigureAwait(false);

        IMqttClient client = new MqttClientFactory().CreateMqttClient();

        // Home Assistant says "online" when it starts. Everything retained
        // survives that, but the discovery configs are re-sent anyway: it is
        // what Home Assistant asks of every discovery client, and it is how a
        // rider whose entities were deleted by hand comes back.
        client.ApplicationMessageReceivedAsync += message =>
        {
            if (message.ApplicationMessage.Topic == $"{_options.DiscoveryPrefix}/status"
                && message.ApplicationMessage.ConvertPayloadToString() == "online")
            {
                _announced.Clear();
                _sent.Clear();
            }

            return Task.CompletedTask;
        };

        string availability = HomeAssistantMessages.AvailabilityTopic(_options);
        MqttClientOptionsBuilder builder = new MqttClientOptionsBuilder()
            .WithTcpServer(_options.Host, _options.Port)
            .WithClientId("whenwillthebus")
            .WithCleanSession(true)
            // Retained, so a worker that dies says so: every entity goes
            // unavailable instead of showing its last bus position forever.
            .WithWillTopic(availability)
            .WithWillPayload("offline")
            .WithWillRetain(true)
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);

        if (!string.IsNullOrEmpty(_options.Username))
        {
            builder = builder.WithCredentials(_options.Username, _options.Password);
        }

        await client.ConnectAsync(builder.Build(), token).ConfigureAwait(false);
        await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder().WithTopicFilter($"{_options.DiscoveryPrefix}/status").Build(),
            token).ConfigureAwait(false);
        await SendAsync(client, new MqttMessage(availability, "online"), token).ConfigureAwait(false);

        // A new connection starts from nothing: the broker may have lost what
        // the last one said.
        _announced.Clear();
        _sent.Clear();
        _client = client;
        logger.LogInformation("Connected to Home Assistant's broker at {Host}:{Port}", _options.Host, _options.Port);
        return client;
    }

    private async Task SendIfChangedAsync(IMqttClient client, MqttMessage message, DateTimeOffset now, CancellationToken token)
    {
        if (_sent.TryGetValue(message.Topic, out var last) && last.Payload == message.Payload && now - last.At < Refresh)
        {
            return;
        }

        await SendAsync(client, message, token).ConfigureAwait(false);
        _sent[message.Topic] = (message.Payload, now);
    }

    private static Task SendAsync(IMqttClient client, MqttMessage message, CancellationToken token) =>
        client.PublishAsync(
            new MqttApplicationMessageBuilder()
                .WithTopic(message.Topic)
                .WithPayload(message.Payload)
                .WithRetainFlag()
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(),
            token);

    private async Task DropAsync()
    {
        if (_client is null)
        {
            return;
        }

        try
        {
            if (_client.IsConnected)
            {
                await _client.DisconnectAsync().ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Already gone; nothing to tidy.
        }

        _client.Dispose();
        _client = null;
    }

    public async ValueTask DisposeAsync()
    {
        // A clean stop sends no will, so say it here.
        if (_client is { IsConnected: true } client)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await SendAsync(client, new MqttMessage(HomeAssistantMessages.AvailabilityTopic(_options), "offline"), timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Shutting down regardless.
            }
        }

        await DropAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
