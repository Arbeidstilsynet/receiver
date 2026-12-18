using Arbeidstilsynet.MeldingerReceiver.App.WebApi;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.App;
using Quartz;

namespace Arbeidstilsynet.MeldingerReceiver.App.Jobs;

/// <summary>
/// Deletes acknowledged melding notifications older than the configured retention from the stream.
/// </summary>
[DisallowConcurrentExecution]
internal class StreamRetentionJob(
    IStreamRetentionService streamRetentionService,
    ApiMeters apiMeters
) : IJob
{
    public static readonly JobKey Key = new("StreamRetentionJob");

    public async ValueTask Execute(
        IJobExecutionContext context,
        CancellationToken cancellationToken = default
    )
    {
        var result = await streamRetentionService.ApplyRetention(cancellationToken);
        if (result != null)
        {
            apiMeters.StreamRetentionApplied(result);
        }
    }
}
