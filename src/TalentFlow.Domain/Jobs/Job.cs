namespace TalentFlow.Domain.Jobs;

/// <summary>A job posting owned by one organization (tenant scoped). There is intentionally no delete: the end of life is Archived.</summary>
public sealed class Job : ITenantEntity
{
    private Job() { }

    public Job(Guid organizationId, Guid createdByUserId, DateTimeOffset now)
    {
        if (organizationId == Guid.Empty) throw new ArgumentException("Organization is required.", nameof(organizationId));
        if (createdByUserId == Guid.Empty) throw new ArgumentException("Creator is required.", nameof(createdByUserId));
        Id = Guid.NewGuid(); OrganizationId = organizationId; CreatedByUserId = createdByUserId;
        Status = JobStatus.Draft; CreatedAt = now; UpdatedAt = now;
    }

    public Guid Id { get; private set; }
    public Guid OrganizationId { get; private set; }
    public Guid CreatedByUserId { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string Description { get; private set; } = string.Empty;
    public string Location { get; private set; } = string.Empty;
    public WorkMode WorkMode { get; private set; }
    public EmploymentType EmploymentType { get; private set; }
    public SeniorityLevel Seniority { get; private set; }
    public decimal? SalaryMin { get; private set; }
    public decimal? SalaryMax { get; private set; }
    public string? Currency { get; private set; }
    public bool ShowSalary { get; private set; }
    public JobStatus Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? PublishedAt { get; private set; }
    public DateTimeOffset? ClosedAt { get; private set; }
    public DateTimeOffset? ClosesAt { get; private set; }
    public uint RowVersion { get; private set; }

    /// <summary>Visible to the public and open for applications: Published and not expired. Evaluated on read, not by a background job.</summary>
    public bool IsOpen(DateTimeOffset now) => Status == JobStatus.Published && (ClosesAt is null || ClosesAt > now);

    /// <summary>
    /// Structural fields (title, location, mode, type, seniority, salary) may only change in Draft or Paused.
    /// </summary>
    public void UpdateStructure(string? title, string? location, WorkMode workMode, EmploymentType employmentType, SeniorityLevel seniority,
        decimal? salaryMin, decimal? salaryMax, string? currency, bool showSalary, DateTimeOffset now)
    {
        if (Status is not (JobStatus.Draft or JobStatus.Paused)) throw new JobStateException("Structural fields can only be edited while the job is Draft or Paused.");
        Title = JobRules.Required(title, "title", JobRules.MaxTitle);
        SensitiveAttributeRules.EnsureNone(Title, "title");
        Location = JobRules.Required(location, "location", JobRules.MaxLocation);
        WorkMode = JobRules.DefinedEnum(workMode, "workMode");
        EmploymentType = JobRules.DefinedEnum(employmentType, "employmentType");
        Seniority = JobRules.DefinedEnum(seniority, "seniority");
        (SalaryMin, SalaryMax, Currency) = JobRules.Salary(salaryMin, salaryMax, currency, showSalary);
        ShowSalary = showSalary;
        Advance(now);
    }

    /// <summary>Description and closing date may be edited in Draft, Published and Paused (not once Closed or Archived).</summary>
    public void UpdateContent(string? description, DateTimeOffset? closesAt, DateTimeOffset now)
    {
        if (Status is JobStatus.Closed or JobStatus.Archived) throw new JobStateException("A closed or archived job cannot be edited.");
        var text = JobRules.Required(description, "description", JobRules.MaxDescription, multiline: true);
        SensitiveAttributeRules.EnsureNone(text, "description");
        if (closesAt is not null && closesAt <= now && Status != JobStatus.Draft) throw new JobValidationException("closesAt", "closesAt must be in the future.");
        Description = text;
        ClosesAt = closesAt;
        Advance(now);
    }

    /// <summary>Applies a lifecycle transition and returns the history row. Publishing/resuming requires at least one requirement.</summary>
    public JobStatusHistory TransitionTo(JobStatus to, Guid byUserId, DateTimeOffset now, int requirementCount, string? reason)
    {
        if (!JobStateMachine.CanTransition(Status, to)) throw new JobStateException($"Transition {Status} -> {to} is not allowed.");
        if (to == JobStatus.Published)
        {
            if (string.IsNullOrWhiteSpace(Title) || string.IsNullOrWhiteSpace(Description) || string.IsNullOrWhiteSpace(Location))
                throw new JobValidationException("job", "Title, description and location are required to publish.");
            if (requirementCount < 1) throw new JobValidationException("requirements", "At least one requirement is required to publish.");
            if (ClosesAt is not null && ClosesAt <= now) throw new JobValidationException("closesAt", "closesAt must be in the future.");
        }
        var from = Status;
        var note = JobRules.Optional(reason, "reason", JobRules.MaxReason);
        Status = to; Advance(now);
        if (to == JobStatus.Published) PublishedAt ??= now;
        if (to is JobStatus.Closed) ClosedAt = now;
        return new JobStatusHistory(this, from, to, byUserId, now, note);
    }

    /// <summary>Marks the row as changed so the optimistic-concurrency version (xmin) advances when requirements change.</summary>
    public void Touch(DateTimeOffset now) => Advance(now);

    /// <summary>
    /// UpdatedAt is strictly increasing (at least one microsecond, PostgreSQL's resolution) so every mutation changes the tracked
    /// value, EF emits an UPDATE and xmin (the ETag) advances even when two mutations share the same clock tick.
    /// </summary>
    private void Advance(DateTimeOffset now) => UpdatedAt = now > UpdatedAt ? now : UpdatedAt.AddTicks(10);

    /// <summary>Requirements can only change while Draft or Paused.</summary>
    public void EnsureRequirementsEditable()
    {
        if (Status is not (JobStatus.Draft or JobStatus.Paused)) throw new JobStateException("Requirements can only be changed while the job is Draft or Paused.");
    }
}

public sealed class JobRequirement : ITenantEntity
{
    private JobRequirement() { }

    public JobRequirement(Job job, RequirementKind kind, string? text, bool isRequired, int? minYears)
    {
        Id = Guid.NewGuid(); JobId = job.Id; OrganizationId = job.OrganizationId;
        Update(kind, text, isRequired, minYears);
    }

    public Guid Id { get; private set; }
    public Guid JobId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public RequirementKind Kind { get; private set; }
    public string Text { get; private set; } = string.Empty;
    public bool IsRequired { get; private set; }
    public int? MinYears { get; private set; }

    public void Update(RequirementKind kind, string? text, bool isRequired, int? minYears)
    {
        Kind = JobRules.DefinedEnum(kind, "kind");
        var value = JobRules.Required(text, "text", JobRules.MaxRequirementText);
        SensitiveAttributeRules.EnsureNone(value, "text");
        if (minYears is < 0 or > 60) throw new JobValidationException("minYears", "minYears is out of range.");
        Text = value; IsRequired = isRequired; MinYears = minYears;
    }
}

public sealed class JobStatusHistory : ITenantEntity
{
    private JobStatusHistory() { }

    internal JobStatusHistory(Job job, JobStatus from, JobStatus to, Guid byUserId, DateTimeOffset at, string? reason)
    {
        Id = Guid.NewGuid(); JobId = job.Id; OrganizationId = job.OrganizationId;
        From = from; To = to; ByUserId = byUserId; At = at; Reason = reason;
    }

    public Guid Id { get; private set; }
    public Guid JobId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public JobStatus From { get; private set; }
    public JobStatus To { get; private set; }
    public Guid ByUserId { get; private set; }
    public DateTimeOffset At { get; private set; }
    public string? Reason { get; private set; }
}

/// <summary>A candidate's saved job. Keyed by (CandidateUserId, JobId); not tenant scoped.</summary>
public sealed class JobFavorite
{
    public const int MaxPerCandidate = 200;

    private JobFavorite() { }
    public JobFavorite(Guid candidateUserId, Guid jobId, DateTimeOffset now)
    {
        Id = Guid.NewGuid(); CandidateUserId = candidateUserId; JobId = jobId; CreatedAt = now;
    }
    public Guid Id { get; private set; }
    public Guid CandidateUserId { get; private set; }
    public Guid JobId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
