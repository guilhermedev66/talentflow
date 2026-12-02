using System.Security.Claims;
using System.Globalization;
using System.Text.Json;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Tokens;
using TalentFlow.Api.Authorization;
using TalentFlow.Infrastructure.Identity;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Scanning;
using TalentFlow.Infrastructure.Services;

var builder = WebApplication.CreateBuilder(args);
var testing = builder.Environment.IsEnvironment("Testing");
var startupSettings = TalentFlow.Api.StartupConfiguration.Validate(builder.Configuration, builder.Environment);
var storageEncryption = TalentFlow.Infrastructure.Storage.StorageEncryptionOptions.Load(builder.Configuration, builder.Environment);
var signingKey = builder.Configuration["Jwt:SigningKey"];
var issuer = startupSettings.JwtIssuer;
var audience = startupSettings.JwtAudience;
var connectionString = startupSettings.ConnectionString;

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.Configure<ForwardedHeadersOptions>(options =>
    TalentFlow.Api.StartupConfiguration.ConfigureForwardedHeaders(options, startupSettings));
builder.Services.AddScoped<ICurrentTenant, CurrentTenant>();
builder.Services.AddScoped<MembershipQueries>();
builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseNpgsql(connectionString,
    npgsql => npgsql.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName)));

builder.Services.AddIdentityCore<ApplicationUser>(options =>
{
    options.User.RequireUniqueEmail = true;
    options.Password.RequiredLength = 10;
    options.Password.RequireDigit = false;
    options.Password.RequireLowercase = false;
    options.Password.RequireUppercase = false;
    options.Password.RequireNonAlphanumeric = false;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    options.Lockout.AllowedForNewUsers = true;
}).AddRoles<IdentityRole<Guid>>().AddSignInManager().AddEntityFrameworkStores<ApplicationDbContext>();

builder.Services.AddScoped<AuthService>();
builder.Services.AddSingleton<TalentFlow.Application.Candidates.IFileStorage>(_ =>
{
    var root = builder.Configuration["Storage:Root"];
    if (string.IsNullOrWhiteSpace(root))
    {
        // Only Development and Testing may fall back to a default; Production, Staging and any other environment must configure it.
        if (builder.Environment.IsEnvironment("Testing"))
            root = Path.Combine(Path.GetTempPath(), "talentflow-test-storage");
        else if (builder.Environment.IsDevelopment())
            root = Path.Combine(builder.Environment.ContentRootPath, ".storage");
        else
            throw new InvalidOperationException("Configure Storage:Root with a private directory outside any static files folder.");
    }
    return new TalentFlow.Infrastructure.Storage.LocalFileStorage(root, storageEncryption.KeyId, storageEncryption.Key, storageEncryption.PreviousKeys);
});
builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
{
    context.ProblemDetails.Extensions.Remove("exception");
    if (!builder.Environment.IsDevelopment()) context.ProblemDetails.Extensions.Remove("traceId");
});
builder.Services.AddExceptionHandler(_ => { });
builder.Services.AddHealthChecks().AddDbContextCheck<ApplicationDbContext>("postgres", tags: ["ready"]);

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.MapInboundClaims = false;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true, ValidIssuer = issuer,
        ValidateAudience = true, ValidAudience = audience,
        ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(20),
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = string.IsNullOrWhiteSpace(signingKey) ? null : new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)),
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        NameClaimType = "sub", RoleClaimType = "role"
    };
    options.Events = new JwtBearerEvents
    {
        OnTokenValidated = async context =>
        {
            var sub = context.Principal?.FindFirstValue("sub");
            var sid = context.Principal?.FindFirstValue("sid");
            if (!Guid.TryParse(sub, out var userId) || !Guid.TryParse(sid, out var familyId)) { context.Fail("Invalid session."); return; }
            var db = context.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
            var now = context.HttpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
            var stamp = context.Principal?.FindFirstValue("ssv");
            var currentStamp = await db.Users.Where(x => x.Id == userId && x.IsActive).Select(x => x.SecurityStamp)
                .SingleOrDefaultAsync(context.HttpContext.RequestAborted);
            var valid = currentStamp is not null && string.Equals(currentStamp, stamp, StringComparison.Ordinal)
                && await db.RefreshTokens.AnyAsync(x => x.UserId == userId && x.FamilyId == familyId && x.RevokedAt == null && x.ExpiresAt > now,
                    context.HttpContext.RequestAborted);
            if (!valid) context.Fail("Invalid session.");
        }
    };
});
builder.Services.AddScoped<IAuthorizationHandler, OrganizationMemberHandler>();
builder.Services.AddScoped<IAuthorizationHandler, OrganizationAdminHandler>();
builder.Services.AddScoped<IAuthorizationHandler, OrganizationRouteHandler>();
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, OrganizationNotFoundResultHandler>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Persistence.PublicJobQueries>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Persistence.CandidateApplicationQueries>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Persistence.DeletionMaintenanceQueries>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Persistence.RetentionMaintenanceQueries>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.DeletionExecutor>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.RetentionPurger>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.AncillaryRetentionService>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.ApplicationService>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.PipelineService>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.JobStageService>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Persistence.CandidateAssessmentQueries>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.QuestionnaireService>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.AssessmentAssignmentService>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.CandidateAssessmentService>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Persistence.CandidateInterviewQueries>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.InterviewService>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.CandidateInterviewService>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Persistence.InvitationAcceptQueries>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.InvitationService>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.InvitationAcceptService>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Services.NotificationInboxService>();
builder.Services.AddScoped<TalentFlow.Infrastructure.Notifications.NotificationDispatcher>();
TalentFlow.Infrastructure.Notifications.InvitationRegistration.AddInvitations(builder.Services, builder.Configuration, builder.Environment);
if (!builder.Environment.IsEnvironment("Testing")) builder.Services.AddHostedService<TalentFlow.Infrastructure.Assessments.AssessmentExpiryService>();
if (!testing)
{
    builder.Services.AddHostedService<TalentFlow.Infrastructure.Services.DeletionExecutorHostedService>();
    builder.Services.AddHostedService<TalentFlow.Infrastructure.Services.RetentionPurgerHostedService>();
    builder.Services.AddHostedService<TalentFlow.Infrastructure.Services.AncillaryRetentionHostedService>();
}
builder.Services.AddMalwareScanning(builder.Configuration, builder.Environment);
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
    .AddPolicy("OrganizationMember", policy => policy.Requirements.Add(new OrganizationMemberRequirement()))
    .AddPolicy("OrganizationAdmin", policy => policy.Requirements.Add(new OrganizationAdminRequirement()))
    .AddPolicy("OrganizationRouteMember", policy => policy.RequireAuthenticatedUser().Requirements.Add(new OrganizationRouteRequirement(adminOnly: false)))
    .AddPolicy("OrganizationRouteAdmin", policy => policy.RequireAuthenticatedUser().Requirements.Add(new OrganizationRouteRequirement(adminOnly: true)));

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        var response = context.HttpContext.Response;
        response.StatusCode = StatusCodes.Status429TooManyRequests;
        response.ContentType = "application/problem+json";
        if (!response.Headers.ContainsKey("Retry-After") &&
            context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            response.Headers.RetryAfter = ((long)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }
        await JsonSerializer.SerializeAsync(response.Body, new ProblemDetails
        {
            Status = StatusCodes.Status429TooManyRequests,
            Title = "Too many requests.",
            Type = "https://httpstatuses.com/429"
        }, cancellationToken: token);
    };
    AddPolicy(options, "auth-login", 10, TimeSpan.FromMinutes(1));
    AddPolicy(options, "auth-register", 10, TimeSpan.FromMinutes(1));
    AddPolicy(options, "auth-refresh", 20, TimeSpan.FromMinutes(1));
    var sessionWriteIpLimiter = AddUserOrIpPolicy(options, "auth-session-write", 20, 60, TimeSpan.FromMinutes(1));
    var meIpLimiter = AddUserOrIpPolicy(options, "auth-me", 60, 120, TimeSpan.FromMinutes(1));
    // M2 candidate policies: per user + chained per-IP ceiling. Selection is by endpoint policy metadata, never by path.
    var candidateUploadIp = AddUserOrIpPolicy(options, "candidate-upload", 10, 30, TimeSpan.FromHours(1));
    var candidateExportIp = AddUserOrIpPolicy(options, "candidate-export", 3, 10, TimeSpan.FromHours(1));
    var candidateDeletionIp = AddUserOrIpPolicy(options, "candidate-deletion", 3, 10, TimeSpan.FromDays(1));
    var candidateDeletionCancelIp = AddUserOrIpPolicy(options, "candidate-deletion-cancel", 3, 10, TimeSpan.FromDays(1));
    var candidateDownloadIp = AddUserOrIpPolicy(options, "candidate-download", 60, 180, TimeSpan.FromHours(1));
    var candidateWriteIp = AddUserOrIpPolicy(options, "candidate-write", 120, 360, TimeSpan.FromMinutes(1));
    // M3 policies. Public endpoints are limited per IP; management and favorites per user with a chained per-IP ceiling.
    AddPolicy(options, "job-public-search", 60, TimeSpan.FromMinutes(1));
    AddPolicy(options, "job-public-detail", 120, TimeSpan.FromMinutes(1));
    var jobWriteIp = AddUserOrIpPolicy(options, "job-write", 120, 360, TimeSpan.FromMinutes(1));
    var favoritesIp = AddUserOrIpPolicy(options, "favorites-write", 60, 180, TimeSpan.FromMinutes(1));
    // M4 policies (per user + chained per-IP ceiling, selected by endpoint metadata).
    var appApplyIp = AddUserOrIpPolicy(options, "application-apply", 30, 90, TimeSpan.FromHours(1));
    var appWithdrawIp = AddUserOrIpPolicy(options, "application-withdraw", 30, 90, TimeSpan.FromHours(1));
    var appCandidateReadIp = AddUserOrIpPolicy(options, "application-read-candidate", 120, 360, TimeSpan.FromMinutes(1));
    var appRecruiterReadIp = AddUserOrIpPolicy(options, "application-read-recruiter", 120, 360, TimeSpan.FromMinutes(1));
    var appResumeDownloadIp = AddUserOrIpPolicy(options, "application-resume-download", 60, 180, TimeSpan.FromHours(1));
    // M5 policies (per user + chained per-IP ceiling, selected by endpoint metadata).
    var pipelineStageConfigIp = AddUserOrIpPolicy(options, "pipeline-stage-config", 30, 90, TimeSpan.FromMinutes(1));
    var pipelineMoveIp = AddUserOrIpPolicy(options, "pipeline-move", 120, 360, TimeSpan.FromMinutes(1));
    var pipelineFeedbackIp = AddUserOrIpPolicy(options, "pipeline-feedback", 60, 180, TimeSpan.FromMinutes(1));
    var pipelineReadIp = AddUserOrIpPolicy(options, "pipeline-read", 120, 360, TimeSpan.FromMinutes(1));
    // M6 policies (per user + chained per-IP ceiling, selected by endpoint metadata).
    var assessmentManageIp = AddUserOrIpPolicy(options, "assessment-manage", 30, 90, TimeSpan.FromMinutes(1));
    var assessmentReadIp = AddUserOrIpPolicy(options, "assessment-read", 120, 360, TimeSpan.FromMinutes(1));
    var assessmentCandidateIp = AddUserOrIpPolicy(options, "assessment-candidate", 30, 90, TimeSpan.FromMinutes(1));
    var assessmentAssignIp = AddUserOrIpPolicy(options, "assessment-assign", 60, 180, TimeSpan.FromMinutes(1));
    // M7 policies (per user + chained per-IP ceiling, selected by endpoint metadata).
    var interviewsWriteIp = AddUserOrIpPolicy(options, "interviews-write", 60, 180, TimeSpan.FromMinutes(1));
    var interviewsReadIp = AddUserOrIpPolicy(options, "interviews-read", 120, 360, TimeSpan.FromMinutes(1));
    var interviewRespondIp = AddUserOrIpPolicy(options, "candidate-interview-respond", 30, 90, TimeSpan.FromMinutes(1));
    var invitationsManageIp = AddUserOrIpPolicy(options, "invitations-manage", 20, 60, TimeSpan.FromMinutes(1));
    var invitationsReadIp = AddUserOrIpPolicy(options, "invitations-read", 60, 180, TimeSpan.FromMinutes(1));
    var invitationsAcceptIp = AddUserOrIpPolicy(options, "invitations-accept", 10, 30, TimeSpan.FromMinutes(1));
    var notificationsReadIp = AddUserOrIpPolicy(options, "notifications-read", 120, 360, TimeSpan.FromMinutes(1));
    var notificationsWriteIp = AddUserOrIpPolicy(options, "notifications-write", 60, 180, TimeSpan.FromMinutes(1));
    var analyticsLimits = TalentFlow.Api.Analytics.AnalyticsRateLimiting.Register(options);
    var adminLimits = TalentFlow.Api.Admin.AdminRateLimiting.Register(options);
    options.GlobalLimiter = PartitionedRateLimiter.CreateChained(analyticsLimits.Read, analyticsLimits.Job,
        adminLimits.MembersRead, adminLimits.AuditRead, adminLimits.MembershipWrite,
        interviewsWriteIp, interviewsReadIp, interviewRespondIp, invitationsManageIp, invitationsReadIp,
        invitationsAcceptIp, notificationsReadIp, notificationsWriteIp, assessmentManageIp, assessmentReadIp, assessmentCandidateIp, assessmentAssignIp, pipelineStageConfigIp, pipelineMoveIp, pipelineFeedbackIp, pipelineReadIp, appApplyIp, appWithdrawIp, appCandidateReadIp, appRecruiterReadIp, appResumeDownloadIp,
        jobWriteIp, favoritesIp, sessionWriteIpLimiter, meIpLimiter,
        candidateUploadIp, candidateExportIp, candidateDeletionIp, candidateDeletionCancelIp, candidateDownloadIp, candidateWriteIp);
    AddPolicy(options, "organization-create", 5, TimeSpan.FromHours(1));
});

var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
if (origins.Any(origin => !IsValidCorsOrigin(origin)))
    throw new InvalidOperationException("Cors:AllowedOrigins entries must be non-empty absolute HTTP(S) origins without a path, query, fragment, or wildcard.");
builder.Services.AddCors(options => options.AddPolicy("configured-origins", policy =>
{
    if (origins.Length > 0) policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod();
}));

var app = builder.Build();
if (string.Equals(startupSettings.ProxyMode, "ReverseProxy", StringComparison.OrdinalIgnoreCase))
    app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (!context.Response.Headers.ContainsKey("Content-Security-Policy"))
            context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
        if (!builder.Environment.IsDevelopment() && !testing && context.Request.IsHttps)
            context.Response.Headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
        if (context.Request.Path.StartsWithSegments("/api/auth") || context.Request.Path.StartsWithSegments("/api/candidates")
            || context.Request.Path.StartsWithSegments("/api/organizations") || context.Request.Path.StartsWithSegments("/api/invitations")
            || context.Request.Path.StartsWithSegments("/api/notifications"))
            context.Response.Headers.CacheControl = "no-store";
        // Public job endpoints: only an anonymous 200 explicitly marked by the action may be cached publicly.
        // Everything else (400, 404, 429, 401, model-binding errors, authenticated callers) is forced to no-store here,
        // independent of what individual actions did.
        if (context.Request.Path.StartsWithSegments("/api/jobs"))
        {
            var cacheable = context.Response.StatusCode == StatusCodes.Status200OK
                && !context.Request.Headers.ContainsKey("Authorization")
                && context.Items.ContainsKey(TalentFlow.Api.Controllers.PublicJobsController.PublicCacheKey);
            if (!cacheable) context.Response.Headers.CacheControl = "no-store";
        }
        return Task.CompletedTask;
    });
    await next();
});
app.UseRouting();
app.UseCors("configured-origins");
app.UseAuthentication();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true && context.Request.Path.StartsWithSegments("/api/organizations")
        && context.Request.Headers.TryGetValue("X-Organization-Id", out var rawOrg))
    {
        var userId = context.User.FindFirstValue("sub");
        if (!Guid.TryParse(userId, out var uid) || !Guid.TryParse(rawOrg.ToString(), out var oid))
        { await WriteTenantNotFoundAsync(context); return; }
        var db = context.RequestServices.GetRequiredService<ApplicationDbContext>();
        var tenant = context.RequestServices.GetRequiredService<ICurrentTenant>();
        tenant.OrganizationId = oid;
        var active = await db.Organizations.AnyAsync(o => o.Id == oid && o.IsActive, context.RequestAborted)
            && await db.Memberships.AnyAsync(m => m.UserId == uid && m.OrganizationId == oid && m.RemovedAt == null, context.RequestAborted);
        if (!active)
        {
            await WriteTenantNotFoundAsync(context);
            return;
        }
    }
    await next();
});
app.Use(async (context, next) =>
{
    // The collection root has a defined method boundary. Reject it only after authentication,
    // rate limiting, and the tenant gate. Unknown public job subroutes continue to fallback auth.
    if (context.Request.Path.Equals("/api/jobs", StringComparison.OrdinalIgnoreCase)
        && string.Equals(context.GetEndpoint()?.DisplayName, "405 HTTP Method Not Supported", StringComparison.Ordinal))
    {
        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        return;
    }
    // Authentication and rate limiting have already run. Keep unmatched public job routes
    // behind the fallback authorization policy; other unmatched routes are ordinary 404s.
    if (context.GetEndpoint() is null && !context.Request.Path.StartsWithSegments("/api/jobs"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});
app.UseAuthorization();
app.MapControllers();
app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous();
if (app.Environment.IsDevelopment()) app.MapOpenApi();

await SeedRolesAndOptionalAdminAsync(app);
app.Run();

static void AddPolicy(RateLimiterOptions options, string name, int permits, TimeSpan window) =>
    options.AddPolicy(name, httpContext => RateLimitPartition.GetFixedWindowLimiter(
        httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window, QueueLimit = 0, AutoReplenishment = true }));

static PartitionedRateLimiter<HttpContext> AddUserOrIpPolicy(
    RateLimiterOptions options, string name, int userPermits, int ipPermits, TimeSpan window)
{
    options.AddPolicy(name, httpContext => RateLimitPartition.GetFixedWindowLimiter(
        httpContext.User.FindFirstValue("sub") ?? $"ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = userPermits, Window = window, QueueLimit = 0, AutoReplenishment = true }));

    return PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        var endpointPolicy = httpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
        if (!string.Equals(endpointPolicy, name, StringComparison.Ordinal))
            return RateLimitPartition.GetNoLimiter<string>("not-applicable");
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter($"{name}:{ip}",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = ipPermits, Window = window, QueueLimit = 0, AutoReplenishment = true });
    });
}

static bool IsValidCorsOrigin(string? origin)
{
    if (string.IsNullOrWhiteSpace(origin) || origin != origin.Trim() || origin.Contains('*')) return false;
    if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
    if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
        && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
    if (string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)) return false;
    var separator = origin.IndexOf("://", StringComparison.Ordinal);
    if (separator < 0) return false;
    var authority = origin[(separator + 3)..];
    return authority.Length > 0 && authority.IndexOfAny(['/', '?', '#', '*']) < 0
        && uri.AbsolutePath == "/" && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
}

static async Task WriteTenantNotFoundAsync(HttpContext context)
{
    context.Response.StatusCode = StatusCodes.Status404NotFound;
    var problemDetails = context.RequestServices.GetRequiredService<IProblemDetailsService>();
    await problemDetails.TryWriteAsync(new ProblemDetailsContext
    {
        HttpContext = context,
        ProblemDetails = new ProblemDetails
        {
            Status = StatusCodes.Status404NotFound,
            Title = "Not Found",
            Type = "https://tools.ietf.org/html/rfc9110#section-15.5.5"
        }
    });
}

static async Task SeedRolesAndOptionalAdminAsync(WebApplication app)
{
    var configured = app.Configuration["Seed:PlatformAdmin:Email"] is not null || app.Configuration["Seed:PlatformAdmin:Password"] is not null;
    if (app.Environment.IsProduction() && configured)
        throw new InvalidOperationException("PlatformAdmin seeding is forbidden in Production.");
    using var scope = app.Services.CreateScope();
    var time = scope.ServiceProvider.GetRequiredService<TimeProvider>();
    if (app.Environment.IsEnvironment("Testing"))
        await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync();
    var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
    foreach (var role in new[] { "Candidate", "PlatformAdmin" })
        if (!await roles.RoleExistsAsync(role)) await roles.CreateAsync(new IdentityRole<Guid>(role));
    if (!configured) return;
    if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
        throw new InvalidOperationException("PlatformAdmin seed is allowed only in Development or Testing.");
    var email = app.Configuration["Seed:PlatformAdmin:Email"];
    var password = app.Configuration["Seed:PlatformAdmin:Password"];
    if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        throw new InvalidOperationException("Seed:PlatformAdmin:Email and Password must both be configured.");
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    if (await users.FindByEmailAsync(email) is not null) return;
    var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = email, Email = email, DisplayName = "Platform Administrator", CreatedAt = time.GetUtcNow(), IsActive = true };
    var created = await users.CreateAsync(user, password);
    if (!created.Succeeded) throw new InvalidOperationException("PlatformAdmin seed user could not be created.");
    var assigned = await users.AddToRoleAsync(user, "PlatformAdmin");
    if (!assigned.Succeeded) throw new InvalidOperationException("PlatformAdmin seed role could not be assigned.");
}

public partial class Program { }
