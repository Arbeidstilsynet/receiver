using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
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
