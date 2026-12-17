using Arbeidstilsynet.Receiver.Ports;

namespace Arbeidstilsynet.Receiver.Implementation;

/// <summary>
/// How often a failing melding is delivered, and how long it stays pending before the next attempt.
/// </summary>
internal record RetryPolicy(int MaxAttempts, TimeSpan RetryAfter)
{
    public const int DefaultMaxAttempts = 3;
    public static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromMinutes(2);

    public static RetryPolicy From(IMeldingerConsumer consumer) =>
        new(
            Math.Max(1, consumer.MaxDeliveryAttempts ?? DefaultMaxAttempts),
            consumer.RetryAfterMilliseconds is { } ms
                ? TimeSpan.FromMilliseconds(Math.Max(1, ms))
                : DefaultRetryAfter
        );
}
