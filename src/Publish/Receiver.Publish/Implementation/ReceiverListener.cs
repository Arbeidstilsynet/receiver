using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Valkey.Glide;

namespace Arbeidstilsynet.Receiver.Implementation;

internal class ReceiverListener(IServiceScopeFactory serviceScopeFactory) : BackgroundService
{
    internal TimeSpan InitialConnectRetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    internal TimeSpan MaxConnectRetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var consumer = scope.ServiceProvider.GetRequiredService<IMeldingerConsumer>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<ReceiverListener>>();
        var apiMeters = scope.ServiceProvider.GetRequiredService<ApiMeters>();
        var meldingerClient = scope.ServiceProvider.GetRequiredService<IMeldingerClient>();

        CheckIfConsumerManifestIsValid(consumer.ConsumerManifest);

        try
        {
            await meldingerClient.SubscribeConsumer(consumer.ConsumerManifest);
            logger.LogInformation(
                "Consumer {ConsumerName} was successfully registered for consumer. Listening to the following apps: {AppRegistrations}",
                consumer.ConsumerManifest.ConsumerName,
                consumer.ConsumerManifest.AppRegistrations
            );
        }
        catch (Exception e)
        {
            logger.LogError(
                e,
                "Could not connect subscribe to receiver backend. Is the receiver backend available?"
            );
        }

        var connection = await ConnectToValkeyWithRetry(
            scope.ServiceProvider,
            logger,
            stoppingToken
        );
        if (connection is null)
        {
            logger.LogInformation(
                "ReceiverListener job is stopping before a valkey connection was established."
            );
            return;
        }
        var (valkey, channel) = connection.Value;

        var _ = apiMeters._meter.CreateObservableUpDownCounter(
            "meldinger_consumer_pending_melding_count",
            () => ObservePendingMessageCount(valkey, consumer.ConsumerManifest, logger),
            "meldinger",
            "Counts the number of pending meldinger"
        );

        // Start by getting up to date
        await ReadFromStreamAndTriggerConsumer(
            serviceScopeFactory,
            consumer,
            valkey,
            apiMeters,
            logger
        );

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var listeningTimeout = CancellationTokenSource.CreateLinkedTokenSource(
                    stoppingToken
                );
                listeningTimeout.CancelAfter(consumer.PollInterval ?? 10 * 60 * 1000);

                await foreach (var message in channel.Reader.ReadAllAsync(listeningTimeout.Token))
                {
                    logger.LogInformation(
                        "Received notification for message ID: {MessageId}",
                        message
                    );
                    await ReadFromStreamAndTriggerConsumer(
                        serviceScopeFactory,
                        consumer,
                        valkey,
                        apiMeters,
                        logger
                    );
                }
            }
            catch (OperationCanceledException canceledException)
            {
                if (!stoppingToken.IsCancellationRequested)
                {
                    // Timeout occurred, check for pending messages
                    await ReadFromStreamAndTriggerConsumer(
                        serviceScopeFactory,
                        consumer,
                        valkey,
                        apiMeters,
                        logger
                    );
                }
                else
                {
                    logger.LogInformation(
                        canceledException,
                        "ReceiverListener job is stopping as cancellation was requested."
                    );
                    break;
                }
            }
            catch (Exception e)
            {
                logger.LogError(
                    e,
                    "ReceiverListener job stopped unexpectedly. Is the receiver stream (valkey) available?"
                );
                break;
            }
        }

        channel.Writer.Complete();
    }

    public static void CheckIfConsumerManifestIsValid(ConsumerManifest consumerManifest)
    {
        if (
            string.IsNullOrWhiteSpace(consumerManifest.ConsumerName)
            || consumerManifest.AppRegistrations is not { Count: > 0 }
        )
        {
            throw new ArgumentException(
                "ConsumerManifest must have ConsumerName and at least one AppRegistration.",
                nameof(consumerManifest)
            );
        }

        var invalidAltinnAppRegistrations = consumerManifest
            .AppRegistrations.Where(a =>
                a.MessageSource == MessageSource.Altinn && (a.AppId?.Contains('/') ?? false)
            )
            .ToList();

        if (invalidAltinnAppRegistrations.Count > 0)
        {
            throw new ArgumentException(
                $"Altinn registrations with invalid id detected: {string.Join(" ", invalidAltinnAppRegistrations.Select(a => a.AppId))}. Remove the Altinn org identifier here."
            );
        }
    }

    private static async Task ReadFromStreamAndTriggerConsumer(
        IServiceScopeFactory scopeFactory,
        IMeldingerConsumer consumer,
        IValkeyConsumer valkey,
        ApiMeters apiMeters,
        ILogger<ReceiverListener> logger
    )
    {
        using var activity = ReceiverTracer.Source.StartActivity();

        var totalNotifications = 0;
        var totalAcknowledged = 0;

        var notifications = await valkey.GetNotificationsAsync(consumer.ConsumerManifest);
        totalNotifications += notifications.Count;

        var (messageIdsToAcknowledge, _) = await consumer.ConsumeNotifications(
            scopeFactory,
            notifications,
            apiMeters,
            logger
        );

        if (messageIdsToAcknowledge.Count > 0)
        {
            _ = await valkey.AcknowledgeMessagesAsync(
                consumer.ConsumerManifest,
                messageIdsToAcknowledge
            );
            totalAcknowledged += messageIdsToAcknowledge.Count;
        }

        if (totalNotifications > 0)
        {
            logger.LogInformation(
                "We have received {NotificationCount} notifications, where {ProcessedNotificationCount} was handled by a consumer.",
                totalNotifications,
                totalAcknowledged
            );
        }
    }

    private static IEnumerable<Measurement<long>> ObservePendingMessageCount(
        IValkeyConsumer valkey,
        ConsumerManifest consumerManifest,
        ILogger<ReceiverListener> logger
    )
    {
        try
        {
            // Observable instrument callbacks are synchronous, and GLIDE only offers an async API.
            var count = valkey
                .GetPendingMessageCountAsync(consumerManifest)
                .GetAwaiter()
                .GetResult();
            return
            [
                new Measurement<long>(
                    count,
                    new KeyValuePair<string, object?>("consumerName", consumerManifest.ConsumerName)
                ),
            ];
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not read the pending message count from valkey.");
            return [];
        }
    }

    /// <summary>
    /// Resolves the valkey-backed services and subscribes to the stream channel, retrying with
    /// exponential backoff while valkey is unreachable. Returns null if cancelled first.
    /// </summary>
    private async Task<(
        IValkeyConsumer Valkey,
        Channel<ValkeyValue> Channel
    )?> ConnectToValkeyWithRetry(
        IServiceProvider serviceProvider,
        ILogger<ReceiverListener> logger,
        CancellationToken stoppingToken
    )
    {
        var delay = InitialConnectRetryDelay;
        var attempt = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            attempt++;
            try
            {
                // The IConnectionMultiplexer singleton factory connects on resolve; a failed
                // factory is not cached, so the next attempt retries the connection.
                var connectionMultiplexer =
                    serviceProvider.GetRequiredService<IConnectionMultiplexer>();
                var valkey = serviceProvider.GetRequiredService<IValkeyConsumer>();
                var channel = await CreateSubscriptionWriter(connectionMultiplexer, logger);
                if (attempt > 1)
                {
                    logger.LogInformation(
                        "Connected to valkey after {AttemptCount} attempts.",
                        attempt
                    );
                }
                return (valkey, channel);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(
                    e,
                    "Could not connect to valkey (attempt {AttemptCount}). Retrying in {RetryDelay}.",
                    attempt,
                    delay
                );
            }

            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxConnectRetryDelay.Ticks));
        }

        return null;
    }

    private static async Task<Channel<ValkeyValue>> CreateSubscriptionWriter(
        IConnectionMultiplexer connectionMultiplexer,
        ILogger<ReceiverListener> logger
    )
    {
        var sub = connectionMultiplexer.GetSubscriber();
        var channel = Channel.CreateUnbounded<ValkeyValue>(
            new UnboundedChannelOptions() { SingleWriter = false, SingleReader = true }
        );

        await sub.SubscribeAsync(
            ValkeyChannel.Literal(IConstants.Stream.StreamName),
            (_, meldingId) =>
            {
                if (!channel.Writer.TryWrite(meldingId))
                {
                    logger.LogError(
                        "Failed to write message to channel. MessageId: <{MessageId}>",
                        meldingId
                    );
                }
            }
        );

        return channel;
    }
}

internal static class ReceiverTracer
{
    public static readonly ActivitySource Source = new("AT.Common.MeldingerReceiver");
}
