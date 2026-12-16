using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Valkey.Glide;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Notification;

internal class ValkeyHealthCheck : IHealthCheck
{
    private readonly IServiceProvider _serviceProvider;

    public ValkeyHealthCheck(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            // Resolved lazily: GLIDE throws on connect if valkey is unreachable, and its
            // IsConnected flag does not reflect outages, so ping instead.
            var connectionMultiplexer = _serviceProvider.GetService<IConnectionMultiplexer>();
            if (connectionMultiplexer is null)
            {
                return HealthCheckResult.Healthy("Valkey is not configured.");
            }
            await connectionMultiplexer.GetDatabase().PingAsync();
            return HealthCheckResult.Healthy("Successfully validated valkey connection.");
        }
        catch (Exception e)
        {
            return HealthCheckResult.Degraded("Could not reach valkey db.", e);
        }
    }
}
