using Arbeidstilsynet.MeldingerReceiver.Domain.Logic.DependencyInjection;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.App;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arbeidstilsynet.MeldingerReceiver.Domain.Logic;

internal class StreamRetentionService(
    IConsumerGroupService consumerGroupService,
    IDistributedLock distributedLock,
    IOptions<DomainConfiguration> domainConfiguration,
    TimeProvider timeProvider,
    ILogger<StreamRetentionService> logger
) : IStreamRetentionService
{
    internal static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(1);

    public async Task<StreamRetentionResult?> ApplyRetention(
        CancellationToken cancellationToken = default
    )
    {
        var retention = domainConfiguration.Value.StreamRetention;
        if (retention is not { } period || period <= TimeSpan.Zero)
        {
            logger.LogDebug("Stream retention is disabled");
            return null;
        }

        using var activity = Tracer.Source.StartActivity();
        IAsyncDisposable subscriptionsLock;
        try
        {
            // Consumer group changes (register, rename, delete) and other retention runs must not interleave with
            // retention. Consumer replicas create their groups without this lock; TrimAcknowledged holds a Valkey lock
            // that blocks their group creation while it reads the group state and trims.
            subscriptionsLock = await distributedLock.Acquire(
                DistributedLockNames.Subscriptions,
                LockTimeout,
                cancellationToken
            );
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "Skipped stream retention: the lock {LockName} was not acquired within {LockTimeout}",
                DistributedLockNames.Subscriptions,
                LockTimeout
            );
            return null;
        }

        await using (subscriptionsLock)
        {
            var olderThan = timeProvider.GetUtcNow() - period;
            var result = await consumerGroupService.TrimAcknowledged(olderThan, cancellationToken);
            logger.LogInformation(
                "Stream retention deleted {DeletedCount} acknowledged entries older than {OlderThan}",
                result.DeletedCount,
                olderThan
            );
            if (result.BlockingConsumerGroups.Count > 0)
            {
                logger.LogWarning(
                    "Consumer groups {@BlockingConsumerGroups} have unacknowledged or undelivered entries older than {OlderThan}, which are kept",
                    result.BlockingConsumerGroups,
                    olderThan
                );
            }
            return new StreamRetentionResult
            {
                DeletedCount = result.DeletedCount,
                BlockingConsumerGroups = result.BlockingConsumerGroups,
            };
        }
    }
}
