using TalentFlow.Application.Candidates;

namespace TalentFlow.Infrastructure.Scanning;

/// <summary>Explicit "no scanning" mode for Development/Testing. Uploads are marked Skipped; this scanner never scans anything.</summary>
public sealed class SkippedScanner : IMalwareScanner
{
    public ScannerMode Mode => ScannerMode.Skipped;
    public Task<ScanOutcome> ScanAsync(ReadOnlyMemory<byte> content, CancellationToken ct) => Task.FromResult(ScanOutcome.Unavailable);
}
