using Valkey.Glide;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Notification;

/// <summary>
/// Owns the shared valkey connection and establishes it on first use. GLIDE throws when valkey is
/// unreachable, so connecting lazily lets the app start without valkey; a failed attempt is not
/// cached, so the next call retries.
/// </summary>
internal sealed class ValkeyConnection(Func<Task<IConnectionMultiplexer>> connect)
    : IAsyncDisposable,
        IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile IConnectionMultiplexer? _multiplexer;

    public ValkeyConnection(string connectionString)
        : this(async () => await ConnectionMultiplexer.ConnectAsync(connectionString)) { }

    public async Task<IConnectionMultiplexer> GetAsync(
        CancellationToken cancellationToken = default
    )
    {
        if (_multiplexer is { } multiplexer)
        {
            return multiplexer;
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            return _multiplexer ??= await connect();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IDatabase> GetDatabaseAsync(CancellationToken cancellationToken = default) =>
        (await GetAsync(cancellationToken)).GetDatabase();

    public async ValueTask DisposeAsync()
    {
        if (_multiplexer is { } multiplexer)
        {
            await multiplexer.DisposeAsync();
        }
        _lock.Dispose();
    }

    public void Dispose()
    {
        _multiplexer?.Dispose();
        _lock.Dispose();
    }
}
