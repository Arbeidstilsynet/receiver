using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using StackExchange.Redis;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Test.fixtures;

public class ValkeyFixture : IAsyncLifetime
{
    private const ushort ValkeyPort = 6379;

    private readonly IContainer _valkeyContainer = new ContainerBuilder("valkey/valkey:latest")
        .WithPortBinding(ValkeyPort, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(ValkeyPort))
        .Build();

    public IConnectionMultiplexer ConnectionMultiplexer { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await _valkeyContainer.StartAsync();
        ConnectionMultiplexer = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(
            $"{_valkeyContainer.Hostname}:{_valkeyContainer.GetMappedPublicPort(ValkeyPort)}"
        );
    }

    public async ValueTask DisposeAsync()
    {
        await ConnectionMultiplexer.DisposeAsync();
        await _valkeyContainer.DisposeAsync();
    }
}
