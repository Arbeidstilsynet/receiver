namespace Arbeidstilsynet.MeldingerReceiver.Domain.Data.Exceptions;

public class ConsumerNotFoundException(string consumerName)
    : Exception($"No consumer registered with name '{consumerName}'.");
