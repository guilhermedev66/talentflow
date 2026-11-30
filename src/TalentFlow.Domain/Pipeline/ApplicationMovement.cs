using TalentFlow.Domain.Applications;

namespace TalentFlow.Domain.Pipeline;

/// <summary>Closed lists of professional reasons. Nothing here refers to personal attributes of the candidate.</summary>
public enum ReasonCode
{
    // rejection
    RequirementsNotMet = 1, PositionFilled = 2, CandidateDeclined = 3, OtherJobRelated = 4,
    // skipping a stage forward / correcting backwards
    FastTrack = 10, Correction = 11,
    // reopening a rejection
    Reconsidered = 20, ErrorCorrection = 21
}

public static class ReasonCodes
{
    public static bool IsRejection(ReasonCode code) => code is ReasonCode.RequirementsNotMet or ReasonCode.PositionFilled or ReasonCode.CandidateDeclined or ReasonCode.OtherJobRelated;
    public static bool IsMove(ReasonCode code) => code is ReasonCode.FastTrack or ReasonCode.Correction;
    public static bool IsReopen(ReasonCode code) => code is ReasonCode.Reconsidered or ReasonCode.ErrorCorrection;
}

/// <summary>
/// Rich, internal, IMMUTABLE record of one transition (the DbContext rejects updates and deletes). It holds the ReasonCode,
/// the internal Note and the actor, and is never exposed to the candidate.
/// </summary>
public sealed class ApplicationMovement : ITenantEntity
{
    public const int MaxNote = 500;

    private ApplicationMovement() { }

    internal ApplicationMovement(JobApplication application, Guid? fromStageId, Guid? toStageId, ApplicationStatus fromStatus,
        ApplicationStatus toStatus, Guid byUserId, DateTimeOffset at, ReasonCode? reason, string? note)
    {
        Id = Guid.NewGuid(); ApplicationId = application.Id; JobId = application.JobId; OrganizationId = application.OrganizationId;
        FromStageId = fromStageId; ToStageId = toStageId; FromStatus = fromStatus; ToStatus = toStatus; ByUserId = byUserId; At = at;
        ReasonCode = reason; Note = note;
    }

    public Guid Id { get; private set; }
    public Guid ApplicationId { get; private set; }
    public Guid JobId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public Guid? FromStageId { get; private set; }
    public Guid? ToStageId { get; private set; }
    public ApplicationStatus FromStatus { get; private set; }
    public ApplicationStatus ToStatus { get; private set; }
    public Guid ByUserId { get; private set; }
    public DateTimeOffset At { get; private set; }
    public ReasonCode? ReasonCode { get; private set; }
    public string? Note { get; private set; }
}

/// <summary>What one transition writes: the rich internal movement and the candidate-safe event, in the same transaction.</summary>
public sealed record Transition(ApplicationMovement Movement, ApplicationEvent Event);
