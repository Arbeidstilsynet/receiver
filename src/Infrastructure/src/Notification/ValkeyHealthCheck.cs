using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Notification;

internal class ValkeyHealthCheck(ValkeyConnection valkeyConnection) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            // GLIDE's IsConnected flag does not reflect outages, so ping instead.
            var db = await valkeyConnection.GetDatabaseAsync(cancellationToken);
            await db.PingAsync();
            return HealthCheckResult.Healthy("Successfully validated valkey connection.");
        }
        catch (Exception e)
        {
            return HealthCheckResult.Degraded("Could not reach valkey db.", e);
        }
    }
}
