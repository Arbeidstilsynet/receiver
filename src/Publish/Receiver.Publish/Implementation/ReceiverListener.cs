using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Threading.Channels;
using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Implementation.Migrations;
using Arbeidstilsynet.Receiver.Ports;
using Arbeidstilsynet.Receiver.Ports.Model;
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
        var retryPolicy = RetryPolicy.From(consumer);

        await RunStartupMigrations(scope.ServiceProvider, consumer, retryPolicy, logger);

        var _ = apiMeters._meter.CreateObservableUpDownCounter(
            "meldinger_consumer_pending_melding_count",
            () => ObserveDeadLetterCount(valkey, consumer.ConsumerManifest, logger),
            "meldinger",
            "Counts the number of meldinger in the consumer's dead-letter queue"
        );

        // Start by getting up to date
        await ProcessNewAndRetries(
            serviceScopeFactory,
            consumer,
            valkey,
            retryPolicy,
            apiMeters,
            logger,
            stoppingToken
        );

        // Wake up at least once per retry interval, so failed meldinger are retried on time.
        var listeningInterval = Math.Min(
            consumer.PollInterval ?? 10 * 60 * 1000,
            (long)retryPolicy.RetryAfter.TotalMilliseconds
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
                    await ProcessNewAndRetries(
                        serviceScopeFactory,
                        consumer,
                        valkey,
                        retryPolicy,
                        apiMeters,
                        logger,
                        stoppingToken
                    );
                }
            }
            catch (OperationCanceledException canceledException)
            {
                if (!stoppingToken.IsCancellationRequested)
                {
                    // Timeout occurred, check for new and failed messages
                    await ProcessNewAndRetries(
                        serviceScopeFactory,
                        consumer,
                        valkey,
                        retryPolicy,
                        apiMeters,
                        logger,
                        stoppingToken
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

    private static async Task RunStartupMigrations(
        IServiceProvider serviceProvider,
        IMeldingerConsumer consumer,
        RetryPolicy retryPolicy,
        ILogger<ReceiverListener> logger
    )
    {
        foreach (var migration in serviceProvider.GetServices<IConsumerStartupMigration>())
        {
            try
            {
                await migration.RunAsync(consumer.ConsumerManifest, retryPolicy);
            }
            catch (Exception e)
            {
                logger.LogError(
                    e,
                    "Startup migration {Migration} failed for consumer {ConsumerName}. It is retried on the next start.",
                    migration.GetType().Name,
                    consumer.ConsumerManifest.ConsumerName
                );
            }
        }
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

    internal static async Task ProcessNewAndRetries(
        IServiceScopeFactory scopeFactory,
        IMeldingerConsumer consumer,
        IValkeyConsumer valkey,
        RetryPolicy retryPolicy,
        ApiMeters apiMeters,
        ILogger<ReceiverListener> logger,
        CancellationToken cancellationToken
    )
    {
        using var activity = ReceiverTracer.Source.StartActivity();

        // An entry's idle time starts when it is read or claimed, so only fetch as many entries as can be processed
        // at once. Otherwise queued entries count against RetryAfter and can be claimed by another replica.
        var batchSize = Math.Max(1, consumer.MaxConcurrency ?? 1);
        var received = 0;
        var acknowledged = 0;
        ReadBatch batch;
        do
        {
            batch = await valkey.ReadNewAsync(consumer.ConsumerManifest, batchSize);
            received += batch.Messages.Count;
            var (batchAcknowledged, _) = await ConsumeAndAcknowledge(
                scopeFactory,
                consumer,
                valkey,
                batch.Messages,
                _ => 1,
                retryPolicy,
                apiMeters,
                logger
            );
            acknowledged += batchAcknowledged;
        } while (batch.HasMore && !cancellationToken.IsCancellationRequested);

        if (received > 0)
        {
            logger.LogInformation(
                "We have received {NotificationCount} notifications, where {ProcessedNotificationCount} was handled by a consumer.",
                received,
                acknowledged
            );
        }

        await ProcessRetries(
            scopeFactory,
            consumer,
            valkey,
            retryPolicy,
            batchSize,
            apiMeters,
            logger,
            cancellationToken
        );
    }

    /// <summary>
    /// Retries pending meldinger that failed (or were abandoned) at least <see cref="RetryPolicy.RetryAfter"/> ago.
    /// </summary>
    private static async Task ProcessRetries(
        IServiceScopeFactory scopeFactory,
        IMeldingerConsumer consumer,
        IValkeyConsumer valkey,
        RetryPolicy retryPolicy,
        int batchSize,
        ApiMeters apiMeters,
        ILogger<ReceiverListener> logger,
        CancellationToken cancellationToken
    )
    {
        var cursor = StreamIds.Start;
        do
        {
            var batch = await valkey.ClaimRetriesAsync(
                consumer.ConsumerManifest,
                retryPolicy.RetryAfter,
                cursor,
                batchSize
            );
            cursor = batch.NextCursor;
            if (batch.Messages.Count == 0)
            {
                continue;
            }

            long Attempt(MessageId id) => batch.DeliveryCounts.GetValueOrDefault(id, 1);

            // The consumer was stopped during the last attempt, so it was neither acknowledged nor moved to the DLQ.
            var outOfAttempts = batch
                .Messages.Where(kvp => Attempt(kvp.Key) > retryPolicy.MaxAttempts)
                .Select(kvp => new DeadLetter
                {
                    OriginalId = kvp.Key,
                    Payload = JsonSerializer.Serialize(kvp.Value),
                    Attempts = Attempt(kvp.Key) - 1,
                    Reason = DeadLetterReason.MaxAttempts,
                    Error = $"Not acknowledged within {retryPolicy.MaxAttempts} delivery attempts.",
                    OriginalTraceId = kvp.Value.GetInternalTag("rootTraceId"),
                })
                .ToList();
            await MoveToDeadLetterQueue(
                consumer,
                valkey,
                outOfAttempts,
                batch.Messages,
                apiMeters,
                logger
            );

            var retries = batch
                .Messages.Where(kvp => Attempt(kvp.Key) <= retryPolicy.MaxAttempts)
                .ToDictionary();
            foreach (var melding in retries.Values)
            {
                apiMeters.MeldingRetried(melding);
            }
            var (acknowledged, movedToDeadLetterQueue) = await ConsumeAndAcknowledge(
                scopeFactory,
                consumer,
                valkey,
                retries,
                Attempt,
                retryPolicy,
                apiMeters,
                logger
            );

            logger.LogInformation(
                "Retried {RetryCount} failed messages for consumer {ConsumerName}: {AcknowledgedCount} succeeded, {MovedToDeadLetterQueueCount} moved to the dead-letter queue.",
                retries.Count,
                consumer.ConsumerManifest.ConsumerName,
                acknowledged,
                movedToDeadLetterQueue
            );
        } while (cursor != StreamIds.Start && !cancellationToken.IsCancellationRequested);
    }

    /// <summary>
    /// Consumes the meldinger. Each one is acknowledged as soon as it succeeds, or moved to the DLQ as soon as its
    /// last attempt fails, so its pending idle time only covers its own processing.
    /// Other failed messages stay pending and are retried later.
    /// </summary>
    private static async Task<(int Acknowledged, int MovedToDeadLetterQueue)> ConsumeAndAcknowledge(
        IServiceScopeFactory scopeFactory,
        IMeldingerConsumer consumer,
        IValkeyConsumer valkey,
        Dictionary<MessageId, Melding> messages,
        Func<MessageId, long> attempt,
        RetryPolicy retryPolicy,
        ApiMeters apiMeters,
        ILogger<ReceiverListener> logger
    )
    {
        if (messages.Count == 0)
        {
            return (0, 0);
        }

        bool IsLastAttempt(MessageId id) => attempt(id) >= retryPolicy.MaxAttempts;

        async Task OnCompleted(MessageId messageId, ConsumeFailure? failure)
        {
            if (failure is null)
            {
                await valkey.AcknowledgeMessageAsync(consumer.ConsumerManifest, messageId);
            }
            else if (IsLastAttempt(messageId))
            {
                DeadLetter deadLetter = new()
                {
                    OriginalId = messageId,
                    Payload = JsonSerializer.Serialize(messages[messageId]),
                    Attempts = attempt(messageId),
                    Reason = DeadLetterReason.MaxAttempts,
                    Error = failure.Error,
                    TraceId = failure.TraceId,
                    OriginalTraceId = failure.OriginalTraceId,
                };
                await MoveToDeadLetterQueue(
                    consumer,
                    valkey,
                    [deadLetter],
                    messages,
                    apiMeters,
                    logger
                );
            }
        }

        var (successful, failures) = await consumer.ConsumeMeldinger(
            scopeFactory,
            messages,
            apiMeters,
            logger,
            onCompleted: OnCompleted
        );

        return (successful.Count, failures.Count(f => IsLastAttempt(f.MessageId)));
    }

    private static async Task MoveToDeadLetterQueue(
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

        await valkey.MoveToDeadLetterQueueAsync(consumer.ConsumerManifest, deadLetters);
        foreach (var deadLetter in deadLetters)
        {
            var melding = messages[deadLetter.OriginalId];
            apiMeters.MeldingMovedToDeadLetterQueue(melding, deadLetter.Reason);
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

    private static IEnumerable<Measurement<long>> ObserveDeadLetterCount(
        IValkeyConsumer valkey,
        ConsumerManifest consumerManifest,
        ILogger<ReceiverListener> logger
    )
    {
        try
        {
            // Observable instrument callbacks are synchronous, and GLIDE only offers an async API.
            var count = valkey.CountDeadLettersAsync(consumerManifest).GetAwaiter().GetResult();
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
            logger.LogWarning(e, "Could not count the dead letters in valkey.");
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
