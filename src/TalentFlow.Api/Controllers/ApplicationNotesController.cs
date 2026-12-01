using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Internal notes on an application (never visible to the candidate). Author notes are readable only by their author, not even by an
/// OrganizationAdmin (omitted from lists, 404 by id). Team notes are readable by every active member of the organization.
/// Edit and delete are author-only with If-Match. Audit and logs carry ids only, never the text.
/// </summary>
[Authorize(Policy = "OrganizationRouteMember")]
[Route("api/organizations/{orgId:guid}/jobs/{jobId:guid}/applications/{applicationId:guid}/notes")]
public sealed class ApplicationNotesController(ApplicationDbContext db, TimeProvider time) : FeedbackControllerBase(db, time)
{
    public sealed record NoteRequest(string? Text, string? Visibility);
    public sealed record AuthorInfo(string? DisplayName);
    public sealed record NoteItem(Guid Id, string Text, string Visibility, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, bool IsMine, AuthorInfo Author);

    [HttpGet, EnableRateLimiting("pipeline-read")]
    public async Task<IActionResult> List(Guid orgId, Guid jobId, Guid applicationId, CancellationToken ct)
    {
        var (ctx, error) = await ResolveAsync(orgId, jobId, applicationId, lockShared: false, ct);
        if (ctx is null) return error!;
        var me = UserId();
        var notes = await Db.ApplicationNotes.AsNoTracking()
            .Where(n => n.ApplicationId == applicationId && n.JobId == jobId && n.OrganizationId == orgId
                        && (n.Visibility == NoteVisibility.Team || n.AuthorUserId == me))       // Author notes of others are never listed
            .OrderBy(n => n.CreatedAt).ThenBy(n => n.Id).ToListAsync(ct);
        var names = await DisplayNamesAsync(orgId, notes.Select(n => n.AuthorUserId).Distinct().ToList(), ct);
        return Ok(notes.Select(n => ToItem(n, me, names.GetValueOrDefault(n.AuthorUserId))).ToList());
    }

    [HttpPost, EnableRateLimiting("pipeline-feedback")]
    public async Task<IActionResult> Create(Guid orgId, Guid jobId, Guid applicationId, NoteRequest request, CancellationToken ct)
    {
        var actor = UserId();
        try
        {
            var visibility = JobApiSupport.ParseEnum<NoteVisibility>(request.Visibility, "visibility");
            await using var tx = await Db.Database.BeginTransactionAsync(ct);
            var (ctx, error) = await ResolveAsync(orgId, jobId, applicationId, lockShared: true, ct, hideOwnApplication: false);
            if (ctx is null) return error!;
            if (ctx.Job.Status == JobStatus.Archived) return Conflict("job_archived", "The job is archived.");
            if (await Db.Applications.AnyAsync(a => a.JobId == jobId && a.CandidateUserId == actor, ct)) return Conflict("conflict_of_interest", "This action is not allowed.");

            var now = Time.GetUtcNow();
            var note = new ApplicationNote(ctx.Application, actor, request.Text, visibility, now);
            Db.ApplicationNotes.Add(note);
            Db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "note.created", "ApplicationNote", note.Id.ToString(), Ip()));   // ids only, never the text
            await Db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            Response.Headers.ETag = JobApiSupport.ETag(note.RowVersion);
            return Created($"/api/organizations/{orgId}/jobs/{jobId}/applications/{applicationId}/notes/{note.Id}", ToItem(note, actor, null));
        }
        catch (JobValidationException e) { return Invalid(e.Field, e.Message); }
        catch (ApplicationValidationException e) { return Invalid(e.Field, e.Message); }
        catch (ApplicationStateException) { return Conflict("invalid_state", "The application does not accept notes."); }
    }

    [HttpPut("{noteId:guid}"), EnableRateLimiting("pipeline-feedback")]
    public async Task<IActionResult> Update(Guid orgId, Guid jobId, Guid applicationId, Guid noteId, NoteRequest request, CancellationToken ct)
    {
        var actor = UserId();
        try
        {
            var visibility = JobApiSupport.ParseEnum<NoteVisibility>(request.Visibility, "visibility");
            await using var tx = await Db.Database.BeginTransactionAsync(ct);
            var (ctx, error) = await ResolveAsync(orgId, jobId, applicationId, lockShared: true, ct);
            if (ctx is null) return error!;
            var (note, failure) = await LockOwnNoteAsync(orgId, jobId, applicationId, noteId, actor, ct);
            if (note is null) return failure!;
            if (await Db.Applications.AnyAsync(a => a.JobId == jobId && a.CandidateUserId == actor, ct)) return Conflict("conflict_of_interest", "This action is not allowed.");
            if (ctx.Job.Status == JobStatus.Archived) return Conflict("job_archived", "The job is archived.");

            note.Update(ctx.Application, request.Text, visibility, Time.GetUtcNow());
            Db.AuditEvents.Add(new AuditEvent(Time.GetUtcNow(), actor, orgId, "note.updated", "ApplicationNote", note.Id.ToString(), Ip()));
            try { await Db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The resource has changed."); }
            Response.Headers.ETag = JobApiSupport.ETag(note.RowVersion);
            return Ok(ToItem(note, actor, null));
        }
        catch (JobValidationException e) { return Invalid(e.Field, e.Message); }
        catch (ApplicationValidationException e) { return Invalid(e.Field, e.Message); }
        catch (ApplicationStateException) { return Conflict("invalid_state", "This note cannot be changed that way."); }
    }

    [HttpDelete("{noteId:guid}"), EnableRateLimiting("pipeline-feedback")]
    public async Task<IActionResult> Delete(Guid orgId, Guid jobId, Guid applicationId, Guid noteId, CancellationToken ct)
    {
        var actor = UserId();
        try
        {
            await using var tx = await Db.Database.BeginTransactionAsync(ct);
            var (ctx, error) = await ResolveAsync(orgId, jobId, applicationId, lockShared: true, ct);
            if (ctx is null) return error!;
            var (note, failure) = await LockOwnNoteAsync(orgId, jobId, applicationId, noteId, actor, ct);
            if (note is null) return failure!;
            if (await Db.Applications.AnyAsync(a => a.JobId == jobId && a.CandidateUserId == actor, ct)) return Conflict("conflict_of_interest", "This action is not allowed.");
            if (ctx.Job.Status == JobStatus.Archived) return Conflict("job_archived", "The job is archived.");
            ctx.Application.EnsureCanBeAnnotated();
            Db.ApplicationNotes.Remove(note);
            Db.AuditEvents.Add(new AuditEvent(Time.GetUtcNow(), actor, orgId, "note.deleted", "ApplicationNote", note.Id.ToString(), Ip()));
            try { await Db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The resource has changed."); }
            return NoContent();
        }
        catch (ApplicationStateException) { return Conflict("invalid_state", "The application does not accept notes."); }
    }

    /// <summary>404 (not the author / not in this hierarchy) -> 428/412 (If-Match). Returns the row-locked note on success.</summary>
    private async Task<(ApplicationNote? Note, IActionResult? Failure)> LockOwnNoteAsync(Guid orgId, Guid jobId, Guid applicationId, Guid noteId, Guid actor, CancellationToken ct)
    {
        var note = await Db.ApplicationNotes.FromSqlInterpolated($"""
                SELECT *, xmin FROM "ApplicationNotes" WHERE "Id" = {noteId} AND "ApplicationId" = {applicationId} AND "JobId" = {jobId}
                AND "OrganizationId" = {orgId} AND "AuthorUserId" = {actor} FOR UPDATE
                """).FirstOrDefaultAsync(ct);
        if (note is null) return (null, Missing());                                   // other authors' notes (also Author-only ones) look absent
        var header = Request.Headers.IfMatch.ToString();
        if (string.IsNullOrWhiteSpace(header)) return (null, Problem(statusCode: StatusCodes.Status428PreconditionRequired, title: "If-Match is required."));
        if (!JobApiSupport.TryParseIfMatch(header, out var version) || note.RowVersion != version)
            return (null, Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The resource has changed."));
        return (note, null);
    }

    private static NoteItem ToItem(ApplicationNote n, Guid me, string? displayName) =>
        new(n.Id, n.Text, n.Visibility.ToString(), n.CreatedAt, n.UpdatedAt, n.AuthorUserId == me, new AuthorInfo(displayName));
}
