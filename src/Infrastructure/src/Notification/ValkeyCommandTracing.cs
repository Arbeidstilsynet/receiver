using System.Diagnostics;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Notification;

// TODO(https://github.com/Arbeidstilsynet/receiver/issues/384): Remove once Valkey GLIDE can parent its native spans to the current Activity
// (https://github.com/valkey-io/valkey-glide-csharp/issues/162), and enable
// ValkeyConfiguration.TracesEndpoint instead. Until then GLIDE's own spans start new, unlinked
// traces, so we emit client spans for Valkey commands ourselves.
internal static class ValkeyCommandTracing
{
    public static async Task<T> Trace<T>(string operation, string? target, Func<Task<T>> command)
    {
        using var activity = Tracer.Source.StartActivity(
            target is null ? operation : $"{operation} {target}",
            ActivityKind.Client
        );
        activity?.SetTag("db.system.name", "valkey");
        activity?.SetTag("db.operation.name", operation);
        try
        {
            return await command();
        }
        catch (Exception e)
        {
            activity?.SetStatus(ActivityStatusCode.Error, e.Message);
            activity?.AddException(e);
            throw;
        }
    }
}
