using System.Text.RegularExpressions;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;

namespace TalentFlow.Domain.Interviews;

/// <summary>Raised when interview input breaks a rule. Messages never include the offending value.</summary>
public sealed class InterviewValidationException(string field, string message) : Exception(message)
{
    public string Field { get; } = field;
}

/// <summary>Illegal transition or edit (mapped to 409). <see cref="Code"/> is a stable machine-readable code.</summary>
public sealed class InterviewStateException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public enum InterviewMode { Online = 1, OnSite = 2 }
public enum InterviewStatus { Proposed = 1, Confirmed = 2, DeclinedByCandidate = 3, Cancelled = 4, Completed = 5 }
public enum ParticipantRole { Lead = 1, Panel = 2 }
public enum SlotKind { Candidate = 1, Participant = 2 }

public static class InterviewLimits
{
    public const int MinDurationMinutes = 15, MaxDurationMinutes = 240, MaxParticipants = 6;
    public const int MaxLocation = 200, MaxMeetingUrl = 500;
    public const int MaxOpenPerApplication = 20, MaxTotalPerApplication = 50, MaxOpenPerOrganization = 500, MaxReschedules = 10;
    public static readonly TimeSpan MinLeadTime = TimeSpan.FromHours(1), MaxLeadTime = TimeSpan.FromDays(90);
}

/// <summary>
/// The meeting link of an online interview. Strict on purpose: https only, no credentials, no non-default port, a real DNS name with a
/// non-numeric last label (so every literal, shortened, decimal, octal or hex IP and every IPv6 form is out), no internal suffixes and no
/// punycode labels. The server NEVER performs a network request on it, and it never goes to notifications, audit or logs.
/// </summary>
public static class MeetingUrlRules
{
    private static readonly string[] BlockedSuffixes = [".localhost", ".local", ".internal", ".localdomain", ".lan", ".home", ".corp", ".intranet", ".arpa"];
    private static readonly Regex Label = new("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static string Validate(string? value, string field = "meetingUrl")
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > InterviewLimits.MaxMeetingUrl) throw Bad(field);
        if (text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || TextRules.IsBidiControl(c) || c > 0x7E || c == '\\')) throw Bad(field);   // '\\' is read as '/' by WHATWG browsers (evil.com\\@host): never accepted anywhere
        if (!text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw Bad(field);
        // The authority as WRITTEN (up to the first / ? #): an '@' there is a credentials separator even when the user info is empty
        // ("https://@host"), a classic parser-confusion/phishing shape. System.Uri normalizes it away, so it must be checked on the raw text.
        var authorityEnd = text.IndexOfAny(['/', '?', '#'], "https://".Length);
        if (text.AsSpan("https://".Length, (authorityEnd < 0 ? text.Length : authorityEnd) - "https://".Length).IndexOf('@') >= 0) throw Bad(field);
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.HostNameType != UriHostNameType.Dns || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.Fragment) && uri.Fragment.Length > 200)
            throw Bad(field);
        var host = uri.IdnHost.ToLowerInvariant().TrimEnd('.');
        var labels = host.Split('.');
        if (labels.Length < 2 || labels.Any(l => !Label.IsMatch(l) || l.StartsWith("xn--", StringComparison.Ordinal))) throw Bad(field);
        if (labels[^1].All(char.IsAsciiDigit) || labels.All(l => l.All(char.IsAsciiDigit))) throw Bad(field);
        if (host == "localhost" || BlockedSuffixes.Any(s => host.EndsWith(s, StringComparison.Ordinal))) throw Bad(field);
        return text;
    }

    private static InterviewValidationException Bad(string field) => new(field, $"{field} is invalid.");
}

/// <summary>One scheduled interview of ONE application. UTC only. Terminal states: Cancelled and Completed.</summary>
public sealed class Interview : ITenantEntity
{
    private Interview() { }

    /// <summary>Creates a Proposed interview. The caller already checked the stage, the job status, the limits and the participants.</summary>
    public static Interview Create(JobApplication application, Guid stageId, Guid createdByUserId, DateTimeOffset startsAt, int durationMinutes,
        InterviewMode mode, string? location, string? meetingUrl, DateTimeOffset now)
    {
        if (application.Status != ApplicationStatus.Active) throw new InterviewStateException("application_not_active", "The application is not active.");
        if (createdByUserId == Guid.Empty || stageId == Guid.Empty) throw new ArgumentException("Actor and stage are required.");
        var interview = new Interview
        {
            Id = Guid.NewGuid(), OrganizationId = application.OrganizationId, JobId = application.JobId, ApplicationId = application.Id, StageId = stageId,
            CandidateUserId = application.CandidateUserId, CreatedByUserId = createdByUserId, CreatedAt = now, UpdatedAt = now, Status = InterviewStatus.Proposed
        };
        interview.SetSchedule(startsAt, durationMinutes, mode, location, meetingUrl, now);
        return interview;
    }

    public Guid Id { get; private set; }
    public Guid OrganizationId { get; private set; }
    public Guid JobId { get; private set; }
    public Guid ApplicationId { get; private set; }
    public Guid StageId { get; private set; }
    public Guid CandidateUserId { get; private set; }
    public DateTimeOffset StartsAt { get; private set; }
    public int DurationMinutes { get; private set; }
    public DateTimeOffset EndsAt { get; private set; }
    public InterviewMode Mode { get; private set; }
    public string? Location { get; private set; }
    public string? MeetingUrl { get; private set; }
    public InterviewStatus Status { get; private set; }
    /// <summary>Number of reschedules; part of every notification's dedupe key.</summary>
    public int Version { get; private set; }
    public Guid CreatedByUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? RespondedAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public uint RowVersion { get; private set; }

    public bool IsOpen => Status is InterviewStatus.Proposed or InterviewStatus.Confirmed;
    /// <summary>Where and how are shown to the candidate only while the interview can still happen.</summary>
    public bool ShowsLogistics => IsOpen;

    // ---------------- state machine ----------------
    // Proposed -> Confirmed | DeclinedByCandidate | Cancelled | Proposed (reschedule)
    // Confirmed -> DeclinedByCandidate (before the start) | Cancelled | Completed | Proposed (reschedule)
    // DeclinedByCandidate -> Cancelled | Proposed (reschedule)
    // Cancelled, Completed: terminal.

    /// <summary>Returns false when it was already confirmed (idempotent, nothing to record).</summary>
    public bool Confirm(DateTimeOffset now)
    {
        if (Status == InterviewStatus.Confirmed) return false;
        if (Status != InterviewStatus.Proposed) throw Illegal();
        if (now >= StartsAt) throw new InterviewStateException("interview_past", "The interview already started.");
        Status = InterviewStatus.Confirmed; RespondedAt = now; Touch(now);
        return true;
    }

    /// <summary>Returns false when it was already declined (idempotent). A recusal never rejects the application.</summary>
    public bool Decline(DateTimeOffset now)
    {
        if (Status == InterviewStatus.DeclinedByCandidate) return false;
        if (Status is not (InterviewStatus.Proposed or InterviewStatus.Confirmed)) throw Illegal();
        if (now >= StartsAt) throw new InterviewStateException("interview_past", "The interview already started.");
        Status = InterviewStatus.DeclinedByCandidate; RespondedAt = now; Touch(now);
        return true;
    }

    public void Cancel(DateTimeOffset now)
    {
        if (Status is InterviewStatus.Cancelled or InterviewStatus.Completed) throw Illegal();
        Status = InterviewStatus.Cancelled; CancelledAt = now; Touch(now);
    }

    public void Complete(DateTimeOffset now)
    {
        if (Status != InterviewStatus.Confirmed) throw Illegal();
        if (now < StartsAt) throw new InterviewStateException("interview_not_started", "The interview has not started.");
        Status = InterviewStatus.Completed; CompletedAt = now; Touch(now);
    }

    /// <summary>The state part of a reschedule (409), separate so callers can check it BEFORE parsing the request body (404 -> 428/412 -> 409 -> 400).</summary>
    public void EnsureReschedulable()
    {
        if (Status is InterviewStatus.Cancelled or InterviewStatus.Completed) throw Illegal();
        if (Version >= InterviewLimits.MaxReschedules) throw new InterviewStateException("limit_reached", "Too many reschedules.");
    }

    /// <summary>A new Proposed time: needs a new confirmation. Not for Cancelled/Completed.</summary>
    public void Reschedule(DateTimeOffset startsAt, int durationMinutes, InterviewMode mode, string? location, string? meetingUrl, DateTimeOffset now)
    {
        EnsureReschedulable();
        SetSchedule(startsAt, durationMinutes, mode, location, meetingUrl, now);
        Version++; Status = InterviewStatus.Proposed; RespondedAt = null;
    }

    private void SetSchedule(DateTimeOffset startsAt, int durationMinutes, InterviewMode mode, string? location, string? meetingUrl, DateTimeOffset now)
    {
        if (durationMinutes < InterviewLimits.MinDurationMinutes || durationMinutes > InterviewLimits.MaxDurationMinutes)
            throw new InterviewValidationException("durationMinutes", $"durationMinutes must be between {InterviewLimits.MinDurationMinutes} and {InterviewLimits.MaxDurationMinutes}.");
        var utc = startsAt.ToUniversalTime();
        if (utc < now + InterviewLimits.MinLeadTime || utc > now + InterviewLimits.MaxLeadTime)
            throw new InterviewValidationException("startsAt", "startsAt must be between 1 hour and 90 days from now.");
        if (!Enum.IsDefined(mode)) throw new InterviewValidationException("mode", "mode is invalid.");
        string? cleanLocation = null, cleanUrl = null;
        if (mode == InterviewMode.Online)
        {
            if (!string.IsNullOrWhiteSpace(location)) throw new InterviewValidationException("location", "location is not allowed for an online interview.");
            cleanUrl = MeetingUrlRules.Validate(meetingUrl);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(meetingUrl)) throw new InterviewValidationException("meetingUrl", "meetingUrl is not allowed for an on-site interview.");
            try { cleanLocation = TextRules.Required(location, "location", InterviewLimits.MaxLocation); }
            catch (CandidateValidationException e) { throw new InterviewValidationException(e.Field, e.Message); }
        }
        StartsAt = new DateTimeOffset(utc.UtcDateTime, TimeSpan.Zero);
        DurationMinutes = durationMinutes; EndsAt = StartsAt.AddMinutes(durationMinutes);
        Mode = mode; Location = cleanLocation; MeetingUrl = cleanUrl;
        Touch(now);
    }

    private void Touch(DateTimeOffset now) => UpdatedAt = now > UpdatedAt ? now : UpdatedAt.AddTicks(10);
    private static InterviewStateException Illegal() => new("invalid_transition", "This transition is not allowed.");
}

public sealed class InterviewParticipant : ITenantEntity
{
    private InterviewParticipant() { }

    public InterviewParticipant(Interview interview, Guid userId, ParticipantRole role)
    {
        if (userId == Guid.Empty || !Enum.IsDefined(role)) throw new ArgumentException("Invalid participant.");
        InterviewId = interview.Id; OrganizationId = interview.OrganizationId; UserId = userId; Role = role;
    }

    public Guid InterviewId { get; private set; }
    public Guid UserId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public ParticipantRole Role { get; private set; }
}

/// <summary>
/// One occupied interval of one person (the candidate or an interviewer) INSIDE one organization. A GiST exclusion constraint on
/// (organization, user, time range) for the active rows makes overlaps impossible even under concurrency. Adjacent intervals are fine.
/// The scope is the organization on purpose: another organization can never learn about a candidate's or a member's other commitments.
/// </summary>
public sealed class InterviewSlot : ITenantEntity
{
    private InterviewSlot() { }

    public InterviewSlot(Interview interview, Guid userId, SlotKind kind)
    {
        Id = Guid.NewGuid(); InterviewId = interview.Id; OrganizationId = interview.OrganizationId; UserId = userId; Kind = kind;
        StartsAt = interview.StartsAt; EndsAt = interview.EndsAt; IsActive = true;
    }

    public Guid Id { get; private set; }
    public Guid InterviewId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public Guid UserId { get; private set; }
    public SlotKind Kind { get; private set; }
    public DateTimeOffset StartsAt { get; private set; }
    public DateTimeOffset EndsAt { get; private set; }
    public bool IsActive { get; private set; }
}
