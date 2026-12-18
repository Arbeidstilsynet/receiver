namespace Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;

/// <summary>
/// A lock shared by all replicas of the receiver.
/// </summary>
public interface IDistributedLock
{
    /// <summary>
    /// Waits until the named lock is acquired. Disposing the result releases it.
    /// </summary>
    /// <param name="name">The lock name, see <see cref="DistributedLockNames"/>.</param>
    /// <param name="timeout">How long to wait for the lock; the adapter's default when null.</param>
    /// <param name="cancellationToken">Cancels waiting for the lock.</param>
    /// <exception cref="TimeoutException">The lock could not be acquired in time.</exception>
    Task<IAsyncDisposable> Acquire(
        string name,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    );
}

public static class DistributedLockNames
{
    /// <summary>
    /// Serializes changes to consumer registrations, their Altinn subscriptions and consumer groups, and
    /// stream retention runs (which read the consumer group state).
    /// </summary>
    public const string Subscriptions = "receiver:subscriptions";

    /// <summary>
    /// Serializes database migrations, which every replica runs on startup.
    /// </summary>
    public const string Migrations = "receiver:migrations";
}
