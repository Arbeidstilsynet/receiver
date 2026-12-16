using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Threading.Channels;
using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Valkey.Glide;

namespace Arbeidstilsynet.Receiver.Implementation;

internal class ReceiverListener(
    IServiceScopeFactory serviceScopeFactory,
    ValkeyConnection valkeyConnection
) : BackgroundService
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
        var deliverySettings = DeliverySettings.From(consumer);

        try
        {
            await valkey.MigratePendingToDeadLetterAsync(
                consumer.ConsumerManifest,
                deliverySettings.RetryMinIdle
            );
        }
        catch (Exception e)
        {
            logger.LogError(
                e,
                "Could not move pending messages of consumer {ConsumerName} to its dead-letter stream. They are retried instead.",
                consumer.ConsumerManifest.ConsumerName
            );
        }

        var _ = apiMeters._meter.CreateObservableUpDownCounter(
            "meldinger_consumer_pending_melding_count",
            () => ObservePendingMessageCount(valkey, consumer.ConsumerManifest, logger),
            "meldinger",
            "Counts the number of meldinger in the consumer's dead-letter queue"
        );

        // Start by getting up to date
        await ReadFromStreamAndTriggerConsumer(
            serviceScopeFactory,
            consumer,
            valkey,
            deliverySettings,
            apiMeters,
            logger
        );

        // Wake up at least once per retry interval, so failed meldinger are retried on time.
        var listeningInterval = Math.Min(
            consumer.PollInterval ?? 10 * 60 * 1000,
            (long)deliverySettings.RetryMinIdle.TotalMilliseconds
        );

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var listeningTimeout = CancellationTokenSource.CreateLinkedTokenSource(
                    stoppingToken
                );
                listeningTimeout.CancelAfter(TimeSpan.FromMilliseconds(listeningInterval));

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
                        deliverySettings,
                        apiMeters,
                        logger
                    );
                }
            }
            catch (OperationCanceledException canceledException)
            {
                if (!stoppingToken.IsCancellationRequested)
                {
                    // Timeout occurred, check for new and failed messages
                    await ReadFromStreamAndTriggerConsumer(
                        serviceScopeFactory,
                        consumer,
                        valkey,
                        deliverySettings,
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

    internal static async Task ReadFromStreamAndTriggerConsumer(
        IServiceScopeFactory scopeFactory,
        IMeldingerConsumer consumer,
        IValkeyConsumer valkey,
        DeliverySettings deliverySettings,
        ApiMeters apiMeters,
        ILogger<ReceiverListener> logger
    )
    {
        using var activity = ReceiverTracer.Source.StartActivity();

        var notifications = await valkey.GetNotificationsAsync(consumer.ConsumerManifest);

        var (acknowledged, _) = await ConsumeAndSettle(
            scopeFactory,
            consumer,
            valkey,
            notifications,
            _ => 1,
            deliverySettings,
            apiMeters,
            logger
        );

        if (notifications.Count > 0)
        {
            logger.LogInformation(
                "We have received {NotificationCount} notifications, where {ProcessedNotificationCount} was handled by a consumer.",
                notifications.Count,
                acknowledged
            );
        }

        await RetryPendingMessages(
            scopeFactory,
            consumer,
            valkey,
            deliverySettings,
            apiMeters,
            logger
        );
    }

    /// <summary>
    /// Retries pending messages that failed (or were abandoned) at least <see cref="DeliverySettings.RetryMinIdle"/> ago.
    /// </summary>
    private static async Task RetryPendingMessages(
        IServiceScopeFactory scopeFactory,
        IMeldingerConsumer consumer,
        IValkeyConsumer valkey,
        DeliverySettings deliverySettings,
        ApiMeters apiMeters,
        ILogger<ReceiverListener> logger
    )
    {
        var cursor = StreamIds.Start;
        do
        {
            var reclaimed = await valkey.ReclaimPendingMessagesAsync(
                consumer.ConsumerManifest,
                deliverySettings.RetryMinIdle,
                cursor
            );
            cursor = reclaimed.NextStartId;
            if (reclaimed.Messages.Count == 0)
            {
                continue;
            }

            long Attempt(MessageId id) => reclaimed.DeliveryCounts.GetValueOrDefault(id, 1);

            // The consumer was stopped while handling the last attempt, so it was never settled.
            var exhausted = reclaimed
                .Messages.Where(kvp => Attempt(kvp.Key) > deliverySettings.MaxAttempts)
                .Select(kvp => new DeadLetter
                {
                    OriginalId = kvp.Key,
                    Payload = JsonSerializer.Serialize(kvp.Value),
                    Attempts = Attempt(kvp.Key) - 1,
                    Reason = DeadLetterReason.MaxAttempts,
                    Error =
                        $"Not acknowledged within {deliverySettings.MaxAttempts} delivery attempts.",
                    OriginalTraceId = kvp.Value.GetInternalTag("rootTraceId"),
                })
                .ToList();
            await DeadLetter(consumer, valkey, exhausted, reclaimed.Messages, apiMeters, logger);

            var retries = reclaimed
                .Messages.Where(kvp => Attempt(kvp.Key) <= deliverySettings.MaxAttempts)
                .ToDictionary();
            foreach (var melding in retries.Values)
            {
                apiMeters.MeldingRetried(melding);
            }
            var (acknowledged, deadLettered) = await ConsumeAndSettle(
                scopeFactory,
                consumer,
                valkey,
                retries,
                Attempt,
                deliverySettings,
                apiMeters,
                logger
            );

            logger.LogInformation(
                "Retried {RetryCount} failed messages for consumer {ConsumerName}: {AcknowledgedCount} succeeded, {DeadLetteredCount} moved to the dead-letter queue.",
                retries.Count,
                consumer.ConsumerManifest.ConsumerName,
                acknowledged,
                deadLettered
            );
        } while (cursor != StreamIds.Start);
    }

    /// <summary>
    /// Consumes the messages, acknowledges successful ones and dead-letters failed ones on their last attempt.
    /// Other failed messages stay pending and are retried later.
    /// </summary>
    private static async Task<(int Acknowledged, int DeadLettered)> ConsumeAndSettle(
        IServiceScopeFactory scopeFactory,
        IMeldingerConsumer consumer,
        IValkeyConsumer valkey,
        Dictionary<MessageId, Melding> messages,
        Func<MessageId, long> attempt,
        DeliverySettings deliverySettings,
        ApiMeters apiMeters,
        ILogger<ReceiverListener> logger
    )
    {
        if (messages.Count == 0)
        {
            return (0, 0);
        }

        var (successful, unsuccessful) = await consumer.ConsumeNotifications(
            scopeFactory,
            messages,
            apiMeters,
            logger
        );

        if (successful.Count > 0)
        {
            _ = await valkey.AcknowledgeMessagesAsync(consumer.ConsumerManifest, successful);
        }

        var deadLetters = unsuccessful
            .Where(e => attempt(e.ValkeyMessageId) >= deliverySettings.MaxAttempts)
            .Select(e => new DeadLetter
            {
                OriginalId = e.ValkeyMessageId,
                Payload = JsonSerializer.Serialize(messages[e.ValkeyMessageId]),
                Attempts = attempt(e.ValkeyMessageId),
                Reason = DeadLetterReason.MaxAttempts,
                Error = e.ExceptionMessage,
                TraceId = e.TraceId,
                OriginalTraceId = e.OriginalTraceId,
            })
            .ToList();
        await DeadLetter(consumer, valkey, deadLetters, messages, apiMeters, logger);

        return (successful.Count, deadLetters.Count);
    }

    private static async Task DeadLetter(
        IMeldingerConsumer consumer,
        IValkeyConsumer valkey,
        List<DeadLetter> deadLetters,
        Dictionary<MessageId, Melding> messages,
        ApiMeters apiMeters,
        ILogger<ReceiverListener> logger
    )
    {
        if (deadLetters.Count == 0)
        {
            return;
        }

        await valkey.DeadLetterAsync(consumer.ConsumerManifest, deadLetters);
        foreach (var deadLetter in deadLetters)
        {
            var melding = messages[deadLetter.OriginalId];
            apiMeters.MeldingDeadLettered(melding, deadLetter.Reason);
            logger.LogWarning(
                "Moved melding {MeldingId} (message {MessageId}) to the dead-letter queue of consumer {ConsumerName} after {Attempts} attempts: {Error}",
                melding.Id,
                deadLetter.OriginalId,
                consumer.ConsumerManifest.ConsumerName,
                deadLetter.Attempts,
                deadLetter.Error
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
            logger.LogWarning(e, "Could not read the dead-letter count from valkey.");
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
                var connectionMultiplexer = await valkeyConnection.GetAsync(stoppingToken);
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
