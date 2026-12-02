namespace TalentFlow.Api.Admin;

/// <summary>
/// Closed list of ORGANIZATIONAL actions an OrganizationAdmin may read. Anything else (auth.*, candidate.*, retention.*, storage.*, candidate-side
/// events such as applying, withdrawing or answering an interview) is never returned, even if it was stored with this organization id.
/// </summary>
public static class AuditAllowlist
{
    public static readonly IReadOnlyList<string> Actions =
    [
        "organization.created",
        "admin.member.role_changed", "admin.member.deactivated", "admin.audit.read",
        "invitation.created", "invitation.revoked", "invitation.accepted",
        "interview.created", "interview.rescheduled",
        "application.resume.downloaded",
        "assessment.questionnaire.created", "assessment.questionnaire.archived", "assessment.version.created", "assessment.version.updated",
        "assessment.version.discarded", "assessment.assigned", "assessment.cancelled", "assessment.answers.read",
        "evaluation.created", "evaluation.updated", "note.created", "note.updated", "note.deleted"
    ];
}
