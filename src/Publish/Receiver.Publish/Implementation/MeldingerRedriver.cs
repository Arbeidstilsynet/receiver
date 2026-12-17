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
        using var stopRenewing = new CancellationTokenSource();
        var renewing = RenewLockWhileRedriving(lockToken, stopRenewing.Token);
        try
        {
            return await RedriveLocked(deadLetterIds);
        }
        finally
        {
            await stopRenewing.CancelAsync();
            await renewing;
            await valkeyConsumer.ReleaseRedriveLockAsync(manifest, lockToken);
        }
    }

    private async Task RenewLockWhileRedriving(
        string lockToken,
        CancellationToken cancellationToken
    )
    {
        using var timer = new PeriodicTimer(LockExpiry / 3);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    if (
                        !await valkeyConsumer.RenewRedriveLockAsync(
                            meldingerConsumer.ConsumerManifest,
                            lockToken,
                            LockExpiry
                        )
                    )
                    {
                        logger.LogWarning(
                            "Lost the redrive lock of consumer {ConsumerName}; another redrive may run concurrently.",
                            meldingerConsumer.ConsumerManifest.ConsumerName
                        );
                        return;
                    }
                }
                catch (Exception e)
                {
                    logger.LogWarning(
                        e,
                        "Could not renew the redrive lock of consumer {ConsumerName}",
                        meldingerConsumer.ConsumerManifest.ConsumerName
                    );
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<RedriveResult> RedriveLocked(IReadOnlyCollection<MessageId>? deadLetterIds)
    {
        var deadLetters = await valkeyConsumer.GetDeadLettersAsync(
            meldingerConsumer.ConsumerManifest
        );

        if (deadLetterIds is not null)
        {
            var selectedIds = deadLetterIds.ToHashSet();
            deadLetters = deadLetters
                .Where(kvp => selectedIds.Contains(kvp.Key))
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        }

        var (successful, failures) = await meldingerConsumer.ConsumeMeldinger(
            serviceScopeFactory,
            deadLetters,
            apiMeters,
            logger,
            true
        );

        if (successful.Count != 0)
        {
            _ = await valkeyConsumer.DeleteDeadLettersAsync(
                meldingerConsumer.ConsumerManifest,
                successful
            );

            logger.LogInformation(
                "Redrove {Count} dead letters for consumer {ConsumerName}",
                successful.Count,
                meldingerConsumer.ConsumerManifest.ConsumerName
            );
        }
        return new()
        {
            SuccessfulCount = successful.Count,
            UnsuccessfulCount = failures.Count,
            Failures = failures,
        };
    }
}
