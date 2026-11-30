namespace Arbeidstilsynet.Receiver.Model.Request;

/// <summary>
/// Request body for renaming a registered consumer.
/// </summary>
public record RenameConsumerBody
{
    /// <summary>
    /// The new unique name of the consumer application.
    /// </summary>
    public required string NewConsumerName { get; init; }
}
