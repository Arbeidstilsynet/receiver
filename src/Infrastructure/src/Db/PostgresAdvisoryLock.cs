using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db;

/// <summary>
/// A session-level Postgres advisory lock held on a dedicated, unpooled connection, so closing the connection
/// (also when the pod dies) always releases the lock.
/// </summary>
internal class PostgresAdvisoryLock(
    ReceiverDbContext dbContext,
    ILogger<PostgresAdvisoryLock> logger
) : IDistributedLock
{
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);

    // Same database as the DbContext, but not its (pooled) connection: the lock must live exactly as long as
    // the dedicated session.
    private readonly string _connectionString = new NpgsqlConnectionStringBuilder(
        dbContext.Database.GetConnectionString()
    )
    {
        Pooling = false,
    }.ConnectionString;

    public async Task<IAsyncDisposable> Acquire(
        string name,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        var wait = timeout ?? Timeout;
        using var activity = Tracer.Source.StartActivity();
        var connection = new NpgsqlConnection(_connectionString);
        try
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken
            );
            timeoutSource.CancelAfter(wait);
            await connection.OpenAsync(timeoutSource.Token);
            await using var command = new NpgsqlCommand(
                "SELECT pg_advisory_lock(hashtextextended(@name, 0))",
                connection
            );
            command.Parameters.AddWithValue("name", name);
            command.CommandTimeout = 0;
            try
            {
                await command.ExecuteNonQueryAsync(timeoutSource.Token);
            }
            catch (Exception e)
                when (e is OperationCanceledException or NpgsqlException
                    && timeoutSource.IsCancellationRequested
                    && !cancellationToken.IsCancellationRequested
                )
            {
                throw new TimeoutException(
                    $"Could not acquire the lock '{name}' within {wait}.",
                    e
                );
            }
            logger.LogDebug("Acquired the distributed lock {LockName}", name);
            return new Releaser(connection, name, logger);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private sealed class Releaser(NpgsqlConnection connection, string name, ILogger logger)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = new NpgsqlCommand(
                    "SELECT pg_advisory_unlock(hashtextextended(@name, 0))",
                    connection
                );
                command.Parameters.AddWithValue("name", name);
                await command.ExecuteNonQueryAsync();
            }
            catch (Exception e)
            {
                // Closing the unpooled connection below ends the session, which releases the lock anyway.
                logger.LogWarning(e, "Could not release the distributed lock {LockName}", name);
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }
}
