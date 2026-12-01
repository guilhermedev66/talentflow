using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Pipeline;

namespace TalentFlow.Domain.Applications;

public enum ApplicationStatus { Active = 1, Withdrawn = 2, Rejected = 3, Hired = 4 }
public enum ApplicationEventType { Applied = 1, Withdrawn = 2, StageChanged = 3, Rejected = 4, Hired = 5, Reopened = 6 }

/// <summary>The part of a stage the state machine needs (id, position and kind).</summary>
public readonly record struct StageRef(Guid Id, int Order, StageKind Kind);

/// <summary>
/// A candidate's application to one job. RetainUntil stays NULL (retained) while the job is open and is fixed at closing/archiving + retention. Tenant scoped (OrganizationId is copied from the job on the server).
/// One application per (job, candidate) forever. The snapshot is immutable; what a recruiter SEES is decided at read time
/// (see <see cref="RevealTo"/>), the stored history is never rewritten.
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
        string? idempotencyBodyHash, DateTimeOffset? retainUntil, Guid currentStageId, DateTimeOffset now)
    {
        if (currentStageId == Guid.Empty) throw new ArgumentException("The initial stage is required.", nameof(currentStageId));
        if (jobId == Guid.Empty || organizationId == Guid.Empty || candidateUserId == Guid.Empty)
            throw new ArgumentException("Job, organization and candidate are required.");
        if (resume.ScanStatus == ScanStatus.Infected) throw new ApplicationValidationException("resume", "The selected resume cannot be used.");
        if (idempotencyKey is { Length: > MaxIdempotencyKeyLength }) throw new ApplicationValidationException("idempotencyKey", "Idempotency-Key is too long.");
        Id = Guid.NewGuid(); JobId = jobId; OrganizationId = organizationId; CandidateUserId = candidateUserId;
        JobTitleSnapshot = jobTitle; OrganizationNameSnapshot = organizationName;
        Status = ApplicationStatus.Active; AppliedAt = now;
        CurrentStageId = currentStageId; StageEnteredAt = now;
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

    /// <summary>True when <paramref name="userId"/> is the candidate who owns this application (recruiter routes must treat it as absent).</summary>
    public bool IsOwnedBy(Guid userId) => CandidateUserId == userId;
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
    /// <summary>Always set on the server (initially the job's Application stage); never accepted from a client.</summary>
    public Guid CurrentStageId { get; private set; }
    public DateTimeOffset StageEnteredAt { get; private set; }
    public int ReopenCount { get; private set; }
    public const int MaxReopens = 2;

    /// <summary>Status exposed to the candidate: Rejected is shown as Closed, with no reason.</summary>
    public string ExternalStatus => Status switch
    {
        ApplicationStatus.Rejected => "Closed",
        ApplicationStatus.Hired => "Hired",
        ApplicationStatus.Withdrawn => "Withdrawn",
        _ => "Active"
    };

    public ApplicationEvent NewAppliedEvent() => new(this, ApplicationEventType.Applied, AppliedAt, CandidateUserId);

    /// <summary>True when the same key was used with the same body within the idempotency window.</summary>
    public bool IsReplayOf(string? key, string? bodyHash, DateTimeOffset now) =>
        key is not null && IdempotencyKey == key && now - AppliedAt <= IdempotencyWindow;

    public bool SameBodyAs(string? bodyHash) => string.Equals(IdempotencyBodyHash, bodyHash, StringComparison.Ordinal);

    /// <summary>
    /// Withdraws the application. Only an Active application can be withdrawn: returns null when it was already Withdrawn (idempotent,
    /// no new event) and throws for Rejected and Hired (terminal states owned by the organization).
    /// </summary>
    public ApplicationEvent? Withdraw(string? reason, DateTimeOffset now)
    {
        if (Status == ApplicationStatus.Withdrawn) return null;
        if (Status != ApplicationStatus.Active) throw new ApplicationStateException("This application can no longer be withdrawn.");
        try { WithdrawReason = TextRules.Optional(reason, "reason", MaxWithdrawReason); }
        catch (CandidateValidationException e) { throw new ApplicationValidationException(e.Field, e.Message); }
        Status = ApplicationStatus.Withdrawn; WithdrawnAt = now;
        return new ApplicationEvent(this, ApplicationEventType.Withdrawn, now, CandidateUserId);
    }

    // ---------------- pipeline (M5): the single source of the state machine ----------------

    /// <summary>
    /// Moves to another stage. Same stage = idempotent (returns null, nothing recorded). Forward by one stage needs no reason; skipping
    /// stages needs a move reason; going back is only allowed by exactly one stage and needs a reason. Hired is NEVER reachable here.
    /// </summary>
    public Transition? MoveTo(StageRef current, StageRef target, ReasonCode? reason, string? note, Guid byUserId, DateTimeOffset now)
    {
        EnsureActive();
        EnsureAt(current);
        if (target.Kind == StageKind.Hired) throw new ApplicationStateException("Hiring is a dedicated action.");
        if (target.Id == current.Id) return null;
        var distance = target.Order - current.Order;
        if (distance < -1) throw new ApplicationStateException("An application can only go back one stage.");
        var needsReason = distance < 0 || distance > 1;
        if (needsReason && (reason is null || !ReasonCodes.IsMove(reason.Value))) throw new ApplicationValidationException("reasonCode", "A valid reason is required for this move.");
        if (reason is { } r && !ReasonCodes.IsMove(r)) throw new ApplicationValidationException("reasonCode", "The reason is not valid for a move.");
        // The reason must match the direction: FastTrack only for skipping ahead (more than one stage), Correction only for going back one.
        if (distance > 1 && reason != ReasonCode.FastTrack) throw new ApplicationValidationException("reasonCode", "Skipping stages requires the FastTrack reason.");
        if (distance == -1 && reason != ReasonCode.Correction) throw new ApplicationValidationException("reasonCode", "Going back requires the Correction reason.");
        return Record(current.Id, target.Id, ApplicationStatus.Active, ApplicationStatus.Active, byUserId, now, reason, note, ApplicationEventType.StageChanged, target.Id, advanceStage: target.Id);
    }

    /// <summary>Rejects from any stage with a closed-list rejection reason (required).</summary>
    public Transition Reject(ReasonCode? reason, string? note, Guid byUserId, DateTimeOffset now)
    {
        EnsureActive();
        if (reason is null || !ReasonCodes.IsRejection(reason.Value)) throw new ApplicationValidationException("reasonCode", "A valid rejection reason is required.");
        return Record(CurrentStageId, CurrentStageId, ApplicationStatus.Active, ApplicationStatus.Rejected, byUserId, now, reason, note, ApplicationEventType.Rejected, null, advanceStage: null);
    }

    /// <summary>Hires: only an Active application whose current stage is Offer, moving it to the Hired stage. Terminal.</summary>
    public Transition Hire(StageRef current, StageRef hired, Guid byUserId, DateTimeOffset now)
    {
        EnsureActive();
        EnsureAt(current);
        if (current.Kind != StageKind.Offer) throw new ApplicationStateException("Only an application at the Offer stage can be hired.");
        if (hired.Kind != StageKind.Hired) throw new ApplicationStateException("The target must be the Hired stage.");
        return Record(current.Id, hired.Id, ApplicationStatus.Active, ApplicationStatus.Hired, byUserId, now, null, null, ApplicationEventType.Hired, hired.Id, advanceStage: hired.Id);
    }

    /// <summary>Reopens a Rejected application at the stage it was in; at most twice, with a reopen reason.</summary>
    public Transition Reopen(ReasonCode? reason, string? note, Guid byUserId, DateTimeOffset now)
    {
        if (Status != ApplicationStatus.Rejected) throw new ApplicationStateException("Only a rejected application can be reopened.");
        if (ReopenCount >= MaxReopens) throw new ApplicationStateException("This application cannot be reopened again.");
        if (reason is null || !ReasonCodes.IsReopen(reason.Value)) throw new ApplicationValidationException("reasonCode", "A valid reopen reason is required.");
        var transition = Record(CurrentStageId, CurrentStageId, ApplicationStatus.Rejected, ApplicationStatus.Active, byUserId, now, reason, note, ApplicationEventType.Reopened, CurrentStageId, advanceStage: null);
        ReopenCount++;
        return transition;
    }

    /// <summary>Evaluations may be created or edited only while the application is Active.</summary>
    public void EnsureCanBeEvaluated()
    {
        if (Status != ApplicationStatus.Active) throw new ApplicationStateException("Evaluations are read-only for this application.");
    }

    /// <summary>Notes are allowed in every state except Withdrawn.</summary>
    public void EnsureCanBeAnnotated()
    {
        if (Status == ApplicationStatus.Withdrawn) throw new ApplicationStateException("Withdrawn applications cannot be annotated.");
    }

    private void EnsureActive()
    {
        if (Status != ApplicationStatus.Active) throw new ApplicationStateException("The application is not active.");
    }

    private void EnsureAt(StageRef current)
    {
        if (current.Id != CurrentStageId) throw new ApplicationStateException("The application is not at the expected stage.");
    }

    private Transition Record(Guid? fromStage, Guid? toStage, ApplicationStatus fromStatus, ApplicationStatus toStatus, Guid byUserId,
        DateTimeOffset now, ReasonCode? reason, string? note, ApplicationEventType eventType, Guid? eventStage, Guid? advanceStage)
    {
        string? cleanNote;
        try { cleanNote = TextRules.Optional(note, "note", ApplicationMovement.MaxNote, multiline: true); }
        catch (CandidateValidationException e) { throw new ApplicationValidationException(e.Field, e.Message); }
        var movement = new ApplicationMovement(this, fromStage, toStage, fromStatus, toStatus, byUserId, now, reason, cleanNote);
        var evt = new ApplicationEvent(this, eventType, now, byUserId, eventStage);
        Status = toStatus;
        if (advanceStage is { } stage) { CurrentStageId = stage; StageEnteredAt = now; }
        return new Transition(movement, evt);
    }

    public void SetRetainUntil(DateTimeOffset value) => RetainUntil = value;
    public bool IsRetained(DateTimeOffset now) => RetainUntil is null || RetainUntil > now;

    /// <summary>Optional parts (details, contact) may be shown only while the application is Active or Hired.</summary>
    private bool ShowsOptionalParts => Status is ApplicationStatus.Active or ApplicationStatus.Hired;

    /// <summary>
    /// The ONE place that decides what a recruiter may see of the optional parts, used by every recruiter read (list, detail, kanban).
    /// Details AND contact require: Active or Hired, the candidate's consent, and the profile CURRENTLY being VisibleToApplied.
    /// Rejected and Withdrawn applications and Private profiles hide both; Core and status always remain. Only the visibility flag
    /// is read, never the live profile content.
    /// </summary>
    public RecruiterReveal RevealTo(ProfileVisibility currentVisibility)
    {
        var visible = ShowsOptionalParts && currentVisibility == ProfileVisibility.VisibleToApplied;
        return new(visible && ShareProfileDetails && DetailsSnapshot is not null, visible && ShareContactInfo && ContactSnapshot is not null);
    }
}

public readonly record struct RecruiterReveal(bool Details, bool Contact);

/// <summary>Immutable, candidate-safe history row (the DbContext rejects updates and deletes): no reason, note or actor is ever exposed.</summary>
public sealed class ApplicationEvent : ITenantEntity
{
    private ApplicationEvent() { }

    internal ApplicationEvent(JobApplication application, ApplicationEventType type, DateTimeOffset at, Guid byUserId, Guid? stageId = null)
    {
        Id = Guid.NewGuid(); ApplicationId = application.Id; OrganizationId = application.OrganizationId; Type = type; At = at; ByUserId = byUserId; StageId = stageId;
    }

    public Guid Id { get; private set; }
    public Guid ApplicationId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public ApplicationEventType Type { get; private set; }
    /// <summary>The destination stage of a stage change (shown to the candidate only if that stage is visible).</summary>
    public Guid? StageId { get; private set; }
    public DateTimeOffset At { get; private set; }
    /// <summary>Never returned to the other side of the relationship.</summary>
    public Guid ByUserId { get; private set; }
}
