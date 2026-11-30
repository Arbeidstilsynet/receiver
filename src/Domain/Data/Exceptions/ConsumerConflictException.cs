namespace Arbeidstilsynet.MeldingerReceiver.Domain.Data.Exceptions;

/// <summary>
/// Thrown when a consumer operation conflicts with the current state, e.g. the target name is taken,
/// or there are unacknowledged messages.
/// </summary>
public class ConsumerConflictException(string message) : Exception(message);
