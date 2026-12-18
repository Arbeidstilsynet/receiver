using System.Diagnostics;
using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Model;
using Arbeidstilsynet.Receiver.Ports;
using Arbeidstilsynet.Receiver.Ports.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Arbeidstilsynet.Receiver.Implementation;

internal class MeldingerRedriver(
    IServiceScopeFactory serviceScopeFactory,
    IValkeyConsumer valkeyConsumer,
    IMeldingerConsumer meldingerConsumer,
    ApiMeters apiMeters,
    ILogger<MeldingerRedriver> logger
) : IMeldingerRedriver
{
    internal TimeSpan LockExpiry { get; init; } = TimeSpan.FromMinutes(1);

    public async Task<Dictionary<string, Melding>> GetDeadLetters()
    {
        if (meldingerConsumer.ConsumerManifest.AppRegistrations is not { Count: > 0 })
        {
            return new Dictionary<string, Melding>();
        }

        return await valkeyConsumer.GetDeadLettersAsync(meldingerConsumer.ConsumerManifest);
    }

    public Task<RedriveResult> RedriveDeadLetters() => Redrive(null);

    public Task<RedriveResult> RedriveDeadLetters(IReadOnlyCollection<string> deadLetterIds)
    {
        ArgumentNullException.ThrowIfNull(deadLetterIds);
        return Redrive(deadLetterIds);
    }

    public async Task<long> DeleteDeadLetters(IReadOnlyCollection<string> deadLetterIds)
    {
        ArgumentNullException.ThrowIfNull(deadLetterIds);
        if (
            meldingerConsumer.ConsumerManifest.AppRegistrations is not { Count: > 0 }
            || deadLetterIds.Count == 0
        )
        {
            return 0;
        }

        return await valkeyConsumer.DeleteDeadLettersAsync(
            meldingerConsumer.ConsumerManifest,
            deadLetterIds
        );
    }

    /// <param name="deadLetterIds">The dead letters to redrive, or null for all of them.</param>
    private async Task<RedriveResult> Redrive(IReadOnlyCollection<MessageId>? deadLetterIds)
    {
        if (
            meldingerConsumer.ConsumerManifest.AppRegistrations is not { Count: > 0 }
            || deadLetterIds is { Count: 0 }
        )
        {
            logger.LogInformation("No dead letters to redrive.");
            return new()
            {
                SuccessfulCount = 0,
                UnsuccessfulCount = 0,
                Failures = [],
            };
        }

        var manifest = meldingerConsumer.ConsumerManifest;
        var lockToken = Guid.NewGuid().ToString("N");
        if (!await valkeyConsumer.TryAcquireRedriveLockAsync(manifest, lockToken, LockExpiry))
        {
            throw new RedriveInProgressException(manifest.ConsumerName);
        }
        using var lockLost = new CancellationTokenSource();
        using var stopRenewing = new CancellationTokenSource();
        var renewing = RenewLockWhileRedriving(lockToken, lockLost, stopRenewing.Token);
        try
        {
            return await RedriveLocked(lockToken, deadLetterIds, lockLost.Token);
        }
        finally
        {
            await stopRenewing.CancelAsync();
            await renewing;
            try
            {
                await valkeyConsumer.ReleaseRedriveLockAsync(manifest, lockToken);
            }
            catch (Exception e)
            {
                // The lock expires by itself; failing here would hide the outcome of the redrive.
                logger.LogWarning(
                    e,
                    "Could not release the redrive lock of consumer {ConsumerName}",
                    manifest.ConsumerName
                );
            }
        }
    }

    /// <summary>
    /// Renews the redrive lock until <paramref name="cancellationToken"/> is cancelled. Cancels
    /// <paramref name="lockLost"/> once the lock is owned by another redrive or may have expired, because it
    /// couldn't be renewed for <see cref="LockExpiry"/>.
    /// </summary>
    private async Task RenewLockWhileRedriving(
        string lockToken,
        CancellationTokenSource lockLost,
        CancellationToken cancellationToken
    )
    {
        var consumerName = meldingerConsumer.ConsumerManifest.ConsumerName;
        var lastRenewal = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(LockExpiry / 3);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    if (
                        await valkeyConsumer.RenewRedriveLockAsync(
                            meldingerConsumer.ConsumerManifest,
                            lockToken,
                            LockExpiry
                        )
                    )
                    {
                        lastRenewal.Restart();
                        continue;
                    }
                    logger.LogWarning(
                        "Lost the redrive lock of consumer {ConsumerName}; stopping the redrive.",
                        consumerName
                    );
                }
                catch (Exception e)
                {
                    logger.LogWarning(
                        e,
                        "Could not renew the redrive lock of consumer {ConsumerName}",
                        consumerName
                    );
                    if (lastRenewal.Elapsed < LockExpiry)
                    {
                        continue;
                    }
                    logger.LogWarning(
                        "The redrive lock of consumer {ConsumerName} may have expired; stopping the redrive.",
                        consumerName
                    );
                }
                await lockLost.CancelAsync();
                return;
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<RedriveResult> RedriveLocked(
        string lockToken,
        IReadOnlyCollection<MessageId>? deadLetterIds,
        CancellationToken lockLost
    )
    {
        var manifest = meldingerConsumer.ConsumerManifest;
        var deadLetters = await valkeyConsumer.GetDeadLettersAsync(manifest);

        if (deadLetterIds is not null)
        {
            var selectedIds = deadLetterIds.ToHashSet();
            deadLetters = deadLetters
                .Where(kvp => selectedIds.Contains(kvp.Key))
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        }

        // Once the lock is lost, no further dead letters are consumed, since another redrive may consume them too.
        var (successful, failures) = await meldingerConsumer.ConsumeMeldinger(
            serviceScopeFactory,
            deadLetters,
            apiMeters,
            logger,
            true,
            cancellationToken: lockLost
        );

        // Only the owner of the lock may delete dead letters: another redrive may still be consuming them.
        if (
            successful.Count != 0
            && (
                lockLost.IsCancellationRequested
                || !await valkeyConsumer.RenewRedriveLockAsync(manifest, lockToken, LockExpiry)
            )
        )
        {
            logger.LogWarning(
                "Lost the redrive lock of consumer {ConsumerName}; keeping {Count} consumed dead letters in the dead-letter queue.",
                manifest.ConsumerName,
                successful.Count
            );
            failures.AddRange(
                successful.Select(id =>
                    NotDeleted(id, deadLetters[id], "Consumed, but kept in the dead-letter queue")
                )
            );
            successful = [];
        }

        var processed = successful.Concat(failures.Select(f => f.MessageId)).ToHashSet();
        failures.AddRange(
            deadLetters
                .Where(kvp => !processed.Contains(kvp.Key))
                .Select(kvp => NotDeleted(kvp.Key, kvp.Value, "Not consumed"))
        );

        if (successful.Count != 0)
        {
            _ = await valkeyConsumer.DeleteDeadLettersAsync(manifest, successful);

            logger.LogInformation(
                "Redrove {Count} dead letters for consumer {ConsumerName}",
                successful.Count,
                manifest.ConsumerName
            );
        }
        return new()
        {
            SuccessfulCount = successful.Count,
            UnsuccessfulCount = failures.Count,
            Failures = failures,
        };
    }

    private static ConsumeFailure NotDeleted(MessageId id, Melding melding, string outcome) =>
        new()
        {
            MessageId = id,
            MeldingId = melding.Id,
            Error = $"{outcome}: the redrive lock was lost.",
        };
}
