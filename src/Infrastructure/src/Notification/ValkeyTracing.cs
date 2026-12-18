using Arbeidstilsynet.MeldingerReceiver.Infrastructure.DependencyInjection;
using Valkey.Glide;
using GlideOpenTelemetry = Valkey.Glide.OpenTelemetry;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Notification;

internal static class ValkeyTracing
{
    // GLIDE exports spans from its native core and can only be initialized once per process.
    public static void Initialize(ValkeyConfiguration configuration)
    {
        if (
            string.IsNullOrWhiteSpace(configuration.TracesEndpoint)
            || GlideOpenTelemetry.IsInitialized()
        )
        {
            return;
        }

        var traces = TracesConfig.CreateBuilder().WithEndpoint(configuration.TracesEndpoint);
        if (configuration.TracesSamplePercentage is { } samplePercentage)
        {
            traces = traces.WithSamplePercentage(samplePercentage);
        }

        GlideOpenTelemetry.Init(
            OpenTelemetryConfig.CreateBuilder().WithTraces(traces.Build()).Build()
        );
    }
}
