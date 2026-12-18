namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.VirusScan;

internal sealed record ScanClean;

internal sealed record VirusFound(string? Virus);

internal sealed record ScanFailed(string? Error);

internal union ScanOutcome(ScanClean, VirusFound, ScanFailed);

internal static class ScanResponseExtensions
{
    extension(ScanResponse response)
    {
        public ScanOutcome ToOutcome() =>
            response.Result switch
            {
                Status.OK => new ScanClean(),
                Status.FOUND => new VirusFound(response.Virus),
                Status.ERROR => new ScanFailed(response.Error),
                _ => new ScanFailed($"Unknown scan status {response.Result}"),
            };
    }
}
