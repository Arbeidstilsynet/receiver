using Arbeidstilsynet.MeldingerReceiver.Domain.Data;

namespace Arbeidstilsynet.Receiver.Implementation.Migrations;

/// <summary>
/// A one-time upgrade step for a consumer, run by the <see cref="ReceiverListener"/> once it is connected to
/// Valkey and before it consumes any meldinger. Implementations track themselves whether they already ran and
/// must be safe to run concurrently from several replicas. A failure is logged and does not stop consuming.
/// </summary>
internal interface IConsumerStartupMigration
{
    Task RunAsync(ConsumerManifest consumerManifest, RetryPolicy retryPolicy);
}
