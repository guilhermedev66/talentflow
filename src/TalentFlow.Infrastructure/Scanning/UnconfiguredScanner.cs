using TalentFlow.Application.Candidates;

namespace TalentFlow.Infrastructure.Scanning;

/// <summary>Fail closed: with no scanner configured files stay Pending and recruiters can download nothing.</summary>
public sealed class UnconfiguredScanner : IMalwareScanner
{
    public ScannerMode Mode => ScannerMode.Unconfigured;
    public Task<ScanOutcome> ScanAsync(ReadOnlyMemory<byte> content, CancellationToken ct) => Task.FromResult(ScanOutcome.Unavailable);
}
