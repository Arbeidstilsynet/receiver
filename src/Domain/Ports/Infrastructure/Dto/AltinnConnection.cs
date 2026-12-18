namespace Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure.Dto;

public record AltinnConnection
{
    public required Guid InternalId { get; init; }
    public required string AltinnAppId { get; init; }

    public required AltinnRegistration Registration { get; init; }
};

/// <summary>
/// The app is stored, but not (yet) registered as an Altinn events subscription.
/// </summary>
public sealed record PendingRegistration;

/// <summary>
/// The app is registered in Altinn under <see cref="SubscriptionId"/>.
/// </summary>
public sealed record ActiveRegistration(int SubscriptionId);

public union AltinnRegistration(PendingRegistration, ActiveRegistration)
{
    public static AltinnRegistration From(int? subscriptionId) =>
        subscriptionId is { } id ? new ActiveRegistration(id) : new PendingRegistration();
}
