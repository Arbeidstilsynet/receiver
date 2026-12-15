namespace Arbeidstilsynet.Receiver.Ports;

/// <summary>
/// Constants shared between the receiver service and its consumers.
/// </summary>
public interface IConstants
{
    /// <summary>
    /// Constants describing the valkey stream that meldinger are published to.
    /// </summary>
    public interface Stream
    {
        /// <summary>
        /// The field name under which a received melding is stored in a stream entry.
        /// </summary>
        public const string MessageKey = "melding-received";

        /// <summary>
        /// The name of the valkey stream meldinger are published to.
        /// </summary>
        public const string StreamName = "meldinger-receiver";
    }

    /// <summary>
    /// Reserved for API route constants of the receiver service.
    /// </summary>
    public interface ApiRoutes { }
}
