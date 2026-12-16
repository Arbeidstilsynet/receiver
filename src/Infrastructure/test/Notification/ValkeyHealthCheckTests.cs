using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Notification;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Test.fixtures;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Test.Notification;

public class ValkeyHealthCheckTests(ValkeyFixture fixture) : IClassFixture<ValkeyFixture>
{
    [Fact]
    public async Task CheckHealthAsync_WhenValkeyIsUnreachable_IsDegradedAndRecoversOnceReachable()
    {
        var valkeyReachable = false;
        var connection = new ValkeyConnection(() =>
            valkeyReachable
                ? Task.FromResult(fixture.ConnectionMultiplexer)
                : throw new InvalidOperationException("valkey unavailable")
        );
        var sut = new ValkeyHealthCheck(connection);

        var unreachable = await sut.CheckHealthAsync(
            new HealthCheckContext(),
            TestContext.Current.CancellationToken
        );
        valkeyReachable = true;
        var reachable = await sut.CheckHealthAsync(
            new HealthCheckContext(),
            TestContext.Current.CancellationToken
        );

        unreachable.Status.ShouldBe(HealthStatus.Degraded);
        reachable.Status.ShouldBe(HealthStatus.Healthy);
    }
}
