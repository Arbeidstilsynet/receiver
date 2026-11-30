using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure.Dto;

namespace Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;

public interface ISubscriptionsRepository
{
    public Task<IEnumerable<AltinnConnection>> CreateSubscription(
        ConsumerManifest consumerManifest
    );

    public Task<ConsumerManifest?> GetPersistedSubscription(string consumerName);

    public Task<IList<ConsumerManifest>> GetSubscriptions();

    public Task<AppRegistration?> GetActiveAppRegistration(
        MessageSource messageSource,
        string appId
    );

    public Task DeleteSubscription(ConsumerManifest consumerManifest);

    public Task RenameSubscription(
        string consumerName,
        string newConsumerName,
        CancellationToken cancellationToken = default
    );

    public Task<bool> IsAppRegisteredByOtherConsumer(
        MessageSource messageSource,
        string appId,
        string consumerName,
        CancellationToken cancellationToken = default
    );

    public Task<IEnumerable<AltinnConnection>> GetAllActiveAltinnSubscriptions(
        CancellationToken cancellationToken = default
    );

    public Task<AltinnConnection?> GetActiveAltinnSubscription(string altinnAppId);

    public Task<AltinnConnection?> GetAltinnConnectionByAltinnSubscriptionId(
        int altinnSubscriptionId
    );

    public Task UpdateAltinnSubscriptionId(Guid altinnSubscriptionEntity, int subscriptionId);
}
