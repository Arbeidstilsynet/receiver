using System.Collections.Concurrent;
using System.Diagnostics;
using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Ports;
using Arbeidstilsynet.Receiver.Ports.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Arbeidstilsynet.Receiver.Implementation;

internal static class ValkeyExtensions
{
    private static readonly TimeSpan MaxGroupCreationRetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Creates the consumer group at the start of the stream if it doesn't exist. The group is only created while
    /// the receiver's stream retention doesn't hold <see cref="IConstants.Stream.GroupCreationLockKey"/>; otherwise
    /// retention could trim entries the new group still needs. Waits for retention to finish if it does.
    /// </summary>
    public static async Task EnsureConsumerGroupExists(
        this Valkey.Glide.IDatabase database,
        string streamName,
        string groupName,
        CancellationToken cancellationToken = default
    )
    {
        var retryDelay = TimeSpan.FromMilliseconds(100);
        while (!await database.ConsumerGroupExists(streamName, groupName))
        {
            var transaction = database.CreateTransaction();
            transaction.AddCondition(
                Valkey.Glide.Condition.KeyNotExists(IConstants.Stream.GroupCreationLockKey)
            );
            var create = transaction.StreamCreateConsumerGroupAsync(
                streamName,
                groupName,
                Valkey.Glide.StreamPosition.Beginning
            );
            try
            {
                if (
                    await ValkeyCommandTracing.Trace("MULTI", streamName, () =>
                        transaction.ExecuteAsync()
                    )
                )
                {
                    await create;
                    return;
                }
            }
            catch (Exception e) when (e.Message.Contains("BUSYGROUP", StringComparison.Ordinal))
            {
                // Another replica created the group meanwhile.
                return;
            }

            await Task.Delay(retryDelay, cancellationToken);
            retryDelay = TimeSpan.FromTicks(
                Math.Min(retryDelay.Ticks * 2, MaxGroupCreationRetryDelay.Ticks)
            );
        }
    }

    private static async Task<bool> ConsumerGroupExists(
        this Valkey.Glide.IDatabase database,
        string streamName,
        string groupName
    ) =>
        await ValkeyCommandTracing.Trace("EXISTS", streamName, () =>
            database.KeyExistsAsync(streamName)
        )
        && (
            await ValkeyCommandTracing.Trace("XINFO GROUPS", streamName, () =>
                database.StreamGroupInfoAsync(streamName)
            )
        ).Any(x => x.Name == groupName);

    /// <summary>
    /// Consumes notifications from a Redis stream and processes them using the provided consumer.
    /// When maxConcurrency > 1, creates per-message DI scopes for parallel processing.
    /// When sequential, uses the provided consumer directly.
    /// <c>onCompleted</c> is called as soon as a melding is consumed, with its failure or null on success, so it can
    /// be acknowledged without waiting for the rest of the batch.
    /// </summary>
    public static async Task<(
        List<MessageId> Successful,
        List<ConsumeFailure> Failures
    )> ConsumeMeldinger(
        this IMeldingerConsumer consumer,
        IServiceScopeFactory scopeFactory,
        Dictionary<MessageId, Melding> notifications,
        ApiMeters apiMeters,
        ILogger logger,
        bool triggeredFromRedrive = false,
        Func<MessageId, ConsumeFailure?, Task>? onCompleted = null,
        CancellationToken cancellationToken = default
    )
    {
        var maxConcurrency = consumer.MaxConcurrency ?? 1;
        var successful = new ConcurrentBag<MessageId>();
        var failures = new ConcurrentBag<ConsumeFailure>();

        try
        {
            await Parallel.ForEachAsync(
                notifications,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = maxConcurrency,
                    CancellationToken = cancellationToken,
                },
                async (kvp, ct) =>
                {
                    // For parallel processing, each message gets its own scope and consumer.
                    // For sequential, reuse the caller-provided consumer directly.
                    using var scope = scopeFactory.CreateScope();
                    var effectiveConsumer =
                        maxConcurrency > 1
                            ? scope.ServiceProvider.GetRequiredService<IMeldingerConsumer>()
                            : consumer;
                    var failure = await effectiveConsumer.ConsumeMelding(
                        kvp,
                        scope.ServiceProvider,
                        apiMeters,
                        logger,
                        triggeredFromRedrive
                    );
                    if (failure is null)
                    {
                        successful.Add(kvp.Key);
                    }
                    else
                    {
                        failures.Add(failure);
                    }
                    if (onCompleted is not null)
                    {
                        await onCompleted(kvp.Key, failure);
                    }
                }
            );
        }
        // Cancellation only stops starting new meldinger; the ones already being consumed have completed.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }

        return (successful.ToList(), failures.ToList());
    }

    /// <returns>The failure, or null if the melding was consumed successfully.</returns>
    private static async Task<ConsumeFailure?> ConsumeMelding(
        this IMeldingerConsumer consumer,
        KeyValuePair<MessageId, Melding> meldingToConsumePair,
        IServiceProvider serviceProvider,
        ApiMeters apiMeters,
        ILogger logger,
        bool triggeredFromRedrive = false
    )
    {
        using var rootActivity = ReceiverTracer.Source.StartActivity(ActivityKind.Consumer);
        var rootActivityId = rootActivity?.Id;
        var (messageId, melding) = meldingToConsumePair;
        var rootTraceParent = triggeredFromRedrive
            ? rootActivityId
            : melding.GetInternalTag("rootTraceParent");
        using var activity = ReceiverTracer.Source.StartActivity(
            $"Consume {melding.ApplicationId} Notification",
            ActivityKind.Internal,
            rootTraceParent
        );
        try
        {
            var meldingerClient = serviceProvider.GetRequiredService<IMeldingerClient>();
            melding = await meldingerClient.GetMelding(melding.Id)
                ?? throw new InvalidOperationException(
                    $"Melding {melding.Id} no longer exists in receiver."
                );
            var consumedAt = DateTime.Now;
            apiMeters.MeldingConsumed(melding, triggeredFromRedrive);
            await consumer.ConsumeMelding(melding);

            // update metrics
            apiMeters.MeldingAcknowledged(melding, triggeredFromRedrive);
            apiMeters.RegisterMeldingDurationFromStart(melding, triggeredFromRedrive);
            apiMeters.RegisterMeldingDurationFromConsumerHook(
                melding,
                consumedAt,
                triggeredFromRedrive
            );
            return null;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Error consuming message with ID {MessageId}", messageId);
            return new ConsumeFailure()
            {
                MessageId = messageId.ToString(),
                MeldingId = melding.Id,
                Error = e.Message,
                TraceId = activity?.TraceId.ToString(),
                OriginalTraceId = meldingToConsumePair.Value.GetInternalTag("rootTraceId"),
            };
        }
    }
}
