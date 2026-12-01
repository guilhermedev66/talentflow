using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TalentFlow.Domain;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.IntegrationTests.Adversarial;

/// <summary>M1 round 2: N4 AddMember TOCTOU, ValidateTenantWrites, migration FKs, Refresh vs Logout races.</summary>
[Collection(AdversarialCollection.Name)]
public sealed class IntegrityAndConcurrencyRound2Tests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    // ---------- N4: invitation creation rechecks admin / org state after taking the organization lock ----------

    [Fact]
    public async Task N4_invitation_fails_404_when_admin_is_removed_while_waiting_for_the_org_lock()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var target = await RegisterAsync();

        var response = await RunAddMemberBlockedOnLockAsync(admin, org.Id, target.Email, async (conn, tx) =>
        {
            await using var cmd = new NpgsqlCommand(
                "UPDATE \"Memberships\" SET \"RemovedAt\" = now() WHERE \"OrganizationId\" = @o AND \"UserId\" = @u", conn, tx);
            cmd.Parameters.AddWithValue("o", org.Id);
            cmd.Parameters.AddWithValue("u", admin.UserId);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var created = await InDbAsync(db => db.Memberships.IgnoreQueryFilters()
            .CountAsync(m => m.OrganizationId == org.Id && m.UserId == target.Id));
        Assert.Equal(0, created);
    }

    [Fact]
    public async Task N4_invitation_fails_404_when_organization_is_deactivated_while_waiting_for_the_org_lock()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var target = await RegisterAsync();

        var response = await RunAddMemberBlockedOnLockAsync(admin, org.Id, target.Email, async (conn, tx) =>
        {
            await using var cmd = new NpgsqlCommand("UPDATE \"Organizations\" SET \"IsActive\" = FALSE WHERE \"Id\" = @o", conn, tx);
            cmd.Parameters.AddWithValue("o", org.Id);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var created = await InDbAsync(db => db.Memberships.IgnoreQueryFilters()
            .CountAsync(m => m.OrganizationId == org.Id && m.UserId == target.Id));
        Assert.Equal(0, created);
    }

    /// <summary>
    /// Holds a row lock on the organization in a separate connection, starts POST /invitations (which, like the former POST /members, passes its first
    /// admin check and then blocks on FOR UPDATE), applies <paramref name="mutate"/> and commits to release the request.
    /// </summary>
    private async Task<HttpResponseMessage> RunAddMemberBlockedOnLockAsync(Session admin, Guid orgId, string email, Func<NpgsqlConnection, NpgsqlTransaction, Task> mutate)
    {
        await using var conn = new NpgsqlConnection(Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT 1 FROM \"Organizations\" WHERE \"Id\" = @o FOR UPDATE", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("o", orgId);
            await lockCmd.ExecuteScalarAsync();
        }

        var request = Task.Run(async () =>
        {
            using var message = OrgRequest(HttpMethod.Post, $"/api/organizations/{orgId}/invitations", admin, orgId);
            message.Content = JsonContent.Create(new { email, role = "Recruiter" });
            return await Client.SendAsync(message);
        });

        // Bounded wait until a backend is actually blocked on a lock, i.e. the request passed its first check.
        var blocked = false;
        for (var i = 0; i < 200 && !blocked; i++)
        {
            await using var probe = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database()", conn, tx);
            blocked = Convert.ToInt32(await probe.ExecuteScalarAsync()) > 0;
            if (!blocked) await Task.Delay(50);
        }
        Assert.True(blocked, "Request never blocked on the organization lock; the race was not exercised.");
        Assert.False(request.IsCompleted, "Request completed while the organization lock was held.");

        await mutate(conn, tx); // same transaction as the lock: the change commits atomically with the release
        await tx.CommitAsync();
        return await request.WaitAsync(TimeSpan.FromSeconds(30));
    }

    // ---------- ValidateTenantWrites ----------

    [Fact]
    public async Task Persisted_membership_organization_id_cannot_be_changed()
    {
        var admin = await CreateSessionAsync();
        var orgA = await CreateOrgAsync(admin);
        var orgB = await CreateOrgAsync(admin);

        var ex = await Record.ExceptionAsync(() => InTenantAsync(orgA.Id, async db =>
        {
            var membership = await db.Memberships.IgnoreQueryFilters().SingleAsync(m => m.OrganizationId == orgA.Id && m.UserId == admin.UserId);
            db.Entry(membership).Property(nameof(Membership.OrganizationId)).CurrentValue = orgB.Id;
            await db.SaveChangesAsync();
        }));

        var rejected = Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains("OrganizationId cannot be changed", rejected.Message, StringComparison.Ordinal);
        var stillA = await InDbAsync(db => db.Memberships.IgnoreQueryFilters().CountAsync(m => m.OrganizationId == orgA.Id && m.UserId == admin.UserId));
        Assert.Equal(1, stillA);
    }

    [Fact]
    public async Task Membership_written_outside_the_active_tenant_is_rejected()
    {
        var admin = await CreateSessionAsync();
        var orgA = await CreateOrgAsync(admin);
        var orgB = await CreateOrgAsync(admin);
        var target = await RegisterAsync();

        // Added for org B while the active tenant is org A.
        var added = await Record.ExceptionAsync(() => InTenantAsync(orgA.Id, async db =>
        {
            db.Memberships.Add(new Membership(target.Id, orgB.Id, OrganizationRole.Recruiter, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }));
        Assert.IsType<InvalidOperationException>(added);

        // Added with no active tenant at all, and not as part of creating that organization.
        var noTenant = await Record.ExceptionAsync(() => InTenantAsync(null, async db =>
        {
            db.Memberships.Add(new Membership(target.Id, orgB.Id, OrganizationRole.Recruiter, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }));
        Assert.IsType<InvalidOperationException>(noTenant);

        // Modified (role change) and deleted from a foreign tenant.
        var modified = await Record.ExceptionAsync(() => InTenantAsync(orgA.Id, async db =>
        {
            var membership = await db.Memberships.IgnoreQueryFilters().SingleAsync(m => m.OrganizationId == orgB.Id && m.UserId == admin.UserId);
            membership.ChangeRole(OrganizationRole.Recruiter);
            await db.SaveChangesAsync();
        }));
        Assert.IsType<InvalidOperationException>(modified);

        var deleted = await Record.ExceptionAsync(() => InTenantAsync(orgA.Id, async db =>
        {
            var membership = await db.Memberships.IgnoreQueryFilters().SingleAsync(m => m.OrganizationId == orgB.Id && m.UserId == admin.UserId);
            db.Memberships.Remove(membership);
            await db.SaveChangesAsync();
        }));
        Assert.IsType<InvalidOperationException>(deleted);

        var state = await InDbAsync(db => db.Memberships.IgnoreQueryFilters()
            .Where(m => m.OrganizationId == orgB.Id).Select(m => new { m.UserId, m.Role }).ToListAsync());
        Assert.Single(state);
        Assert.Equal(admin.UserId, state[0].UserId);
        Assert.Equal(OrganizationRole.OrganizationAdmin, state[0].Role);
    }

    [Fact]
    public async Task Creating_a_new_organization_with_its_creator_membership_is_still_allowed_without_tenant()
    {
        var creator = await CreateSessionAsync();
        var other = await RegisterAsync();
        var slug = $"ok-{Guid.NewGuid():N}";
        var organization = new Organization("Allowed creation", slug, creator.UserId, DateTimeOffset.UtcNow);

        await InTenantAsync(null, async db =>
        {
            db.Organizations.Add(organization);
            db.Memberships.Add(new Membership(creator.UserId, organization.Id, OrganizationRole.OrganizationAdmin, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        });
        Assert.Equal(1, await InDbAsync(db => db.Memberships.IgnoreQueryFilters().CountAsync(m => m.OrganizationId == organization.Id)));

        // The exemption is only for the creator's own membership of the organization being created.
        var hijack = new Organization("Hijack", $"hj-{Guid.NewGuid():N}", creator.UserId, DateTimeOffset.UtcNow);
        var ex = await Record.ExceptionAsync(() => InTenantAsync(null, async db =>
        {
            db.Organizations.Add(hijack);
            db.Memberships.Add(new Membership(other.Id, hijack.Id, OrganizationRole.OrganizationAdmin, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }));
        Assert.IsType<InvalidOperationException>(ex);
        Assert.Equal(0, await InDbAsync(db => db.Organizations.CountAsync(o => o.Id == hijack.Id)));
    }

    private async Task InTenantAsync(Guid? tenantId, Func<ApplicationDbContext, Task> action)
    {
        using var scope = CreateScope();
        scope.ServiceProvider.GetRequiredService<ICurrentTenant>().OrganizationId = tenantId;
        await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    // ---------- Migration FKs ----------

    [Fact]
    public async Task Migration_foreign_keys_reject_orphan_memberships_and_organizations()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var user = await RegisterAsync();

        // Control: a valid row is accepted, so the rejections below are caused by the FKs and not by the SQL shape.
        await InsertMembershipAsync(org.Id, user.Id);

        var other = await RegisterAsync();
        var missingOrg = await Assert.ThrowsAsync<PostgresException>(() => InsertMembershipAsync(Guid.NewGuid(), other.Id));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, missingOrg.SqlState);
        Assert.Equal("FK_Memberships_Organizations_OrganizationId", missingOrg.ConstraintName);

        var missingUser = await Assert.ThrowsAsync<PostgresException>(() => InsertMembershipAsync(org.Id, Guid.NewGuid()));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, missingUser.SqlState);
        Assert.Equal("FK_Memberships_AspNetUsers_UserId", missingUser.ConstraintName);

        var orphanOrg = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var conn = new NpgsqlConnection(Postgres.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO \"Organizations\" (\"Id\",\"Name\",\"Slug\",\"CreatedByUserId\",\"CreatedAt\",\"IsActive\") VALUES (@i,'x',@s,@u,now(),TRUE)", conn);
            cmd.Parameters.AddWithValue("i", Guid.NewGuid());
            cmd.Parameters.AddWithValue("s", $"orphan-{Guid.NewGuid():N}");
            cmd.Parameters.AddWithValue("u", Guid.NewGuid());
            await cmd.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, orphanOrg.SqlState);
        Assert.Equal("FK_Organizations_AspNetUsers_CreatedByUserId", orphanOrg.ConstraintName);
    }

    private async Task InsertMembershipAsync(Guid organizationId, Guid userId)
    {
        await using var conn = new NpgsqlConnection(Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO \"Memberships\" (\"Id\",\"UserId\",\"OrganizationId\",\"Role\",\"CreatedAt\") VALUES (@i,@u,@o,'Recruiter',now())", conn);
        cmd.Parameters.AddWithValue("i", Guid.NewGuid());
        cmd.Parameters.AddWithValue("u", userId);
        cmd.Parameters.AddWithValue("o", organizationId);
        await cmd.ExecuteNonQueryAsync();
    }

    // ---------- Refresh vs Logout / LogoutAll ----------

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)]
    [InlineData(7)] [InlineData(8)] [InlineData(9)] [InlineData(10)] [InlineData(11)] [InlineData(12)]
    public async Task Concurrent_refresh_and_logout_leave_no_usable_refresh_token(int iteration)
    {
        var user = await CreateSessionAsync();
        var (refresh, logout) = await RaceAsync(user,
            () => Client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = user.RefreshToken }),
            async () =>
            {
                using var request = AuthorizedRequest(HttpMethod.Post, "/api/auth/logout", user);
                request.Content = JsonContent.Create(new { refreshToken = user.RefreshToken });
                return await Client.SendAsync(request);
            });

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        await AssertNothingUsableAsync(user.UserId, refresh, $"logout iteration {iteration}");
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)]
    [InlineData(7)] [InlineData(8)] [InlineData(9)] [InlineData(10)] [InlineData(11)] [InlineData(12)]
    public async Task Concurrent_refresh_and_logout_all_leave_no_usable_refresh_token(int iteration)
    {
        var registration = await RegisterAsync();
        var first = await LoginAsync(registration.Email) with { UserId = registration.Id, Email = registration.Email };
        _ = await LoginAsync(registration.Email); // second family must be revoked as well
        var (refresh, logoutAll) = await RaceAsync(first,
            () => Client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = first.RefreshToken }),
            async () =>
            {
                using var request = AuthorizedRequest(HttpMethod.Post, "/api/auth/logout-all", first);
                return await Client.SendAsync(request);
            });

        Assert.Equal(HttpStatusCode.NoContent, logoutAll.StatusCode);
        await AssertNothingUsableAsync(first.UserId, refresh, $"logout-all iteration {iteration}");
    }

    private static async Task<(HttpResponseMessage Refresh, HttpResponseMessage Logout)> RaceAsync(
        Session _, Func<Task<HttpResponseMessage>> refresh, Func<Task<HttpResponseMessage>> logout)
    {
        var gate = new TaskCompletionSource();
        var a = Task.Run(async () => { await gate.Task; return await refresh(); });
        var b = Task.Run(async () => { await gate.Task; return await logout(); });
        gate.SetResult();
        var results = await Task.WhenAll(a, b);
        return (results[0], results[1]);
    }

    private async Task AssertNothingUsableAsync(Guid userId, HttpResponseMessage refresh, string label)
    {
        Assert.Contains(refresh.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized });
        var now = DateTimeOffset.UtcNow;
        var usable = await InDbAsync(db => db.RefreshTokens
            .Where(x => x.UserId == userId && x.RevokedAt == null && x.UsedAt == null && x.ExpiresAt > now).CountAsync());
        Assert.True(usable == 0, $"{label}: {usable} refresh token(s) remained usable after a 204 logout.");

        if (refresh.StatusCode == HttpStatusCode.OK)
        {
            var rotated = await ReadSessionAsync(refresh);
            var reuse = await Client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = rotated.RefreshToken });
            Assert.True(reuse.StatusCode == HttpStatusCode.Unauthorized, $"{label}: rotated refresh token was still accepted ({(int)reuse.StatusCode}).");
        }
    }
}
