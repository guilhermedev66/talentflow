using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TalentFlow.Application.Candidates;
using TalentFlow.Domain;
using TalentFlow.Domain.Candidates;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Storage;

namespace TalentFlow.Infrastructure.Scanning;

/// <summary>
/// Scans Pending resumes (including soft-deleted ones an application still references). Infected files are only marked
/// (quarantine); the binary is retained until the M8 purge. Logs never contain names or content.
/// </summary>
public sealed class ResumeScanService(IServiceScopeFactory scopes, IMalwareScanner scanner, IFileStorage storage, TimeProvider time,
    ILogger<ResumeScanService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    // In-memory backoff: a resume that keeps failing is retried later (5 s, 10 s, 20 s ... capped at 5 min), and does not block the queue head.
    private readonly Dictionary<Guid, DateTimeOffset> _retryAfter = [];

    /// <summary>Number of resumes currently tracked for backoff (diagnostics and tests).</summary>
    public int RetryEntryCount => _retryAfter.Count;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await ScanPendingAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception) { logger.LogWarning("Resume scan iteration failed."); }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    public async Task ScanPendingAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var queries = scope.ServiceProvider.GetRequiredService<CandidateApplicationQueries>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var nowForBackoff = time.GetUtcNow();
        // An expired entry carries no information (a still-pending resume is simply due again; attempts live in the database), so purge it
        // every cycle: a resume that left the queue while backing off (deleted, scanned elsewhere) must not leak its key for the process lifetime.
        foreach (var expired in _retryAfter.Where(kv => kv.Value <= nowForBackoff).Select(kv => kv.Key).ToList()) _retryAfter.Remove(expired);
        var due = (await queries.PendingScanIdsAsync(50, ct)).Where(id => !_retryAfter.TryGetValue(id, out var at) || at <= nowForBackoff).Take(10).ToList();
        foreach (var id in due)
        {
            var target = await queries.ScanTargetAsync(id, ct);
            if (target is null) { _retryAfter.Remove(id); continue; }
            byte[]? bytes = null;
            try
            {
                await using var stream = await storage.OpenReadAsync(target.StorageKey, ct);
                if (stream is not null) bytes = await ReadBoundedAsync(stream, ct);
            }
            catch (StorageException)
            {
                var failedAt = time.GetUtcNow();
                await queries.RecordScanAsync(id, null, null, failedAt, ct);
                BackoffOrForget(id, target.Attempts);
                db.AuditEvents.Add(new AuditEvent(failedAt, null, null, "storage.key_or_format_error", "ResumeFile", id.ToString(), null));
                await db.SaveChangesAsync(ct);
                continue;
            }
            if (bytes is null) { await queries.RecordScanAsync(id, null, null, time.GetUtcNow(), ct); BackoffOrForget(id, target.Attempts); continue; }   // missing/oversized: counts a failure

            var sha = Convert.ToHexString(SHA256.HashData(bytes));
            if (bytes.Length != target.SizeBytes || !string.Equals(sha, target.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                await queries.RecordScanAsync(id, null, null, time.GetUtcNow(), ct);
                BackoffOrForget(id, target.Attempts);
                continue;
            }
            switch (await scanner.ScanAsync(bytes, ct))
            {
                case ScanOutcome.Clean:
                    await queries.RecordScanAsync(id, false, sha, time.GetUtcNow(), ct);
                    _retryAfter.Remove(id);
                    break;
                case ScanOutcome.Infected:
                    await queries.RecordScanAsync(id, true, sha, time.GetUtcNow(), ct);
                    _retryAfter.Remove(id);
                    break;
                case ScanOutcome.Error:
                    await queries.RecordScanAsync(id, null, null, time.GetUtcNow(), ct);
                    BackoffOrForget(id, target.Attempts);
                    break;
                case ScanOutcome.Unavailable:
                    Backoff(id, target.Attempts); // retry later without consuming a scan attempt
                    break;
            }
        }
    }

    private void Backoff(Guid id, int attemptsSoFar) =>
        _retryAfter[id] = time.GetUtcNow() + TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, attemptsSoFar + 1)));

    private void BackoffOrForget(Guid id, int attemptsSoFar)
    {
        if (attemptsSoFar + 1 >= ResumeFile.MaxScanAttempts) _retryAfter.Remove(id);
        else Backoff(id, attemptsSoFar);
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > ClamAvScanner.MaxContentBytes) return null;
            buffer.Write(chunk, 0, n);
        }
        return buffer.ToArray();
    }
}
