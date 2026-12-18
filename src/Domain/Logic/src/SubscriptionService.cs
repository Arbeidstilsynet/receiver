using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.MeldingerReceiver.Domain.Data.Exceptions;
using Arbeidstilsynet.MeldingerReceiver.Domain.Logic.DependencyInjection;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.App;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arbeidstilsynet.MeldingerReceiver.Domain.Logic;

internal class SubscriptionService(
    IAltinnRegistrationService altinnService,
    ISubscriptionsRepository subscriptionsRepository,
    IConsumerGroupService consumerGroupService,
    IDistributedLock distributedLock,
    IOptions<DomainConfiguration> domainConfiguration,
    ILogger<SubscriptionService> logger
) : ISubscriptionService
{
    public async Task<ConsumerManifest> CreateSubscription(ConsumerManifest request)
    {
        // Every replica of a consumer registers itself on startup, so registrations for the same consumer race.
        await using var subscriptionsLock = await distributedLock.Acquire(
            DistributedLockNames.Subscriptions
        );
        var existingManifest = await subscriptionsRepository.GetPersistedSubscription(
            request.ConsumerName
        );

        if (existingManifest != null)
        {
            if (!existingManifest.Diff(request))
            {
                return existingManifest;
            }

            // Delete old
            await UnsubscribeAltinnAppsNotUsedByOthers(existingManifest);
            await subscriptionsRepository.DeleteSubscription(existingManifest);
        }

        // Write to db
        var altinnAppsToUpdate = await subscriptionsRepository.CreateSubscription(request);

        // if not, start registering altinn apps first
        foreach (var altinnAppRegistration in altinnAppsToUpdate)
        {
            var altinnSubscription = await altinnService.RegisterAltinnApplication(
                altinnAppRegistration.AltinnAppId
            );
            await subscriptionsRepository.UpdateAltinnSubscriptionId(
                altinnAppRegistration.InternalId,
                altinnSubscription.Id
            );
        }
        return request;
    }

    public async Task DeleteSubscription(
        string consumerName,
        bool force,
        CancellationToken cancellationToken = default
    )
    {
        using var activity = Tracer.Source.StartActivity();
        await using var subscriptionsLock = await distributedLock.Acquire(
            DistributedLockNames.Subscriptions,
            cancellationToken: cancellationToken
        );

        var existingManifest = await subscriptionsRepository.GetPersistedSubscription(consumerName);
        var groupInfo = await consumerGroupService.GetGroupInfo(consumerName, cancellationToken);
        var deadLetterCount = await consumerGroupService.CountDeadLetters(
            consumerName,
            cancellationToken
        );
        var pendingMessageCount = groupInfo?.PendingMessageCount ?? 0;

        if (existingManifest == null && groupInfo == null && deadLetterCount == 0)
        {
            throw new ConsumerNotFoundException(consumerName);
        }

        if ((pendingMessageCount > 0 || deadLetterCount > 0) && !force)
        {
            throw new ConsumerConflictException(
                $"Consumer '{consumerName}' has {pendingMessageCount} unacknowledged message(s) and {deadLetterCount} dead letter(s). Use force=true to delete anyway."
            );
        }

        if (existingManifest != null)
        {
            await UnsubscribeAltinnAppsNotUsedByOthers(existingManifest, cancellationToken);
            await subscriptionsRepository.DeleteSubscription(existingManifest);
        }

        await consumerGroupService.DeleteGroup(consumerName, cancellationToken);

        logger.LogInformation(
            "Deleted consumer {ConsumerName} (force: {Force}, pending messages: {PendingMessageCount}, dead letters: {DeadLetterCount})",
            consumerName,
            force,
            pendingMessageCount,
            deadLetterCount
        );
    }

    public async Task<ConsumerManifest> RenameSubscription(
        string consumerName,
        string newConsumerName,
        CancellationToken cancellationToken = default
    )
    {
        using var activity = Tracer.Source.StartActivity();
        if (string.IsNullOrWhiteSpace(consumerName) || string.IsNullOrWhiteSpace(newConsumerName))
        {
            throw new ArgumentException("Consumer names must not be empty.");
        }
        if (consumerName == newConsumerName)
        {
            throw new ArgumentException("The new consumer name must differ from the current one.");
        }
        await using var subscriptionsLock = await distributedLock.Acquire(
            DistributedLockNames.Subscriptions,
            cancellationToken: cancellationToken
        );

        var existingManifest = await subscriptionsRepository.GetPersistedSubscription(consumerName)
            ?? throw new ConsumerNotFoundException(consumerName);

        if (
            await subscriptionsRepository.GetPersistedSubscription(newConsumerName) != null
            || await consumerGroupService.GetGroupInfo(newConsumerName, cancellationToken) != null
            || await consumerGroupService.CountDeadLetters(newConsumerName, cancellationToken) > 0
        )
        {
            throw new ConsumerConflictException(
                $"A consumer named '{newConsumerName}' already exists."
            );
        }

        await consumerGroupService.CopyGroup(consumerName, newConsumerName, cancellationToken);
        var deadLetterQueueRenamed = false;
        try
        {
            await consumerGroupService.RenameDeadLetterQueue(
                consumerName,
                newConsumerName,
                cancellationToken
            );
            deadLetterQueueRenamed = true;
            await subscriptionsRepository.RenameSubscription(
                consumerName,
                newConsumerName,
                cancellationToken
            );
        }
        catch
        {
            // Rename the dead-letter queue back first; deleting the copied group also deletes its dead-letter queue.
            if (deadLetterQueueRenamed)
            {
                await consumerGroupService.RenameDeadLetterQueue(
                    newConsumerName,
                    consumerName,
                    CancellationToken.None
                );
            }
            await consumerGroupService.DeleteGroup(newConsumerName, CancellationToken.None);
            throw;
        }
        await consumerGroupService.DeleteGroup(consumerName, cancellationToken);

        logger.LogInformation(
            "Renamed consumer {ConsumerName} to {NewConsumerName}",
            consumerName,
            newConsumerName
        );

        return existingManifest with
        {
            ConsumerName = newConsumerName,
        };
    }

    public async Task<int?> GetActiveAltinnSubscriptionId(string altinnAppId)
    {
        var altinnConnection = await subscriptionsRepository.GetActiveAltinnSubscription(
            altinnAppId
        );
        return altinnConnection?.SubscriptionId != null ? altinnConnection.SubscriptionId : null;
    }

    public Task<IList<ConsumerManifest>> GetAllSubscriptions()
    {
        return subscriptionsRepository.GetSubscriptions();
    }

    public async Task<bool> RetriggerAltinnValidation(int altinnSubscriptionId)
    {
        await using var subscriptionsLock = await distributedLock.Acquire(
            DistributedLockNames.Subscriptions
        );
        var existing = await altinnService.GetAltinnRegistrationById(altinnSubscriptionId);
        if (existing == null)
            return false;

        if (existing.Validated)
            return true;

        var altinnConnection =
            await subscriptionsRepository.GetAltinnConnectionByAltinnSubscriptionId(
                altinnSubscriptionId
            );
        if (altinnConnection == null)
            return false;

        var newSubscription = await altinnService.RegisterAltinnApplication(
            altinnConnection.AltinnAppId
        );
        await subscriptionsRepository.UpdateAltinnSubscriptionId(
            altinnConnection.InternalId,
            newSubscription.Id
        );
        return true;
    }

    public async Task<bool> ShouldMeldingForAppIdBeIgnored(
        MessageSource messageSource,
        string appId
    )
    {
        return domainConfiguration.Value.AllowOnlyRegisteredApps
            && (await subscriptionsRepository.GetActiveAppRegistration(messageSource, appId))
                == null;
    }

    private async Task UnsubscribeAltinnAppsNotUsedByOthers(
        ConsumerManifest manifest,
        CancellationToken cancellationToken = default
    )
    {
        foreach (
            var altinnApp in manifest.AppRegistrations.Where(s =>
                s.MessageSource == MessageSource.Altinn
            )
        )
        {
            if (
                await subscriptionsRepository.IsAppRegisteredByOtherConsumer(
                    MessageSource.Altinn,
                    altinnApp.AppId,
                    manifest.ConsumerName,
                    cancellationToken
                )
            )
            {
                logger.LogInformation(
                    "Keeping Altinn subscription for {AppId}, since other consumers are still registered for it.",
                    altinnApp.AppId
                );
                continue;
            }
            await UnsubscribeAltinnApp(altinnApp.AppId);
        }
    }

    private async Task UnsubscribeAltinnApp(string altinnAppId)
    {
        var altinnConnection = await subscriptionsRepository.GetActiveAltinnSubscription(
            altinnAppId
        );
        if (altinnConnection?.SubscriptionId is not { } subscriptionId)
        {
            return;
        }

        var successful = await altinnService.UnsubscribeAltinnApplication(subscriptionId);
        if (successful || !domainConfiguration.Value.RequireAltinnDeletionOnUnsubscribe)
        {
            return;
        }

        // A subscription that no longer exists in Altinn (e.g. removed by an earlier, partially
        // failed attempt) counts as unsubscribed, so retries can continue.
        if (await altinnService.GetAltinnRegistrationById(subscriptionId) == null)
        {
            logger.LogInformation(
                "Altinn subscription {AltinnSubscriptionId} for {AppId} no longer exists, treating it as unsubscribed.",
                subscriptionId,
                altinnAppId
            );
            return;
        }

        throw new ArgumentException(
            $"Could not unsubscribe from altinn subscription with id: {subscriptionId}."
        );
    }
}

file static class Extensions
{
    public static bool Diff(this ConsumerManifest existing, ConsumerManifest incoming)
    {
        return !existing.Equals(incoming);
    }
}
