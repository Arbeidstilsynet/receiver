namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Notification;

/// <summary>
/// A Valkey stream entry id (<c>&lt;milliseconds&gt;-&lt;sequence&gt;</c>). Ids are ordered by the time the entry was added.
/// </summary>
internal readonly record struct StreamId(ulong Milliseconds, ulong Sequence) : IComparable<StreamId>
{
    public static readonly StreamId Zero = new(0, 0);

    public static StreamId Parse(string id)
    {
        var parts = id.Split('-');
        return new StreamId(ulong.Parse(parts[0]), ulong.Parse(parts[1]));
    }

    /// <summary>
    /// The first id that can be added at <paramref name="timestamp"/>.
    /// </summary>
    public static StreamId FirstAt(DateTimeOffset timestamp) =>
        new((ulong)Math.Max(0, timestamp.ToUnixTimeMilliseconds()), 0);

    public StreamId Next() =>
        Sequence < ulong.MaxValue
            ? this with
            {
                Sequence = Sequence + 1,
            }
            : new(Milliseconds + 1, 0);

    public StreamId Previous() =>
        Sequence > 0
            ? this with
            {
                Sequence = Sequence - 1,
            }
            : new(Milliseconds - 1, ulong.MaxValue);

    public int CompareTo(StreamId other) =>
        (Milliseconds, Sequence).CompareTo((other.Milliseconds, other.Sequence));

    public static bool operator <(StreamId left, StreamId right) => left.CompareTo(right) < 0;

    public static bool operator >(StreamId left, StreamId right) => left.CompareTo(right) > 0;

    public static bool operator <=(StreamId left, StreamId right) => left.CompareTo(right) <= 0;

    public static bool operator >=(StreamId left, StreamId right) => left.CompareTo(right) >= 0;

    public override string ToString() => $"{Milliseconds}-{Sequence}";
}
