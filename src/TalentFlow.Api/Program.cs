using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Tokens;
using TalentFlow.Infrastructure.Identity;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Services;

var builder = WebApplication.CreateBuilder(args);
var testing = builder.Environment.IsEnvironment("Testing");
var signingKey = builder.Configuration["Jwt:SigningKey"];
if (!testing && string.IsNullOrWhiteSpace(signingKey))
    throw new InvalidOperationException("Configure Jwt:SigningKey using user-secrets or environment variable Jwt__SigningKey.");
if (!string.IsNullOrWhiteSpace(signingKey) && Encoding.UTF8.GetByteCount(signingKey) < 32)
    throw new InvalidOperationException("Jwt:SigningKey must contain at least 32 UTF-8 bytes.");

var issuer = builder.Configuration["Jwt:Issuer"] ?? "TalentFlow";
var audience = builder.Configuration["Jwt:Audience"] ?? "TalentFlow.Api";
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Host=localhost;Database=talentflow;Username=talentflow";

builder.Services.AddSingleton(TimeProvider.System);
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
            var now = TimeProvider.System.GetUtcNow();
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
builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
    .RequireAuthenticatedUser().Build());

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.ContentType = "application/problem+json";
        await context.HttpContext.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = StatusCodes.Status429TooManyRequests,
            Title = "Too many requests.",
            Type = "https://httpstatuses.com/429"
        }, cancellationToken: token);
    };
    AddPolicy(options, "auth-login", 10, TimeSpan.FromMinutes(1));
    AddPolicy(options, "auth-register", 10, TimeSpan.FromMinutes(1));
    AddPolicy(options, "auth-refresh", 20, TimeSpan.FromMinutes(1));
    AddPolicy(options, "organization-create", 5, TimeSpan.FromHours(1));
    AddPolicy(options, "membership-write", 30, TimeSpan.FromMinutes(1));
});

var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddPolicy("configured-origins", policy =>
{
    if (origins.Length > 0) policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod();
}));

var app = builder.Build();
app.UseExceptionHandler();
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (context.Request.Path.StartsWithSegments("/api/auth")) context.Response.Headers.CacheControl = "no-store";
        return Task.CompletedTask;
    });
    await next();
});
app.UseRouting();
app.UseCors("configured-origins");
app.UseAuthentication();
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true && context.Request.Path.StartsWithSegments("/api/organizations")
        && context.Request.Headers.TryGetValue("X-Organization-Id", out var rawOrg))
    {
        var userId = context.User.FindFirstValue("sub");
        if (!Guid.TryParse(userId, out var uid) || !Guid.TryParse(rawOrg.ToString(), out var oid))
        { context.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        var db = context.RequestServices.GetRequiredService<ApplicationDbContext>();
        context.RequestServices.GetRequiredService<ICurrentTenant>().OrganizationId = oid;
        var active = await db.Memberships.AnyAsync(m => m.UserId == uid && m.OrganizationId == oid && m.RemovedAt == null, context.RequestAborted);
        if (!active) { context.Response.StatusCode = StatusCodes.Status404NotFound; return; }
    }
    await next();
});
app.UseRateLimiter();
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

static async Task SeedRolesAndOptionalAdminAsync(WebApplication app)
{
    var configured = app.Configuration["Seed:PlatformAdmin:Email"] is not null || app.Configuration["Seed:PlatformAdmin:Password"] is not null;
    if (app.Environment.IsProduction() && configured)
        throw new InvalidOperationException("PlatformAdmin seeding is forbidden in Production.");
    using var scope = app.Services.CreateScope();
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
    var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = email, Email = email, DisplayName = "Platform Administrator", CreatedAt = TimeProvider.System.GetUtcNow(), IsActive = true };
    var created = await users.CreateAsync(user, password);
    if (!created.Succeeded) throw new InvalidOperationException("PlatformAdmin seed user could not be created.");
    var assigned = await users.AddToRoleAsync(user, "PlatformAdmin");
    if (!assigned.Succeeded) throw new InvalidOperationException("PlatformAdmin seed role could not be assigned.");
}

public partial class Program { }
