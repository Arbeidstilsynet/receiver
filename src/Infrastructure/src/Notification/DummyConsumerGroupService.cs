using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure.Dto;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Notification;

/// <summary>
/// Used when no valkey is configured: there are no consumer groups.
/// </summary>
internal class DummyConsumerGroupService : IConsumerGroupService
{
    public Task<ConsumerGroupInfo?> GetGroupInfo(
        string consumerName,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult<ConsumerGroupInfo?>(null);
    }

    public Task CopyGroup(
        string sourceConsumerName,
        string targetConsumerName,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    public Task DeleteGroup(string consumerName, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task<long> CountDeadLetters(
        string consumerName,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult(0L);
    }

    public Task RenameDeadLetterQueue(
        string sourceConsumerName,
        string targetConsumerName,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    public Task<StreamTrimResult> TrimAcknowledged(
        DateTimeOffset olderThan,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult(
            new StreamTrimResult { DeletedCount = 0, BlockingConsumerGroups = [] }
        );
    }
}
