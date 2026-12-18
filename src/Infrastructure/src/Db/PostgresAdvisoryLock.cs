using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Medallion.Threading.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db;

/// <summary>
/// A session-level Postgres advisory lock (DistributedLock.Postgres). The lock lives on its own connection,
/// so it is released when the handle is disposed or the connection dies with the pod.
/// </summary>
internal class PostgresAdvisoryLock(
    ReceiverDbContext dbContext,
    ILogger<PostgresAdvisoryLock> logger
) : IDistributedLock
{
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);

    private readonly string _connectionString = dbContext.Database.GetConnectionString()!;

    public async Task<IAsyncDisposable> Acquire(
        string name,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        using var activity = Tracer.Source.StartActivity();
        var handle = await new PostgresDistributedLock(
            new PostgresAdvisoryLockKey(name, allowHashing: true),
            _connectionString
        ).AcquireAsync(timeout ?? Timeout, cancellationToken);
        logger.LogDebug("Acquired the distributed lock {LockName}", name);
        return handle;
    }
}
