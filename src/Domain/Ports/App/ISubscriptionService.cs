using Arbeidstilsynet.MeldingerReceiver.Domain.Data;

namespace Arbeidstilsynet.MeldingerReceiver.Domain.Ports.App;

public interface ISubscriptionService
{
    public Task<ConsumerManifest> CreateSubscription(ConsumerManifest request);

    public Task<IList<ConsumerManifest>> GetAllSubscriptions();

    /// <summary>
    /// Removes the consumer registration and its consumer group on the notification stream. Altinn
    /// subscriptions are only removed for apps that no other consumer is registered for.
    /// </summary>
    /// <param name="consumerName">The consumer to delete.</param>
    /// <param name="force">Delete even if the consumer has unacknowledged or dead-lettered messages.</param>
    /// <param name="cancellationToken"></param>
    public Task DeleteSubscription(
        string consumerName,
        bool force,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Renames a consumer, moving its read position, unacknowledged messages and dead-letter queue to the new name.
    /// </summary>
    public Task<ConsumerManifest> RenameSubscription(
        string consumerName,
        string newConsumerName,
        CancellationToken cancellationToken = default
    );

    public Task<int?> GetActiveAltinnSubscriptionId(string altinnAppId);

    public Task<bool> ShouldMeldingForAppIdBeIgnored(MessageSource messageSource, string appId);

    public Task<bool> RetriggerAltinnValidation(int altinnSubscriptionId);
}
