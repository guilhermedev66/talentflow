using TalentFlow.Domain.Candidates;

namespace TalentFlow.Domain.Applications;

public enum ApplicationStatus { Active = 1, Withdrawn = 2 }
public enum ApplicationEventType { Applied = 1, Withdrawn = 2 }

/// <summary>
/// A candidate's application to one job. RetainUntil stays NULL (retained) while the job is open and is fixed at closing/archiving + retention. Tenant scoped (OrganizationId is copied from the job on the server).
/// One application per (job, candidate) forever. The snapshot is immutable; what a recruiter SEES is decided at read time
/// (see <see cref="CanShowDetails"/> / <see cref="CanShowContact"/>), the stored history is never rewritten.
/// </summary>
public sealed class JobApplication : ITenantEntity
{
    public const int MaxCoverLetter = ApplicationSnapshotBuilder.MaxCoverLetter;
    public const int MaxWithdrawReason = 300;
    public const int MaxIdempotencyKeyLength = 64;
    public static readonly TimeSpan IdempotencyWindow = TimeSpan.FromHours(24);
    public const int MaxPerCandidatePerDay = 30;

    private JobApplication() { }

    public JobApplication(Guid jobId, Guid organizationId, Guid candidateUserId, string jobTitle, string organizationName,
        string? coverLetter, SnapshotParts snapshot, bool shareDetails, bool shareContact, ResumeFile resume, string? idempotencyKey,
        string? idempotencyBodyHash, DateTimeOffset? retainUntil, DateTimeOffset now)
    {
        if (jobId == Guid.Empty || organizationId == Guid.Empty || candidateUserId == Guid.Empty)
            throw new ArgumentException("Job, organization and candidate are required.");
        if (resume.ScanStatus == ScanStatus.Infected) throw new ApplicationValidationException("resume", "The selected resume cannot be used.");
        if (idempotencyKey is { Length: > MaxIdempotencyKeyLength }) throw new ApplicationValidationException("idempotencyKey", "Idempotency-Key is too long.");
        Id = Guid.NewGuid(); JobId = jobId; OrganizationId = organizationId; CandidateUserId = candidateUserId;
        JobTitleSnapshot = jobTitle; OrganizationNameSnapshot = organizationName;
        Status = ApplicationStatus.Active; AppliedAt = now;
        CoverLetter = coverLetter;
        CoreSnapshot = snapshot.CoreJson; DetailsSnapshot = snapshot.DetailsJson; ContactSnapshot = snapshot.ContactJson;
        ShareProfileDetails = shareDetails; ShareContactInfo = shareContact; ConsentAt = now; ConsentVersion = ApplicationSnapshotBuilder.ConsentVersion;
        ResumeFileId = resume.Id; ResumeSha256 = resume.Sha256; ResumeContentType = resume.ContentType; ResumeSizeBytes = resume.SizeBytes;
        IdempotencyKey = idempotencyKey; IdempotencyBodyHash = idempotencyBodyHash; RetainUntil = retainUntil;
    }

    public Guid Id { get; private set; }
    public Guid JobId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public Guid CandidateUserId { get; private set; }
    public ApplicationStatus Status { get; private set; }
    public DateTimeOffset AppliedAt { get; private set; }
    public DateTimeOffset? WithdrawnAt { get; private set; }
    public string? WithdrawReason { get; private set; }
    public string? CoverLetter { get; private set; }
    public string JobTitleSnapshot { get; private set; } = string.Empty;
    public string OrganizationNameSnapshot { get; private set; } = string.Empty;
    public string CoreSnapshot { get; private set; } = "{}";
    public string? DetailsSnapshot { get; private set; }
    public string? ContactSnapshot { get; private set; }
    public bool ShareProfileDetails { get; private set; }
    public bool ShareContactInfo { get; private set; }
    public DateTimeOffset ConsentAt { get; private set; }
    public string ConsentVersion { get; private set; } = string.Empty;
    public Guid ResumeFileId { get; private set; }
    public string ResumeSha256 { get; private set; } = string.Empty;
    public string ResumeContentType { get; private set; } = string.Empty;
    public long ResumeSizeBytes { get; private set; }
    public DateTimeOffset? RetainUntil { get; private set; }
    public string? IdempotencyKey { get; private set; }
    public string? IdempotencyBodyHash { get; private set; }
    public uint RowVersion { get; private set; }

    public ApplicationEvent NewAppliedEvent() => new(this, ApplicationEventType.Applied, AppliedAt, CandidateUserId);

    /// <summary>True when the same key was used with the same body within the idempotency window.</summary>
    public bool IsReplayOf(string? key, string? bodyHash, DateTimeOffset now) =>
        key is not null && IdempotencyKey == key && now - AppliedAt <= IdempotencyWindow;

    public bool SameBodyAs(string? bodyHash) => string.Equals(IdempotencyBodyHash, bodyHash, StringComparison.Ordinal);

    /// <summary>Withdraws the application. Returns null when it was already withdrawn (idempotent: no new event).</summary>
    public ApplicationEvent? Withdraw(string? reason, DateTimeOffset now)
    {
        if (Status == ApplicationStatus.Withdrawn) return null;
        try { WithdrawReason = TextRules.Optional(reason, "reason", MaxWithdrawReason); }
        catch (CandidateValidationException e) { throw new ApplicationValidationException(e.Field, e.Message); }
        Status = ApplicationStatus.Withdrawn; WithdrawnAt = now;
        return new ApplicationEvent(this, ApplicationEventType.Withdrawn, now, CandidateUserId);
    }

    public void SetRetainUntil(DateTimeOffset value) => RetainUntil = value;
    public bool IsRetained(DateTimeOffset now) => RetainUntil is null || RetainUntil > now;

    /// <summary>
    /// Details are shown to the organization only while the application is Active, the candidate consented AND the profile is currently
    /// VisibleToApplied. The stored snapshot is never rewritten; the profile is NOT read to fill in content, only its visibility flag.
    /// </summary>
    public bool CanShowDetails(ProfileVisibility currentVisibility) =>
        Status == ApplicationStatus.Active && ShareProfileDetails && DetailsSnapshot is not null && currentVisibility == ProfileVisibility.VisibleToApplied;

    /// <summary>Consent and state part of the contact rule only (Active, consented, stored). Recruiter reads must use <see cref="RevealTo"/>.</summary>
    public bool CanShowContact => Status == ApplicationStatus.Active && ShareContactInfo && ContactSnapshot is not null;

    /// <summary>
    /// The ONE place that decides what a recruiter may see of the optional parts, used by every recruiter read.
    /// Details AND contact require: Active, consent, and the profile CURRENTLY being VisibleToApplied. A Private profile or a
    /// withdrawn application hides both; Core and status always remain. Only the visibility flag is read, never the live profile content.
    /// </summary>
    public RecruiterReveal RevealTo(ProfileVisibility currentVisibility) =>
        new(CanShowDetails(currentVisibility), CanShowContact && currentVisibility == ProfileVisibility.VisibleToApplied);
}

public readonly record struct RecruiterReveal(bool Details, bool Contact);

/// <summary>Immutable history row (the DbContext rejects updates and deletes). M5 adds stage movements.</summary>
public sealed class ApplicationEvent : ITenantEntity
{
    private ApplicationEvent() { }

    internal ApplicationEvent(JobApplication application, ApplicationEventType type, DateTimeOffset at, Guid byUserId)
    {
        Id = Guid.NewGuid(); ApplicationId = application.Id; OrganizationId = application.OrganizationId; Type = type; At = at; ByUserId = byUserId;
    }

    public Guid Id { get; private set; }
    public Guid ApplicationId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public ApplicationEventType Type { get; private set; }
    public DateTimeOffset At { get; private set; }
    /// <summary>Never returned to the other side of the relationship.</summary>
    public Guid ByUserId { get; private set; }
}
