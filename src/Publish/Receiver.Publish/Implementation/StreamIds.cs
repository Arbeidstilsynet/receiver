namespace Arbeidstilsynet.Receiver.Implementation;

internal static class StreamIds
{
    public const string Start = "0-0";

    public static (ulong Ms, ulong Seq) Parse(string id)
    {
        var parts = id.Split('-');
        return (ulong.Parse(parts[0]), ulong.Parse(parts[1]));
    }

    public static string Next(string id)
    {
        var (ms, seq) = Parse(id);
        return seq < ulong.MaxValue ? $"{ms}-{seq + 1}" : $"{ms + 1}-0";
    }
}
