namespace TalentFlow.Domain.Candidates;

public enum ResumeKind { Pdf = 1, Docx = 2 }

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

    public string ContentType => Kind == ResumeKind.Pdf ? "application/pdf" : "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    /// <summary>Fixed download name; the original file name is never used in headers.</summary>
    public string DownloadFileName => $"resume-{Id:N}.{(Kind == ResumeKind.Pdf ? "pdf" : "docx")}";

    public void SetCurrent(bool value)
    {
        if (DeletedAt is not null) throw new InvalidOperationException("Deleted resume cannot be changed.");
        IsCurrent = value;
    }

    public void Delete(DateTimeOffset now)
    {
        if (DeletedAt is not null) throw new InvalidOperationException("Resume is already deleted.");
        DeletedAt = now; IsCurrent = false;
    }
}
