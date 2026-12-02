using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using TalentFlow.Application.Notifications;
using TalentFlow.Domain;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Invitations;
using TalentFlow.Infrastructure.Email;
using TalentFlow.Infrastructure.Identity;
using TalentFlow.Infrastructure.Services;
using TalentFlow.Infrastructure.Storage;
using TalentFlow.IntegrationTests.Email;

namespace TalentFlow.IntegrationTests.Adversarial.M9Round2;

/// <summary>
/// Independent M9 code-review regression suite covering PostgreSQL-backed BLOCKER/IMPORTANT findings
/// documented in docs/security/M9_CODE_REVIEW.md (M9-CR-B1, M9-CR-B2, M9-CR-I3).
/// Every test is expected to FAIL against commit 5d9a6b3 and PASS once the corresponding finding is fixed.
/// </summary>
[Collection(AdversarialCollection.Name)]
public sealed class M9CodeReviewDatabaseRegressionTests(PostgresFixture postgres) : EmailTestBase(postgres)
{
    [Fact]
    public async Task M9_CR_B1_Purge_batch_must_not_be_poisoned_by_unconfirmed_user_with_restrict_fk()
    {
        var (poisonId, _) = await RegisterAsync();
        var (cleanId, _) = await RegisterAsync();

        await InDbAsync(async db =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE \"AspNetUsers\" SET \"CreatedAt\" = now() - interval '8 days' WHERE \"Id\" IN ({poisonId}, {cleanId})");
            // NotificationPreferences has ON DELETE RESTRICT to AspNetUsers and is NOT in PurgeAsync's 6 NOT EXISTS clauses.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "NotificationPreferences" ("UserId", "Type", "Enabled", "UpdatedAt")
                VALUES ({poisonId}, 'StageChanged', TRUE, now())
                """);
        });

        using var scope = CreateScope();
        await scope.ServiceProvider.GetRequiredService<EmailConfirmationService>().PurgeAsync(CancellationToken.None);

        // The referenced user must be kept, AND the unrelated clean unconfirmed account must STILL be purged
        // (one FK-referenced row must never roll back and poison the entire 200-row batch).
        Assert.True(await InDbAsync(db => db.Users.AsNoTracking().AnyAsync(u => u.Id == poisonId)));
        Assert.False(await InDbAsync(db => db.Users.AsNoTracking().AnyAsync(u => u.Id == cleanId)));
    }

    [Fact]
    public async Task M9_CR_B1_Purge_must_not_physically_delete_inactive_anonymized_user_or_platform_admin()
    {
        var (inactiveId, _) = await RegisterAsync();
        var (adminId, _) = await RegisterAsync();

        // Assign PlatformAdmin role to adminId (mirrors SeedRolesAndOptionalAdminAsync where EmailConfirmed stays false).
        using (var roleScope = CreateScope())
        {
            var userManager = roleScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var adminUser = await userManager.FindByIdAsync(adminId.ToString());
            Assert.NotNull(adminUser);
            var addRole = await userManager.AddToRoleAsync(adminUser!, "PlatformAdmin");
            Assert.True(addRole.Succeeded);
        }

        await InDbAsync(async db =>
        {
            // Simulate an M8 anonymized account (IsActive=false, DisplayName='Deleted User', EmailConfirmed=false, older than 7 days).
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "AspNetUsers"
                SET "IsActive" = FALSE, "EmailConfirmed" = FALSE, "DisplayName" = 'Deleted User', "CreatedAt" = now() - interval '8 days'
                WHERE "Id" = {inactiveId}
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "AspNetUsers"
                SET "EmailConfirmed" = FALSE, "CreatedAt" = now() - interval '8 days'
                WHERE "Id" = {adminId}
                """);
        });

        using var scope = CreateScope();
        await scope.ServiceProvider.GetRequiredService<EmailConfirmationService>().PurgeAsync(CancellationToken.None);

        // Neither an inactive M8-anonymized account nor a PlatformAdmin account may ever be physically deleted by PurgeAsync.
        Assert.True(await InDbAsync(db => db.Users.AsNoTracking().AnyAsync(u => u.Id == inactiveId)));
        Assert.True(await InDbAsync(db => db.Users.AsNoTracking().AnyAsync(u => u.Id == adminId)));
    }

    [Fact]
    public async Task M9_CR_B2_DeletionExecutor_must_remove_email_confirmation_tokens_and_outbox_on_completion()
    {
        var (userId, email, token) = await RegisteredAsync();
        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(token)).StatusCode);

        // Pre-condition: real NormalizedEmail PII exists in EmailConfirmationTokens, and EmailOutbox has the delivery row.
        Assert.Equal(1, await InDbAsync(db => db.EmailConfirmationTokens.CountAsync(t => t.UserId == userId && t.NormalizedEmail == email.ToUpperInvariant())));
        Assert.Equal(1, await InDbAsync(db => db.EmailOutbox.CountAsync(o => o.UserId == userId)));

        var request = DataRequest.NewDeletion(userId, DateTimeOffset.UtcNow.AddDays(-15));
        await InDbAsync(async db =>
        {
            db.DataRequests.Add(request);
            await db.SaveChangesAsync();
        });

        using (var scope = CreateScope())
        {
            var claimed = await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(CancellationToken.None);
            Assert.True(claimed >= 1);
        }

        var finalStatus = await InDbAsync(db => db.DataRequests.AsNoTracking()
            .Where(r => r.Id == request.Id)
            .Select(r => r.Status)
            .SingleAsync());
        Assert.Equal(DataRequestStatus.Completed, finalStatus);

        // After completed account deletion, EmailConfirmationTokens (containing real NormalizedEmail PII) and EmailOutbox must be gone.
        Assert.Equal(0, await InDbAsync(db => db.EmailConfirmationTokens.CountAsync(t => t.UserId == userId)));
        Assert.Equal(0, await InDbAsync(db => db.EmailOutbox.CountAsync(o => o.UserId == userId)));
    }

    [Fact]
    public void M9_CR_I3_Health_ready_endpoint_must_enforce_rate_limiting_metadata()
    {
        using var scope = CreateScope();
        var dataSource = scope.ServiceProvider.GetRequiredService<EndpointDataSource>();
        var ready = dataSource.Endpoints.OfType<RouteEndpoint>()
            .Single(e => string.Equals(
                (e.RoutePattern.RawText ?? string.Empty).TrimStart('/'),
                "health/ready",
                StringComparison.OrdinalIgnoreCase));

        var rateLimit = ready.Metadata.GetMetadata<EnableRateLimitingAttribute>();
        Assert.NotNull(rateLimit);
        Assert.False(string.IsNullOrWhiteSpace(rateLimit!.PolicyName));
    }
}

/// <summary>
/// Independent M9 code-review regression tests for SMTP transport, invitation email validation,
/// storage encryption key hardening, and e-mail startup validation (M9-CR-I1, M9-CR-I2, M9-CR-I4, M9-CR-I5).
/// </summary>
public sealed class M9CodeReviewTransportAndConfigRegressionTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "TalentFlow.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    [Fact]
    public async Task M9_CR_I1_SmtpEmailTransport_must_enforce_timeout_on_stalled_smtp_server()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var acceptCts = new CancellationTokenSource();
        var acceptTask = Task.Run(async () =>
        {
            try
            {
                using var peer = await listener.AcceptTcpClientAsync(acceptCts.Token);
                // Hold the TCP socket open without sending the SMTP 220 banner (stalled server / network blackhole).
                await Task.Delay(Timeout.Infinite, acceptCts.Token);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        });

        var settings = new EmailSettings(
            EmailProviderKind.Smtp,
            RequireConfirmation: true,
            new Uri("https://app.example.test"),
            "no-reply@example.test",
            new SmtpSettings("127.0.0.1", port, null, null, UseStartTls: false));

        var transport = new SmtpEmailTransport(settings);
        var sendTask = transport.SendAsync(new EmailMessage("victim@example.test", "Test", "Body"), CancellationToken.None);

        try
        {
            // SmtpEmailTransport sets SmtpClient.Timeout = 15_000, which SendMailAsync ignores unless a linked CTS enforces it.
            var completed = await Task.WhenAny(sendTask, Task.Delay(TimeSpan.FromSeconds(16.5)));
            Assert.True(
                ReferenceEquals(completed, sendTask),
                "SmtpEmailTransport.SendAsync hung past 16.5s on a stalled SMTP server because SmtpClient.Timeout is ignored by SendMailAsync.");
            await Assert.ThrowsAnyAsync<Exception>(() => sendTask);
        }
        finally
        {
            acceptCts.Cancel();
            listener.Stop();
            await acceptTask;
            try { await sendTask; } catch { }
        }
    }

    [Theory]
    [InlineData("Spoofed <victim@example.test>", "Normal subject")]
    [InlineData("victim@example.test", "Hello\u2028Bcc: evil@example.test")]
    [InlineData("victim@example.test", "Hello\0Hidden")]
    public async Task M9_CR_I2_SmtpEmailTransport_must_reject_non_canonical_recipient_and_control_chars_in_subject_before_connecting(
        string to, string subject)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var connected = 0;

        using var acceptCts = new CancellationTokenSource();
        var acceptTask = Task.Run(async () =>
        {
            try
            {
                using var peer = await listener.AcceptTcpClientAsync(acceptCts.Token);
                Interlocked.Increment(ref connected);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        });

        var settings = new EmailSettings(
            EmailProviderKind.Smtp,
            RequireConfirmation: true,
            new Uri("https://app.example.test"),
            "no-reply@example.test",
            new SmtpSettings("127.0.0.1", port, null, null, UseStartTls: false));

        try
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                new SmtpEmailTransport(settings).SendAsync(new EmailMessage(to, subject, "Body"), CancellationToken.None));
            Assert.Equal(0, Volatile.Read(ref connected));
        }
        finally
        {
            acceptCts.Cancel();
            listener.Stop();
            await acceptTask;
        }
    }

    [Theory]
    [InlineData("Spoofed<victim@example.test>")]
    [InlineData("victim@example.test,other")]
    public void M9_CR_I2_OrganizationInvitation_must_reject_display_name_angle_bracket_email(string malformedEmail)
    {
        Assert.Throws<InvitationValidationException>(() =>
            OrganizationInvitation.Create(Guid.NewGuid(), Guid.NewGuid(), malformedEmail, OrganizationRole.Recruiter, DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void M9_CR_I4_StorageEncryptionOptions_must_reject_local_only_key_and_constant_byte_keys_outside_dev_testing(string envName)
    {
        var localOnlyKey = Convert.ToBase64String(SHA256.HashData("TalentFlow explicit local-only development storage key"u8));
        var constantKey = Convert.ToBase64String(Enumerable.Repeat((byte)0x41, 32).ToArray());

        var cases = new (string KeyId, string Key)[]
        {
            ("local-only", localOnlyKey),
            ("prod-k1", localOnlyKey),
            ("prod-k1", constantKey)
        };

        foreach (var (keyId, key) in cases)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:Encryption:KeyId"] = keyId,
                ["Storage:Encryption:Key"] = key
            }).Build();

            Assert.Throws<InvalidOperationException>(() => StorageEncryptionOptions.Load(config, new Env(envName)));
        }
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void M9_CR_I5_EmailSettings_must_reject_whitespace_smtp_credentials_and_empty_userinfo_or_backslash_public_base_url(string envName)
    {
        static Dictionary<string, string?> ValidSmtp() => new()
        {
            ["Email:Provider"] = "Smtp",
            ["Email:Smtp:Host"] = "smtp.example.test",
            ["Email:Smtp:Port"] = "587",
            ["Email:Smtp:Username"] = "svc",
            ["Email:Smtp:Password"] = "placeholder-from-secret-store",
            ["Email:From"] = "no-reply@example.test",
            ["Email:PublicBaseUrl"] = "https://app.example.test"
        };

        var mutations = new Action<Dictionary<string, string?>>[]
        {
            d => d["Email:Smtp:Username"] = "   ",
            d => d["Email:Smtp:Password"] = "   ",
            d => d["Email:PublicBaseUrl"] = "https://@app.example.test",
            d => d["Email:PublicBaseUrl"] = "https://app.example.test\\"
        };

        foreach (var mutate in mutations)
        {
            var values = ValidSmtp();
            mutate(values);
            var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            Assert.Throws<InvalidOperationException>(() => EmailSettings.Validate(config, new Env(envName)));
        }
    }
}
