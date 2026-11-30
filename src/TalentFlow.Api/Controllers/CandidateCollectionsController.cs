using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Candidates;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Shared CRUD for the candidate child collections. Every lookup uses the composite predicate (Id, CandidateProfileId) with the
/// profile resolved from the token; mutations run in a transaction holding the profile row lock so limits are race free.
/// </summary>
public abstract class CandidateCollectionController<TEntity, TRequest, TResponse>(ApplicationDbContext db, TimeProvider time, string name, int max)
    : CandidateControllerBase(db, time)
    where TEntity : class
{
    protected abstract IQueryable<TEntity> Ordered(Guid profileId);
    protected abstract Task<TEntity?> FindAsync(Guid id, Guid profileId, CancellationToken ct);
    protected abstract Task<int> CountAsync(Guid profileId, CancellationToken ct);
    protected abstract TEntity Create(Guid profileId, TRequest request);
    protected abstract void Apply(TEntity entity, TRequest request);
    protected abstract Guid IdOf(TEntity entity);
    protected abstract TResponse Map(TEntity entity);
    /// <summary>Case-insensitive duplicate check inside the lock (skills, languages).</summary>
    protected virtual Task<bool> DuplicateAsync(Guid profileId, TRequest request, Guid? exceptId, CancellationToken ct) => Task.FromResult(false);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var profileId = await ProfileIdAsync(ct);
        if (profileId is null) return Missing();
        var items = await Ordered(profileId.Value).AsNoTracking().ToListAsync(ct);
        return Ok(items.Select(Map));
    }

    [HttpPost, EnableRateLimiting("candidate-write")]
    public async Task<IActionResult> Add(TRequest request, CancellationToken ct)
    {
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var profile = await LockProfileAsync(ct);
        if (profile is null) return Missing();
        if (await CountAsync(profile.Id, ct) >= max) return LimitReached(name);
        TEntity entity;
        try { entity = Create(profile.Id, request); }
        catch (CandidateValidationException e) { return Invalid(e); }
        if (await DuplicateAsync(profile.Id, request, null, ct)) return Duplicate();
        Db.Add(entity);
        Audit($"candidate.{name}.created", name, IdOf(entity).ToString());
        try { await Db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateException) { return Duplicate(); }
        return Created($"/api/candidates/me/{name}/{IdOf(entity)}", Map(entity));
    }

    [HttpPut("{id:guid}"), EnableRateLimiting("candidate-write")]
    public async Task<IActionResult> Replace(Guid id, TRequest request, CancellationToken ct)
    {
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var profile = await LockProfileAsync(ct);
        if (profile is null) return Missing();
        var entity = await FindAsync(id, profile.Id, ct);
        if (entity is null) return Missing();
        if (await DuplicateAsync(profile.Id, request, id, ct)) return Duplicate();
        try { Apply(entity, request); }
        catch (CandidateValidationException e) { return Invalid(e); }
        if (await DuplicateAsync(profile.Id, request, id, ct)) return Duplicate();
        Audit($"candidate.{name}.updated", name, id.ToString());
        try { await Db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateException) { return Duplicate(); }
        return Ok(Map(entity));
    }

    [HttpDelete("{id:guid}"), EnableRateLimiting("candidate-write")]
    public async Task<IActionResult> Remove(Guid id, CancellationToken ct)
    {
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var profile = await LockProfileAsync(ct);
        if (profile is null) return Missing();
        var entity = await FindAsync(id, profile.Id, ct);
        if (entity is null) return Missing();
        Db.Remove(entity);
        Audit($"candidate.{name}.deleted", name, id.ToString());
        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return NoContent();
    }

    private IActionResult Duplicate() => Problem(statusCode: StatusCodes.Status409Conflict, title: "Item already exists.");

    protected static T ParseEnum<T>(string? value, string field) where T : struct, Enum =>
        !string.IsNullOrWhiteSpace(value) && !int.TryParse(value, out _) && Enum.TryParse<T>(value, true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new CandidateValidationException(field, $"{field} is invalid.");

    protected static DateOnly RequiredDate(DateOnly? value, string field) =>
        value ?? throw new CandidateValidationException(field, $"{field} is required.");
}

// ---------- education ----------
public sealed record EducationRequest(string? Institution, string? Degree, string? FieldOfStudy, DateOnly? StartDate, DateOnly? EndDate, string? Description);
public sealed record EducationResponse(Guid Id, string Institution, string Degree, string? FieldOfStudy, DateOnly StartDate, DateOnly? EndDate, string? Description);

[Route("api/candidates/me/education")]
public sealed class CandidateEducationController(ApplicationDbContext db, TimeProvider time)
    : CandidateCollectionController<Education, EducationRequest, EducationResponse>(db, time, "education", CandidateProfile.MaxEducation)
{
    protected override IQueryable<Education> Ordered(Guid p) => Db.Educations.Where(x => x.CandidateProfileId == p).OrderByDescending(x => x.StartDate).ThenBy(x => x.Id);
    protected override Task<Education?> FindAsync(Guid id, Guid p, CancellationToken ct) => Db.Educations.SingleOrDefaultAsync(x => x.Id == id && x.CandidateProfileId == p, ct);
    protected override Task<int> CountAsync(Guid p, CancellationToken ct) => Db.Educations.CountAsync(x => x.CandidateProfileId == p, ct);
    protected override Education Create(Guid p, EducationRequest r) =>
        new(p, r.Institution, r.Degree, r.FieldOfStudy, RequiredDate(r.StartDate, "startDate"), r.EndDate, r.Description, Today());
    protected override void Apply(Education e, EducationRequest r) =>
        e.Update(r.Institution, r.Degree, r.FieldOfStudy, RequiredDate(r.StartDate, "startDate"), r.EndDate, r.Description, Today());
    protected override Guid IdOf(Education e) => e.Id;
    protected override EducationResponse Map(Education e) => new(e.Id, e.Institution, e.Degree, e.FieldOfStudy, e.StartDate, e.EndDate, e.Description);
}

// ---------- experiences ----------
public sealed record ExperienceRequest(string? Company, string? Title, string? Location, DateOnly? StartDate, DateOnly? EndDate, string? Description);
public sealed record ExperienceResponse(Guid Id, string Company, string Title, string? Location, DateOnly StartDate, DateOnly? EndDate, string? Description);

[Route("api/candidates/me/experiences")]
public sealed class CandidateExperiencesController(ApplicationDbContext db, TimeProvider time)
    : CandidateCollectionController<WorkExperience, ExperienceRequest, ExperienceResponse>(db, time, "experiences", CandidateProfile.MaxExperiences)
{
    protected override IQueryable<WorkExperience> Ordered(Guid p) => Db.WorkExperiences.Where(x => x.CandidateProfileId == p).OrderByDescending(x => x.StartDate).ThenBy(x => x.Id);
    protected override Task<WorkExperience?> FindAsync(Guid id, Guid p, CancellationToken ct) => Db.WorkExperiences.SingleOrDefaultAsync(x => x.Id == id && x.CandidateProfileId == p, ct);
    protected override Task<int> CountAsync(Guid p, CancellationToken ct) => Db.WorkExperiences.CountAsync(x => x.CandidateProfileId == p, ct);
    protected override WorkExperience Create(Guid p, ExperienceRequest r) =>
        new(p, r.Company, r.Title, r.Location, RequiredDate(r.StartDate, "startDate"), r.EndDate, r.Description, Today());
    protected override void Apply(WorkExperience e, ExperienceRequest r) =>
        e.Update(r.Company, r.Title, r.Location, RequiredDate(r.StartDate, "startDate"), r.EndDate, r.Description, Today());
    protected override Guid IdOf(WorkExperience e) => e.Id;
    protected override ExperienceResponse Map(WorkExperience e) => new(e.Id, e.Company, e.Title, e.Location, e.StartDate, e.EndDate, e.Description);
}

// ---------- certifications ----------
public sealed record CertificationRequest(string? Name, string? Issuer, DateOnly? IssuedOn, DateOnly? ExpiresOn, string? CredentialUrl);
public sealed record CertificationResponse(Guid Id, string Name, string Issuer, DateOnly IssuedOn, DateOnly? ExpiresOn, string? CredentialUrl);

[Route("api/candidates/me/certifications")]
public sealed class CandidateCertificationsController(ApplicationDbContext db, TimeProvider time)
    : CandidateCollectionController<Certification, CertificationRequest, CertificationResponse>(db, time, "certifications", CandidateProfile.MaxCertifications)
{
    protected override IQueryable<Certification> Ordered(Guid p) => Db.Certifications.Where(x => x.CandidateProfileId == p).OrderByDescending(x => x.IssuedOn).ThenBy(x => x.Id);
    protected override Task<Certification?> FindAsync(Guid id, Guid p, CancellationToken ct) => Db.Certifications.SingleOrDefaultAsync(x => x.Id == id && x.CandidateProfileId == p, ct);
    protected override Task<int> CountAsync(Guid p, CancellationToken ct) => Db.Certifications.CountAsync(x => x.CandidateProfileId == p, ct);
    protected override Certification Create(Guid p, CertificationRequest r) =>
        new(p, r.Name, r.Issuer, RequiredDate(r.IssuedOn, "issuedOn"), r.ExpiresOn, r.CredentialUrl, Today());
    protected override void Apply(Certification e, CertificationRequest r) =>
        e.Update(r.Name, r.Issuer, RequiredDate(r.IssuedOn, "issuedOn"), r.ExpiresOn, r.CredentialUrl, Today());
    protected override Guid IdOf(Certification e) => e.Id;
    protected override CertificationResponse Map(Certification e) => new(e.Id, e.Name, e.Issuer, e.IssuedOn, e.ExpiresOn, e.CredentialUrl);
}

// ---------- skills ----------
public sealed record SkillRequest(string? Name);
public sealed record SkillResponse(Guid Id, string Name);

[Route("api/candidates/me/skills")]
public sealed class CandidateSkillsController(ApplicationDbContext db, TimeProvider time)
    : CandidateCollectionController<Skill, SkillRequest, SkillResponse>(db, time, "skills", CandidateProfile.MaxSkills)
{
    protected override IQueryable<Skill> Ordered(Guid p) => Db.Skills.Where(x => x.CandidateProfileId == p).OrderBy(x => x.NormalizedName);
    protected override Task<Skill?> FindAsync(Guid id, Guid p, CancellationToken ct) => Db.Skills.SingleOrDefaultAsync(x => x.Id == id && x.CandidateProfileId == p, ct);
    protected override Task<int> CountAsync(Guid p, CancellationToken ct) => Db.Skills.CountAsync(x => x.CandidateProfileId == p, ct);
    protected override Skill Create(Guid p, SkillRequest r) => new(p, r.Name);
    protected override void Apply(Skill e, SkillRequest r) => e.Update(r.Name);
    protected override Guid IdOf(Skill e) => e.Id;
    protected override SkillResponse Map(Skill e) => new(e.Id, e.Name);
    protected override Task<bool> DuplicateAsync(Guid p, SkillRequest r, Guid? exceptId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(r.Name)) return Task.FromResult(false); // domain validation reports it
        var normalized = TextRules.Normalize(r.Name);
        return Db.Skills.AnyAsync(x => x.CandidateProfileId == p && x.NormalizedName == normalized && (exceptId == null || x.Id != exceptId), ct);
    }
}

// ---------- languages ----------
public sealed record LanguageRequest(string? Language, string? Level);
public sealed record LanguageResponse(Guid Id, string Language, string Level);

[Route("api/candidates/me/languages")]
public sealed class CandidateLanguagesController(ApplicationDbContext db, TimeProvider time)
    : CandidateCollectionController<LanguageProficiency, LanguageRequest, LanguageResponse>(db, time, "languages", CandidateProfile.MaxLanguages)
{
    protected override IQueryable<LanguageProficiency> Ordered(Guid p) => Db.LanguageProficiencies.Where(x => x.CandidateProfileId == p).OrderBy(x => x.NormalizedLanguage);
    protected override Task<LanguageProficiency?> FindAsync(Guid id, Guid p, CancellationToken ct) => Db.LanguageProficiencies.SingleOrDefaultAsync(x => x.Id == id && x.CandidateProfileId == p, ct);
    protected override Task<int> CountAsync(Guid p, CancellationToken ct) => Db.LanguageProficiencies.CountAsync(x => x.CandidateProfileId == p, ct);
    protected override LanguageProficiency Create(Guid p, LanguageRequest r) => new(p, r.Language, ParseEnum<LanguageLevel>(r.Level, "level"));
    protected override void Apply(LanguageProficiency e, LanguageRequest r) => e.Update(r.Language, ParseEnum<LanguageLevel>(r.Level, "level"));
    protected override Guid IdOf(LanguageProficiency e) => e.Id;
    protected override LanguageResponse Map(LanguageProficiency e) => new(e.Id, e.Language, e.Level.ToString());
    protected override Task<bool> DuplicateAsync(Guid p, LanguageRequest r, Guid? exceptId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(r.Language)) return Task.FromResult(false);
        var normalized = TextRules.Normalize(r.Language);
        return Db.LanguageProficiencies.AnyAsync(x => x.CandidateProfileId == p && x.NormalizedLanguage == normalized && (exceptId == null || x.Id != exceptId), ct);
    }
}

// ---------- links ----------
public sealed record LinkRequest(string? Type, string? Url);
public sealed record LinkResponse(Guid Id, string Type, string Url);

[Route("api/candidates/me/links")]
public sealed class CandidateLinksController(ApplicationDbContext db, TimeProvider time)
    : CandidateCollectionController<ProfessionalLink, LinkRequest, LinkResponse>(db, time, "links", CandidateProfile.MaxLinks)
{
    protected override IQueryable<ProfessionalLink> Ordered(Guid p) => Db.ProfessionalLinks.Where(x => x.CandidateProfileId == p).OrderBy(x => x.Type).ThenBy(x => x.Id);
    protected override Task<ProfessionalLink?> FindAsync(Guid id, Guid p, CancellationToken ct) => Db.ProfessionalLinks.SingleOrDefaultAsync(x => x.Id == id && x.CandidateProfileId == p, ct);
    protected override Task<int> CountAsync(Guid p, CancellationToken ct) => Db.ProfessionalLinks.CountAsync(x => x.CandidateProfileId == p, ct);
    protected override ProfessionalLink Create(Guid p, LinkRequest r) => new(p, ParseEnum<LinkType>(r.Type, "type"), r.Url);
    protected override void Apply(ProfessionalLink e, LinkRequest r) => e.Update(ParseEnum<LinkType>(r.Type, "type"), r.Url);
    protected override Guid IdOf(ProfessionalLink e) => e.Id;
    protected override LinkResponse Map(ProfessionalLink e) => new(e.Id, e.Type.ToString(), e.Url);
}
