namespace TalentFlow.Domain.Candidates;

public enum ResumeKind { Pdf = 1, Docx = 2 }

/// <summary>
/// Malware scan state. Recruiters only download Clean files (or Skipped ones when the environment explicitly runs without a scanner,
/// never in Production). Infected files are quarantined: nobody can download them and they cannot be used to apply.
/// </summary>
public enum ScanStatus { Pending = 1, Clean = 2, Infected = 3, Error = 4, Skipped = 5 }
public enum ResumePurgeStatus { Active = 0, PurgePending = 1 }

/// <summary>Metadata of a private resume binary. StorageKey is a server generated GUID and never derives from the uploaded name.</summary>
public sealed class ResumeFile
{
    public const int MaxActivePerCandidate = 5;
    public const long MaxSizeBytes = 5 * 1024 * 1024;

    private ResumeFile() { }

    public ResumeFile(Guid profileId, string? originalFileName, ResumeKind kind, long sizeBytes, string sha256, DateTimeOffset now, bool isCurrent)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentException("Kind is invalid.", nameof(kind));
        if (sizeBytes is <= 0 or > MaxSizeBytes) throw new CandidateValidationException("file", "File size is not allowed.");
        if (sha256.Length != 64) throw new ArgumentException("Hash must be SHA-256 hex.", nameof(sha256));
        Id = Guid.NewGuid(); CandidateProfileId = profileId; StorageKey = Guid.NewGuid();
        OriginalFileName = TextRules.SanitizeFileName(originalFileName);
        Kind = kind; SizeBytes = sizeBytes; Sha256 = sha256; UploadedAt = now; IsCurrent = isCurrent;
    }

    public Guid Id { get; private set; }
    public Guid CandidateProfileId { get; private set; }
    public string OriginalFileName { get; private set; } = string.Empty;
    public Guid StorageKey { get; private set; }
    public ResumeKind Kind { get; private set; }
    public long SizeBytes { get; private set; }
    public string Sha256 { get; private set; } = string.Empty;
    public DateTimeOffset UploadedAt { get; private set; }
    public bool IsCurrent { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }
    public ScanStatus ScanStatus { get; private set; } = ScanStatus.Pending;
    /// <summary>SHA-256 of the exact bytes that were scanned; the download re-checks the served bytes against it.</summary>
    public string? ScannedSha256 { get; private set; }
    public int ScanAttempts { get; private set; }
    public ResumePurgeStatus PurgeStatus { get; private set; }
    public DateTimeOffset? PurgeLeaseUntil { get; private set; }
    public DateTimeOffset? ScannedAt { get; private set; }
    public const int MaxScanAttempts = 3;

    public string ContentType => Kind == ResumeKind.Pdf ? "application/pdf" : "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    /// <summary>Fixed download name; the original file name is never used in headers.</summary>
    public string DownloadFileName => $"resume-{Id:N}.{(Kind == ResumeKind.Pdf ? "pdf" : "docx")}";

    public void SetCurrent(bool value)
    {
        if (DeletedAt is not null) throw new InvalidOperationException("Deleted resume cannot be changed.");
        IsCurrent = value;
    }

    /// <summary>Explicit "no scanner" mode for Development/Testing only.</summary>
    public void MarkSkipped(DateTimeOffset now)
    {
        ScanStatus = ScanStatus.Skipped; ScannedSha256 = Sha256; ScannedAt = now;
    }

    public void ApplyScanResult(bool infected, string scannedSha256, DateTimeOffset now)
    {
        ScanStatus = infected ? ScanStatus.Infected : ScanStatus.Clean;
        ScannedSha256 = scannedSha256; ScannedAt = now; IsCurrent = infected ? false : IsCurrent;
    }

    /// <summary>Records a failed scan attempt; after <see cref="MaxScanAttempts"/> the status becomes Error (treated as not clean).</summary>
    public void RecordScanFailure(DateTimeOffset now)
    {
        ScanAttempts++;
        if (ScanAttempts >= MaxScanAttempts) { ScanStatus = ScanStatus.Error; ScannedAt = now; }
    }

    /// <summary>Whether a recruiter may download this file. Error, Pending and Infected are never downloadable.</summary>
    public bool IsDownloadableByRecruiter(bool allowSkipped) =>
        ScanStatus == ScanStatus.Clean || (allowSkipped && ScanStatus == ScanStatus.Skipped);

    public void Delete(DateTimeOffset now)
    {
        if (DeletedAt is not null) throw new InvalidOperationException("Resume is already deleted.");
        DeletedAt = now; IsCurrent = false;
    }

    public void MarkPurgePending(DateTimeOffset leaseUntil)
    {
        PurgeStatus = ResumePurgeStatus.PurgePending;
        PurgeLeaseUntil = leaseUntil;
    }
}
