namespace Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure.Dto;

public record ConsumerGroupInfo
{
    public required string Name { get; init; }

    /// <summary>
    /// Number of messages delivered to the consumer but not yet acknowledged.
    /// </summary>
    public required long PendingMessageCount { get; init; }

    public string? LastDeliveredId { get; init; }
}
