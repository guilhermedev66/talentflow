using System.Linq.Expressions;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Assessments;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Invitations;
using TalentFlow.Domain.Notifications;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Identity;

namespace TalentFlow.Infrastructure.Persistence;

public sealed class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options, ICurrentTenant tenant)
    : IdentityDbContext<ApplicationUser, Microsoft.AspNetCore.Identity.IdentityRole<Guid>, Guid>(options)
{
    public Guid? TenantOrganizationId => tenant.OrganizationId;
    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<CandidateProfile> CandidateProfiles => Set<CandidateProfile>();
    public DbSet<Education> Educations => Set<Education>();
    public DbSet<WorkExperience> WorkExperiences => Set<WorkExperience>();
    public DbSet<Certification> Certifications => Set<Certification>();
    public DbSet<Skill> Skills => Set<Skill>();
    public DbSet<LanguageProficiency> LanguageProficiencies => Set<LanguageProficiency>();
    public DbSet<ProfessionalLink> ProfessionalLinks => Set<ProfessionalLink>();
    public DbSet<ResumeFile> ResumeFiles => Set<ResumeFile>();
    public DbSet<DataRequest> DataRequests => Set<DataRequest>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<JobRequirement> JobRequirements => Set<JobRequirement>();
    public DbSet<JobStatusHistory> JobStatusHistories => Set<JobStatusHistory>();
    public DbSet<JobFavorite> JobFavorites => Set<JobFavorite>();
    public DbSet<JobApplication> Applications => Set<JobApplication>();
    public DbSet<ApplicationEvent> ApplicationEvents => Set<ApplicationEvent>();
    public DbSet<JobStage> JobStages => Set<JobStage>();
    public DbSet<ApplicationMovement> ApplicationMovements => Set<ApplicationMovement>();
    public DbSet<Evaluation> Evaluations => Set<Evaluation>();
    public DbSet<ApplicationNote> ApplicationNotes => Set<ApplicationNote>();
    public DbSet<Questionnaire> Questionnaires => Set<Questionnaire>();
    public DbSet<QuestionnaireVersion> QuestionnaireVersions => Set<QuestionnaireVersion>();
    public DbSet<Question> Questions => Set<Question>();
    public DbSet<QuestionOption> QuestionOptions => Set<QuestionOption>();
    public DbSet<AssessmentAssignment> AssessmentAssignments => Set<AssessmentAssignment>();
    public DbSet<AssessmentAnswer> AssessmentAnswers => Set<AssessmentAnswer>();
    public DbSet<AssessmentAnswerOption> AssessmentAnswerOptions => Set<AssessmentAnswerOption>();
    public DbSet<AssessmentResult> AssessmentResults => Set<AssessmentResult>();
    public DbSet<Interview> Interviews => Set<Interview>();
    public DbSet<InterviewParticipant> InterviewParticipants => Set<InterviewParticipant>();
    public DbSet<InterviewSlot> InterviewSlots => Set<InterviewSlot>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<NotificationPreference> NotificationPreferences => Set<NotificationPreference>();
    public DbSet<OrganizationInvitation> OrganizationInvitations => Set<OrganizationInvitation>();
    public DbSet<TalentFlow.Infrastructure.Email.EmailConfirmationToken> EmailConfirmationTokens => Set<TalentFlow.Infrastructure.Email.EmailConfirmationToken>();
    public DbSet<TalentFlow.Infrastructure.Email.EmailOutboxItem> EmailOutbox => Set<TalentFlow.Infrastructure.Email.EmailOutboxItem>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<ApplicationUser>(e =>
        {
            e.Property(x => x.DisplayName).HasMaxLength(200).IsRequired();
            e.HasIndex(x => x.NormalizedEmail).IsUnique().HasFilter("\"NormalizedEmail\" IS NOT NULL");
        });
        builder.Entity<Organization>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Slug).HasMaxLength(80).IsRequired();
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.CreatedByUserId);
            e.HasIndex(x => x.Slug).IsUnique();
        });
        builder.Entity<Membership>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Role).HasConversion<string>().HasMaxLength(40);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.UserId, x.OrganizationId }).IsUnique().HasFilter("\"RemovedAt\" IS NULL");
            e.HasIndex(x => new { x.OrganizationId, x.UserId, x.RemovedAt });
        });
        builder.Entity<RefreshToken>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.SecurityStampSnapshot).HasMaxLength(256).IsRequired();
            e.Property(x => x.CreatedByIp).HasMaxLength(64);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.FamilyId, x.RevokedAt, x.ExpiresAt });
            e.HasIndex(x => x.ExpiresAt);
            e.HasIndex(x => x.CreatedAt).HasFilter("\"CreatedByIp\" IS NOT NULL");
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<RefreshToken>().WithMany().HasForeignKey(x => x.ReplacedById).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<AuditEvent>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Action).HasMaxLength(100).IsRequired();
            e.Property(x => x.TargetType).HasMaxLength(100);
            e.Property(x => x.TargetId).HasMaxLength(100);
            e.Property(x => x.Ip).HasMaxLength(64);
            e.HasIndex(x => x.At, "IX_AuditEvents_At");
            e.HasIndex(x => new { x.OrganizationId, x.At, x.Id }, "IX_AuditEvents_Organization_At_Id");
            e.HasIndex(x => x.At, "IX_AuditEvents_IpRetention").HasFilter("\"Ip\" IS NOT NULL");
        });


        // M2 candidate profiles: global (NOT tenant scoped), reached only through the owner's profile id resolved from the token.
        builder.Entity<CandidateProfile>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.FullName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Headline).HasMaxLength(200).IsRequired();
            e.Property(x => x.Summary).HasMaxLength(3000).IsRequired();
            e.Property(x => x.Phone).HasMaxLength(30);
            e.Property(x => x.City).HasMaxLength(100);
            e.Property(x => x.State).HasMaxLength(100);
            e.Property(x => x.Country).HasMaxLength(100);
            e.Property(x => x.Visibility).HasConversion<string>().HasMaxLength(40);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.UserId).IsUnique();
        });
        builder.Entity<Education>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Institution).HasMaxLength(200).IsRequired();
            e.Property(x => x.Degree).HasMaxLength(200).IsRequired();
            e.Property(x => x.FieldOfStudy).HasMaxLength(200);
            e.Property(x => x.Description).HasMaxLength(2000);
            e.HasOne<CandidateProfile>().WithMany().HasForeignKey(x => x.CandidateProfileId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.CandidateProfileId);
        });
        builder.Entity<WorkExperience>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Company).HasMaxLength(200).IsRequired();
            e.Property(x => x.Title).HasMaxLength(200).IsRequired();
            e.Property(x => x.Location).HasMaxLength(100);
            e.Property(x => x.Description).HasMaxLength(2000);
            e.HasOne<CandidateProfile>().WithMany().HasForeignKey(x => x.CandidateProfileId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.CandidateProfileId);
        });
        builder.Entity<Certification>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Issuer).HasMaxLength(200).IsRequired();
            e.Property(x => x.CredentialUrl).HasMaxLength(TextRules.MaxUrlLength);
            e.HasOne<CandidateProfile>().WithMany().HasForeignKey(x => x.CandidateProfileId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.CandidateProfileId);
        });
        builder.Entity<Skill>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(80).IsRequired();
            e.Property(x => x.NormalizedName).HasMaxLength(80).IsRequired();
            e.HasOne<CandidateProfile>().WithMany().HasForeignKey(x => x.CandidateProfileId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.CandidateProfileId, x.NormalizedName }).IsUnique();
        });
        builder.Entity<LanguageProficiency>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Language).HasMaxLength(80).IsRequired();
            e.Property(x => x.NormalizedLanguage).HasMaxLength(80).IsRequired();
            e.Property(x => x.Level).HasConversion<string>().HasMaxLength(40);
            e.HasOne<CandidateProfile>().WithMany().HasForeignKey(x => x.CandidateProfileId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.CandidateProfileId, x.NormalizedLanguage }).IsUnique();
        });
        builder.Entity<ProfessionalLink>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Url).HasMaxLength(TextRules.MaxUrlLength).IsRequired();
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(40);
            e.HasOne<CandidateProfile>().WithMany().HasForeignKey(x => x.CandidateProfileId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.CandidateProfileId);
        });
        builder.Entity<ResumeFile>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.OriginalFileName).HasMaxLength(TextRules.MaxFileNameLength).IsRequired();
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Sha256).HasMaxLength(64).IsRequired();
            e.Property(x => x.ScanStatus).HasConversion<string>().HasMaxLength(20).HasDefaultValue(ScanStatus.Pending);
            e.Property(x => x.PurgeStatus).HasConversion<string>().HasMaxLength(20).HasDefaultValue(ResumePurgeStatus.Active);
            e.Property(x => x.ScannedSha256).HasMaxLength(64);
            e.Ignore(x => x.ContentType);
            e.Ignore(x => x.DownloadFileName);
            e.HasOne<CandidateProfile>().WithMany().HasForeignKey(x => x.CandidateProfileId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.StorageKey).IsUnique();
            e.HasIndex(x => x.UploadedAt).HasFilter("\"ScanStatus\" = 'Pending'").HasDatabaseName("IX_ResumeFiles_PendingScan");
            e.HasIndex(x => x.CandidateProfileId);
            e.HasIndex(x => x.CandidateProfileId).IsUnique().HasFilter("\"IsCurrent\" = TRUE AND \"DeletedAt\" IS NULL").HasDatabaseName("IX_ResumeFiles_OneCurrentPerProfile");
            e.HasIndex(x => x.PurgeLeaseUntil).HasFilter("\"PurgeStatus\" = 'PurgePending'").HasDatabaseName("IX_ResumeFiles_PurgeLease");
            e.HasQueryFilter(x => x.DeletedAt == null && x.PurgeStatus == ResumePurgeStatus.Active); // soft-deleted/purging resumes are invisible everywhere
        });
        builder.Entity<DataRequest>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Checkpoint).HasMaxLength(32);
            e.Property(x => x.LastErrorCode).HasMaxLength(40);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.UserId, x.Type });
            e.HasIndex(x => x.UserId).IsUnique().HasFilter("\"Type\" = 'Deletion' AND \"Status\" IN ('Pending', 'Executing', 'Failed')").HasDatabaseName("IX_DataRequests_OnePendingDeletionPerUser");
            e.HasIndex(x => x.ScheduledFor).HasFilter("\"Type\" = 'Deletion' AND \"Status\" IN ('Pending', 'Executing')").HasDatabaseName("IX_DataRequests_DeletionQueue");
        });


        // M3 jobs: Job, JobRequirement and JobStatusHistory are tenant scoped (query filter + ValidateTenantWrites).
        builder.Entity<Job>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Title).HasMaxLength(JobRules.MaxTitle).IsRequired();
            e.Property(x => x.Description).HasMaxLength(JobRules.MaxDescription).IsRequired();
            e.Property(x => x.Location).HasMaxLength(JobRules.MaxLocation).IsRequired();
            e.Property(x => x.WorkMode).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.EmploymentType).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Seniority).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.SalaryMin).HasPrecision(14, 2);
            e.Property(x => x.SalaryMax).HasPrecision(14, 2);
            e.Property(x => x.Currency).HasMaxLength(3);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.OrganizationId, x.Status });
            e.HasIndex(x => new { x.OrganizationId, x.CreatedAt });
            e.HasIndex(x => new { x.Status, x.PublishedAt });
        });
        builder.Entity<JobRequirement>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Text).HasMaxLength(JobRules.MaxRequirementText).IsRequired();
            e.HasOne<Job>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.JobId);
            e.HasIndex(x => x.OrganizationId);
        });
        builder.Entity<JobStatusHistory>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.From).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.To).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Reason).HasMaxLength(JobRules.MaxReason);
            e.HasOne<Job>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.JobId, x.At });
            e.HasIndex(x => x.OrganizationId);
        });
        builder.Entity<JobFavorite>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasOne<Job>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.CandidateUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.CandidateUserId, x.JobId }).IsUnique();
            e.HasIndex(x => x.JobId);
        });


        // M4 applications: tenant scoped; one per (job, candidate); the snapshot is jsonb and never rewritten.
        builder.Entity<JobApplication>(e =>
        {
            e.ToTable("Applications");
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.CoverLetter).HasMaxLength(JobApplication.MaxCoverLetter);
            e.Property(x => x.WithdrawReason).HasMaxLength(JobApplication.MaxWithdrawReason);
            e.Property(x => x.JobTitleSnapshot).HasMaxLength(JobRules.MaxTitle).IsRequired();
            e.Property(x => x.OrganizationNameSnapshot).HasMaxLength(200).IsRequired();
            e.Property(x => x.CoreSnapshot).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.DetailsSnapshot).HasColumnType("jsonb");
            e.Property(x => x.ContactSnapshot).HasColumnType("jsonb");
            e.Property(x => x.ConsentVersion).HasMaxLength(40).IsRequired();
            e.Property(x => x.ResumeSha256).HasMaxLength(64).IsRequired();
            e.Property(x => x.ResumeContentType).HasMaxLength(120).IsRequired();
            e.Property(x => x.IdempotencyKey).HasMaxLength(JobApplication.MaxIdempotencyKeyLength);
            e.Property(x => x.IdempotencyBodyHash).HasMaxLength(64);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.Ignore(x => x.ExternalStatus);
            e.HasOne<JobStage>().WithMany().HasForeignKey(x => x.CurrentStageId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.JobId, x.CurrentStageId });
            e.HasOne<Job>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.CandidateUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ResumeFile>().WithMany().HasForeignKey(x => x.ResumeFileId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.JobId, x.CandidateUserId }).IsUnique();
            e.HasIndex(x => new { x.RetainUntil, x.Id }).HasFilter("\"RetainUntil\" IS NOT NULL").HasDatabaseName("IX_Applications_Retention");
            e.HasIndex(x => new { x.CandidateUserId, x.JobId, x.IdempotencyKey }).IsUnique().HasFilter("\"IdempotencyKey\" IS NOT NULL")
                .HasDatabaseName("IX_Applications_Idempotency");
            e.HasIndex(x => new { x.OrganizationId, x.JobId, x.AppliedAt });
            e.HasIndex(x => new { x.OrganizationId, x.AppliedAt }).HasDatabaseName("IX_Applications_Organization_AppliedAt");
            e.HasIndex(x => new { x.CandidateUserId, x.AppliedAt });
        });
        builder.Entity<ApplicationEvent>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(20);
            e.HasOne<JobApplication>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<JobStage>().WithMany().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.ApplicationId, x.At });
            e.HasIndex(x => x.OrganizationId);
        });


        // M5 pipeline: all tenant scoped. History rows (movements, events) are append-only; stages are never cascaded away.
        builder.Entity<JobStage>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(JobStage.MaxName).IsRequired();
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Ignore(x => x.IsFixed);
            e.HasOne<Job>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.JobId, x.Order }).IsUnique();
            e.HasIndex(x => x.JobId, "IX_JobStages_OneApplication").IsUnique().HasFilter("\"Kind\" = 'Application'");
            e.HasIndex(x => x.JobId, "IX_JobStages_OneOffer").IsUnique().HasFilter("\"Kind\" = 'Offer'");
            e.HasIndex(x => x.JobId, "IX_JobStages_OneHired").IsUnique().HasFilter("\"Kind\" = 'Hired'");
        });
        builder.Entity<ApplicationMovement>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.FromStatus).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.ToStatus).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.ReasonCode).HasConversion<string>().HasMaxLength(40);
            e.Property(x => x.Note).HasMaxLength(ApplicationMovement.MaxNote);
            e.HasOne<JobApplication>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<JobStage>().WithMany().HasForeignKey(x => x.FromStageId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<JobStage>().WithMany().HasForeignKey(x => x.ToStageId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.ApplicationId, x.At });
            e.HasIndex(x => new { x.OrganizationId, x.JobId, x.At }).HasDatabaseName("IX_ApplicationMovements_Organization_Job_At");
            e.HasIndex(x => new { x.OrganizationId, x.ToStatus, x.At }).HasDatabaseName("IX_ApplicationMovements_Organization_ToStatus_At");
            e.HasIndex(x => x.ToStageId);
        });
        builder.Entity<Evaluation>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Recommendation).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.CriteriaScoresJson).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.Comment).HasMaxLength(Evaluation.MaxComment);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne<JobApplication>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<JobStage>().WithMany().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.EvaluatorUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.ApplicationId, x.StageId, x.EvaluatorUserId }).IsUnique();
        });
        builder.Entity<ApplicationNote>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Text).HasMaxLength(ApplicationNote.MaxText).IsRequired();
            e.Property(x => x.Visibility).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne<JobApplication>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.AuthorUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.ApplicationId, x.CreatedAt });
        });

        // M6 assessments: all tenant scoped, every foreign key Restrict. Composite foreign keys keep options and answers inside their
        // own question/version. Content of Published versions and submitted answers is immutable (see ValidateTenantWrites).
        builder.Entity<Questionnaire>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Title).HasMaxLength(AssessmentLimits.MaxTitle).IsRequired();
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.OrganizationId, x.CreatedAt });
        });
        builder.Entity<QuestionnaireVersion>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Title).HasMaxLength(AssessmentLimits.MaxTitle).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne<Questionnaire>().WithMany().HasForeignKey(x => x.QuestionnaireId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.QuestionnaireId, x.Number }).IsUnique();
            e.HasIndex(x => x.QuestionnaireId, "IX_QuestionnaireVersions_OneDraft").IsUnique().HasFilter("\"Status\" = 'Draft'");
            e.HasIndex(x => x.OrganizationId);
        });
        builder.Entity<Question>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasAlternateKey(x => new { x.Id, x.VersionId });
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Prompt).HasMaxLength(AssessmentLimits.MaxPrompt).IsRequired();
            e.Ignore(x => x.IsChoice);
            e.HasOne<QuestionnaireVersion>().WithMany().HasForeignKey(x => x.VersionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.VersionId, x.Order }).IsUnique();
        });
        builder.Entity<QuestionOption>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasAlternateKey(x => new { x.Id, x.QuestionId });
            e.Property(x => x.Text).HasMaxLength(AssessmentLimits.MaxOptionText).IsRequired();
            e.HasOne<Question>().WithMany().HasForeignKey(x => new { x.QuestionId, x.VersionId }).HasPrincipalKey(q => new { q.Id, q.VersionId }).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.QuestionId, x.Order }).IsUnique();
        });
        builder.Entity<AssessmentAssignment>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.NoticeVersion).HasMaxLength(40);
            e.Property(x => x.SubmitIdempotencyKey).HasMaxLength(AssessmentLimits.MaxIdempotencyKeyLength);
            e.Property(x => x.SubmitBodyHash).HasMaxLength(64);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne<JobApplication>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Job>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<JobStage>().WithMany().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<QuestionnaireVersion>().WithMany().HasForeignKey(x => x.VersionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.AssignedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.ApplicationId, x.VersionId }, "IX_AssessmentAssignments_OneActive").IsUnique()
                .HasFilter("\"Status\" IN ('Pending', 'InProgress', 'Submitted')");
            e.HasIndex(x => x.VersionId);
            e.HasIndex(x => new { x.OrganizationId, x.Status });
            e.HasIndex(x => new { x.Status, x.DueAt });
        });
        builder.Entity<AssessmentAnswer>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasAlternateKey(x => new { x.Id, x.QuestionId });
            e.Property(x => x.Text).HasMaxLength(AssessmentLimits.MaxLongText);
            e.HasOne<AssessmentAssignment>().WithMany().HasForeignKey(x => x.AssignmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Question>().WithMany().HasForeignKey(x => new { x.QuestionId, x.VersionId }).HasPrincipalKey(q => new { q.Id, q.VersionId }).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.AssignmentId, x.QuestionId }).IsUnique();
        });
        builder.Entity<AssessmentAnswerOption>(e =>
        {
            e.HasKey(x => new { x.AnswerId, x.OptionId });
            e.HasOne<AssessmentAnswer>().WithMany().HasForeignKey(x => new { x.AnswerId, x.QuestionId }).HasPrincipalKey(a => new { a.Id, a.QuestionId }).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<QuestionOption>().WithMany().HasForeignKey(x => new { x.OptionId, x.QuestionId }).HasPrincipalKey(o => new { o.Id, o.QuestionId }).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.OptionId);
        });
        builder.Entity<AssessmentResult>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasOne<AssessmentAssignment>().WithMany().HasForeignKey(x => x.AssignmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.AssignmentId).IsUnique();
        });

        // M7: interviews, schedule slots (exclusion constraint created in the migration SQL), outbox/inbox and invitations. Every FK is Restrict.
        builder.Entity<Interview>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.Mode).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Location).HasMaxLength(InterviewLimits.MaxLocation);
            e.Property(x => x.MeetingUrl).HasMaxLength(InterviewLimits.MaxMeetingUrl);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.Ignore(x => x.IsOpen); e.Ignore(x => x.ShowsLogistics);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Job>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<JobApplication>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<JobStage>().WithMany().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.CandidateUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.ApplicationId, x.Status });
            e.HasIndex(x => new { x.OrganizationId, x.Status, x.StartsAt });
            e.HasIndex(x => new { x.OrganizationId, x.CreatedAt, x.Status }).HasDatabaseName("IX_Interviews_Organization_Created_Status");
            e.ToTable(t =>
            {
                t.HasCheckConstraint("CK_Interviews_EndsAfterStarts", "\"EndsAt\" > \"StartsAt\"");
                t.HasCheckConstraint("CK_Interviews_Duration", "\"DurationMinutes\" BETWEEN 15 AND 240");
            });
        });
        builder.Entity<InterviewParticipant>(e =>
        {
            e.HasKey(x => new { x.InterviewId, x.UserId });
            e.Property(x => x.Role).HasConversion<string>().HasMaxLength(20);
            e.HasOne<Interview>().WithMany().HasForeignKey(x => x.InterviewId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.InterviewId, "IX_InterviewParticipants_OneLead").IsUnique().HasFilter("\"Role\" = 'Lead'");
            e.HasIndex(x => x.UserId);
        });
        builder.Entity<InterviewSlot>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.HasOne<Interview>().WithMany().HasForeignKey(x => x.InterviewId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.InterviewId);
            e.ToTable(t => t.HasCheckConstraint("CK_InterviewSlots_EndsAfterStarts", "\"EndsAt\" > \"StartsAt\""));
        });
        builder.Entity<Notification>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(30);
            e.Property(x => x.DeliveryStatus).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.PayloadJson).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.DedupeKey).HasMaxLength(NotificationLimits.MaxDedupeKey).IsRequired();
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.RecipientUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.RecipientUserId, x.DedupeKey }).IsUnique();
            e.HasIndex(x => new { x.RecipientUserId, x.CreatedAt }, "IX_Notifications_Inbox");
            e.HasIndex(x => x.NextAttemptAt, "IX_Notifications_Worker").HasFilter("\"DeliveryStatus\" IN ('Pending', 'Failed')");
            e.HasIndex(x => x.TerminalAt).HasFilter("\"TerminalAt\" IS NOT NULL").HasDatabaseName("IX_Notifications_TerminalRetention");
        });
        builder.Entity<NotificationPreference>(e =>
        {
            e.HasKey(x => new { x.UserId, x.Type });
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(30);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<OrganizationInvitation>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Email).HasMaxLength(InvitationLimits.MaxEmail).IsRequired();
            e.Property(x => x.NormalizedEmail).HasMaxLength(InvitationLimits.MaxEmail).IsRequired();
            e.Property(x => x.Role).HasConversion<string>().HasMaxLength(30);
            e.Property(x => x.TokenHash).HasColumnType("char(64)").IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.InvitedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.AcceptedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.RevokedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.OrganizationId, x.NormalizedEmail }, "IX_OrganizationInvitations_OnePending").IsUnique().HasFilter("\"Status\" = 'Pending'");
            e.HasIndex(x => new { x.OrganizationId, x.Status, x.ExpiresAt });
            e.HasIndex(x => x.NormalizedEmail).HasDatabaseName("IX_OrganizationInvitations_NormalizedEmail");
        });

        // M9 Onda 2: e-mail confirmation. Only the SHA-256 of the token is stored; the outbox row carries no address, no token and no text.
        builder.Entity<TalentFlow.Infrastructure.Email.EmailConfirmationToken>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.NormalizedEmail).HasMaxLength(InvitationLimits.MaxEmail).IsRequired();
            e.Property(x => x.TokenHash).HasColumnType("char(64)").IsRequired();
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            e.HasIndex(x => x.ExpiresAt);
            e.ToTable(t => t.HasCheckConstraint("CK_EmailConfirmationTokens_Expiry", "\"ExpiresAt\" > \"CreatedAt\""));
        });
        builder.Entity<TalentFlow.Infrastructure.Email.EmailOutboxItem>(e =>
        {
            e.ToTable("EmailOutbox");
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            e.HasIndex(x => new { x.Status, x.NextAttemptAt }).HasDatabaseName("IX_EmailOutbox_Claimable").HasFilter("\"Status\" IN ('Pending', 'Failed', 'Processing')");
            e.HasIndex(x => x.TerminalAt).HasFilter("\"TerminalAt\" IS NOT NULL");
        });

        foreach (var entityType in builder.Model.GetEntityTypes().Where(t => typeof(ITenantEntity).IsAssignableFrom(t.ClrType)))
        {
            var method = typeof(ApplicationDbContext).GetMethod(nameof(ApplyTenantFilter), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            method.MakeGenericMethod(entityType.ClrType).Invoke(this, [builder]);
        }
    }

    private void ApplyTenantFilter<TEntity>(ModelBuilder modelBuilder) where TEntity : class, ITenantEntity =>
        modelBuilder.Entity<TEntity>().HasQueryFilter(entity => TenantOrganizationId != null && entity.OrganizationId == TenantOrganizationId);

    public override int SaveChanges() => SaveChanges(acceptAllChangesOnSuccess: true);

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ValidateTenantWrites();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        SaveChangesAsync(acceptAllChangesOnSuccess: true, cancellationToken);

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ValidateTenantWrites();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// M6: question content, options, answers and results are never updated or deleted through the change tracker (a Draft's content is
    /// replaced with set-based statements under the version lock; draft answers likewise while the assignment is in progress). A
    /// Published version is frozen except for the one transition to Retired; a Retired version is frozen; only a Draft can be deleted.
    /// </summary>
    private void EnsureAssessmentImmutability()
    {
        if (ChangeTracker.Entries().Any(e => e.State is EntityState.Modified or EntityState.Deleted
            && e.Entity is Question or QuestionOption or AssessmentAnswer or AssessmentAnswerOption or AssessmentResult))
            throw new InvalidOperationException("Assessment content and submitted answers are immutable.");
        foreach (var entry in ChangeTracker.Entries<QuestionnaireVersion>().Where(e => e.State is EntityState.Modified or EntityState.Deleted))
        {
            var original = (QuestionnaireVersionStatus)entry.Property(nameof(QuestionnaireVersion.Status)).OriginalValue!;
            if (original == QuestionnaireVersionStatus.Draft) continue;
            if (entry.State == EntityState.Deleted || original == QuestionnaireVersionStatus.Retired)
                throw new InvalidOperationException("A published version is immutable.");
            var allowed = new HashSet<string> { nameof(QuestionnaireVersion.Status), nameof(QuestionnaireVersion.RetiredAt), nameof(QuestionnaireVersion.UpdatedAt), nameof(QuestionnaireVersion.RowVersion) };
            if (entry.Entity.Status != QuestionnaireVersionStatus.Retired || entry.Properties.Any(p => p.IsModified && !allowed.Contains(p.Metadata.Name)))
                throw new InvalidOperationException("A published version is immutable.");
        }
    }

    /// <summary>
    /// M7: an invitation's token hash and e-mail never change and it is never deleted; a Notification that reached Sent never changes again (the
    /// worker uses state-conditioned statements, never the tracker); interviews, participants and slots are never deleted (slots are deactivated).
    /// </summary>
    private void EnsureM7Guards()
    {
        foreach (var e in ChangeTracker.Entries<OrganizationInvitation>().Where(e => e.State is EntityState.Modified or EntityState.Deleted))
            if (e.State == EntityState.Deleted || e.Properties.Any(p => p.IsModified && p.Metadata.Name is nameof(OrganizationInvitation.TokenHash)
                or nameof(OrganizationInvitation.NormalizedEmail) or nameof(OrganizationInvitation.Email) or nameof(OrganizationInvitation.OrganizationId)))
                throw new InvalidOperationException("An invitation's token and e-mail are immutable.");
        // M9: a confirmation token's identity (hash, address, user, lifetime) never changes and the tracker never deletes it (retention purges with
        // set-based SQL); only UsedAt/RevokedAt may be written.
        foreach (var e in ChangeTracker.Entries<TalentFlow.Infrastructure.Email.EmailConfirmationToken>().Where(e => e.State is EntityState.Modified or EntityState.Deleted))
            if (e.State == EntityState.Deleted || e.Properties.Any(p => p.IsModified && p.Metadata.Name is not (nameof(TalentFlow.Infrastructure.Email.EmailConfirmationToken.UsedAt)
                or nameof(TalentFlow.Infrastructure.Email.EmailConfirmationToken.RevokedAt))))
                throw new InvalidOperationException("An e-mail confirmation token's identity is immutable and the token is never deleted through the change tracker.");
        if (ChangeTracker.Entries<Notification>().Any(e => e.State == EntityState.Modified && (DeliveryStatus)e.Property(nameof(Notification.DeliveryStatus)).OriginalValue! == DeliveryStatus.Sent
                && e.Properties.Any(p => p.IsModified && p.Metadata.Name != nameof(Notification.ReadAt))))
            throw new InvalidOperationException("A sent notification is immutable.");
        if (ChangeTracker.Entries().Any(e => e.State == EntityState.Deleted && e.Entity is Interview or InterviewParticipant or InterviewSlot))
            throw new InvalidOperationException("Interviews are never deleted.");
    }

    private void ValidateTenantWrites()
    {
        ChangeTracker.DetectChanges();
        if (ChangeTracker.Entries<AuditEvent>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Audit events are append-only.");
        // The application history is append-only.
        if (ChangeTracker.Entries<ApplicationEvent>().Any(e => e.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<ApplicationMovement>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Application history is immutable.");
        EnsureAssessmentImmutability();
        EnsureM7Guards();
        foreach (var entry in ChangeTracker.Entries().Where(e => e.Entity is ITenantEntity))
        {
            var entity = (ITenantEntity)entry.Entity;
            var organizationId = entry.Property(nameof(ITenantEntity.OrganizationId));

            if (entry.State is EntityState.Modified or EntityState.Deleted)
            {
                if (organizationId.IsModified || !Equals(organizationId.OriginalValue, organizationId.CurrentValue))
                    throw new InvalidOperationException("OrganizationId cannot be changed after an entity is persisted.");
                if (TenantOrganizationId != entity.OrganizationId)
                    throw new InvalidOperationException("Tenant-scoped entities can only be changed inside their active organization.");
                continue;
            }

            if (entry.State != EntityState.Added) continue;
            if (TenantOrganizationId == entity.OrganizationId) continue;

            var organizationCreation = entity is Membership membership && ChangeTracker.Entries<Organization>()
                .Any(o => o.State == EntityState.Added && o.Entity.Id == membership.OrganizationId && o.Entity.CreatedByUserId == membership.UserId);
            if (!organizationCreation)
                throw new InvalidOperationException("Tenant-scoped entities can only be created inside their active organization.");
        }
    }
}
