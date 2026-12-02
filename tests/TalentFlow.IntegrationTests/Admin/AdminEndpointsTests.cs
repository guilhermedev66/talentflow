using Microsoft.EntityFrameworkCore;
using System.Net;
using System.Text.Json;
using Npgsql;
using TalentFlow.Api.Admin;
using TalentFlow.IntegrationTests.Adversarial;

namespace TalentFlow.IntegrationTests.Admin;

/// <summary>M8 Onda 2 (admin): member deactivation, GET /members contract and GET /audit-events, against real PostgreSQL.</summary>
[Collection(AdversarialCollection.Name)]
public sealed class AdminEndpointsTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    private sealed record Setup(Session Admin, Guid OrgId);

    private async Task<Setup> NewOrgAsync()
    {
        var admin = await CreateSessionAsync();
        return new Setup(admin, (await CreateOrgAsync(admin)).Id);
    }

    private async Task<(Session Session, Guid MembershipId)> AddAsync(Setup s, string role)
    {
        var session = await CreateSessionAsync();
        var membershipId = await AddMemberAsync(s.Admin, s.OrgId, session.Email, role);
        return (session, membershipId);
    }

    private async Task<HttpResponseMessage> CallAsync(HttpMethod method, string path, Session who, Guid orgId, object? body = null)
    {
        using var request = OrgRequest(method, path, who, orgId);
        if (body is not null) request.Content = System.Net.Http.Json.JsonContent.Create(body);
        return await Client.SendAsync(request);
    }

    private Task<HttpResponseMessage> AuditAsync(Session who, Guid orgId, string query = "") =>
        CallAsync(HttpMethod.Get, $"/api/organizations/{orgId}/audit-events{query}", who, orgId);

    private async Task InsertAuditAsync(Guid? orgId, string action, DateTimeOffset at, Guid? id = null, string? ip = null)
    {
        await using var connection = new NpgsqlConnection(Postgres.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO \"AuditEvents\" (\"Id\",\"At\",\"ActorUserId\",\"OrganizationId\",\"Action\",\"TargetType\",\"TargetId\",\"Ip\") VALUES (@id,@at,NULL,@org,@action,'X','t',@ip)", connection);
        command.Parameters.AddWithValue("id", id ?? Guid.NewGuid());
        command.Parameters.AddWithValue("at", at.UtcDateTime);
        command.Parameters.AddWithValue("org", (object?)orgId ?? DBNull.Value);
        command.Parameters.AddWithValue("action", action);
        command.Parameters.AddWithValue("ip", (object?)ip ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    // ---------------- members ----------------

    [Fact]
    public async Task Members_listing_keeps_the_array_contract_for_admins_and_is_404_for_recruiters()
    {
        var s = await NewOrgAsync();
        var (recruiter, _) = await AddAsync(s, "Recruiter");
        using var asAdmin = await CallAsync(HttpMethod.Get, $"/api/organizations/{s.OrgId}/members", s.Admin, s.OrgId);
        Assert.Equal(HttpStatusCode.OK, asAdmin.StatusCode);
        Assert.Contains("no-store", asAdmin.Headers.CacheControl!.ToString());
        var list = await JsonAsync(asAdmin);
        Assert.Equal(JsonValueKind.Array, list.ValueKind);
        Assert.Equal(2, list.GetArrayLength());
        Assert.All(list.EnumerateArray(), m => Assert.True(m.TryGetProperty("email", out _)));
        using var asRecruiter = await CallAsync(HttpMethod.Get, $"/api/organizations/{s.OrgId}/members", recruiter, s.OrgId);
        Assert.Equal(HttpStatusCode.NotFound, asRecruiter.StatusCode);
    }

    [Fact]
    public async Task Deactivating_a_member_removes_them_from_the_listing_is_audited_and_never_deletes_the_account()
    {
        var s = await NewOrgAsync();
        var (recruiter, membershipId) = await AddAsync(s, "Recruiter");
        using (var removed = await CallAsync(HttpMethod.Delete, $"/api/organizations/{s.OrgId}/members/{membershipId}", s.Admin, s.OrgId))
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        using (var again = await CallAsync(HttpMethod.Delete, $"/api/organizations/{s.OrgId}/members/{membershipId}", s.Admin, s.OrgId))
            Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);   // already deactivated
        var list = await JsonAsync(await CallAsync(HttpMethod.Get, $"/api/organizations/{s.OrgId}/members", s.Admin, s.OrgId));
        Assert.Single(list.EnumerateArray());
        // The removed user keeps a valid account but has no access to the organization any more.
        using (var denied = await CallAsync(HttpMethod.Get, $"/api/organizations/{s.OrgId}/interviewers", recruiter, s.OrgId))
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using (var me = await CallAsync(HttpMethod.Get, "/api/auth/me", recruiter, s.OrgId))
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        var audit = await JsonAsync(await AuditAsync(s.Admin, s.OrgId));
        Assert.Contains(audit.GetProperty("items").EnumerateArray(), e => e.GetProperty("action").GetString() == "admin.member.deactivated"
            && e.GetProperty("targetId").GetString() == membershipId.ToString());
    }

    [Fact]
    public async Task A_recruiter_cannot_deactivate_or_change_roles_and_other_orgs_get_404()
    {
        var s = await NewOrgAsync();
        var other = await NewOrgAsync();
        var (recruiter, membershipId) = await AddAsync(s, "Recruiter");
        foreach (var (who, org) in new[] { (recruiter, s.OrgId), (other.Admin, s.OrgId), (other.Admin, other.OrgId) })
        {
            using var del = await CallAsync(HttpMethod.Delete, $"/api/organizations/{s.OrgId}/members/{membershipId}", who, org);
            Assert.Equal(HttpStatusCode.NotFound, del.StatusCode);
            using var patch = await CallAsync(HttpMethod.Patch, $"/api/organizations/{s.OrgId}/members/{membershipId}", who, org, new { role = "OrganizationAdmin" });
            Assert.Equal(HttpStatusCode.NotFound, patch.StatusCode);
        }
    }

    [Fact]
    public async Task The_last_admin_cannot_be_removed_or_demoted_and_concurrent_mutual_removal_keeps_one_admin()
    {
        var s = await NewOrgAsync();
        var members = await JsonAsync(await CallAsync(HttpMethod.Get, $"/api/organizations/{s.OrgId}/members", s.Admin, s.OrgId));
        var adminMembership = members[0].GetProperty("id").GetGuid();
        using (var del = await CallAsync(HttpMethod.Delete, $"/api/organizations/{s.OrgId}/members/{adminMembership}", s.Admin, s.OrgId))
            Assert.Equal(HttpStatusCode.Conflict, del.StatusCode);
        using (var demote = await CallAsync(HttpMethod.Patch, $"/api/organizations/{s.OrgId}/members/{adminMembership}", s.Admin, s.OrgId, new { role = "Recruiter" }))
            Assert.Equal(HttpStatusCode.Conflict, demote.StatusCode);

        var (second, secondMembership) = await AddAsync(s, "OrganizationAdmin");
        var removeSecond = CallAsync(HttpMethod.Delete, $"/api/organizations/{s.OrgId}/members/{secondMembership}", s.Admin, s.OrgId);
        var removeFirst = CallAsync(HttpMethod.Delete, $"/api/organizations/{s.OrgId}/members/{adminMembership}", second, s.OrgId);
        var results = await Task.WhenAll(removeSecond, removeFirst);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.NoContent);
        Assert.All(results, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.NoContent, HttpStatusCode.NotFound, HttpStatusCode.Conflict }));
        var survivor = results[0].StatusCode == HttpStatusCode.NoContent ? s.Admin : second;   // results[0]: admin removed the second admin
        var left = await JsonAsync(await CallAsync(HttpMethod.Get, $"/api/organizations/{s.OrgId}/members", survivor, s.OrgId));
        Assert.Single(left.EnumerateArray());
        Assert.Equal("OrganizationAdmin", left[0].GetProperty("role").GetString());
    }

    [Fact]
    public async Task An_inactive_admin_does_not_count_as_a_remaining_admin_but_can_be_removed_or_demoted_while_another_active_admin_exists()
    {
        // M8 R1: the guard must ask "is there ANOTHER active admin?", not "how many active admins are there?" (the target itself was being counted).
        var s = await NewOrgAsync();
        var (inactive, inactiveMembership) = await AddAsync(s, "OrganizationAdmin");
        var (inactive2, inactiveMembership2) = await AddAsync(s, "OrganizationAdmin");
        await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"AspNetUsers\" SET \"IsActive\" = false WHERE \"Id\" IN ({inactive.UserId}, {inactive2.UserId})"));

        using (var demote = await CallAsync(HttpMethod.Patch, $"/api/organizations/{s.OrgId}/members/{inactiveMembership}", s.Admin, s.OrgId, new { role = "Recruiter" }))
            Assert.Equal(HttpStatusCode.OK, demote.StatusCode);
        using (var remove = await CallAsync(HttpMethod.Delete, $"/api/organizations/{s.OrgId}/members/{inactiveMembership2}", s.Admin, s.OrgId))
            Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);

        // The one active admin is still protected.
        var members = await JsonAsync(await CallAsync(HttpMethod.Get, $"/api/organizations/{s.OrgId}/members", s.Admin, s.OrgId));
        var adminMembership = members.EnumerateArray().Single(m => m.GetProperty("role").GetString() == "OrganizationAdmin").GetProperty("id").GetGuid();
        using (var last = await CallAsync(HttpMethod.Delete, $"/api/organizations/{s.OrgId}/members/{adminMembership}", s.Admin, s.OrgId))
            Assert.Equal(HttpStatusCode.Conflict, last.StatusCode);
    }

    // ---------------- audit events ----------------

    [Fact]
    public async Task Audit_events_are_admin_only_allowlisted_without_ip_and_each_read_is_audited_once()
    {
        var s = await NewOrgAsync();
        var other = await NewOrgAsync();
        var (recruiter, _) = await AddAsync(s, "Recruiter");
        var now = DateTimeOffset.UtcNow;
        await InsertAuditAsync(s.OrgId, "candidate.deletion.requested", now.AddMinutes(-5), ip: "203.0.113.9");
        await InsertAuditAsync(s.OrgId, "storage.key_or_format_error", now.AddMinutes(-4));
        await InsertAuditAsync(s.OrgId, "auth.login", now.AddMinutes(-3), ip: "203.0.113.9");
        await InsertAuditAsync(s.OrgId, "application.withdrawn", now.AddMinutes(-2));
        await InsertAuditAsync(other.OrgId, "organization.created", now.AddMinutes(-1));

        using (var asRecruiter = await AuditAsync(recruiter, s.OrgId)) Assert.Equal(HttpStatusCode.NotFound, asRecruiter.StatusCode);
        using (var crossOrg = await AuditAsync(other.Admin, s.OrgId)) Assert.Equal(HttpStatusCode.NotFound, crossOrg.StatusCode);
        using (var anonymous = await Client.GetAsync($"/api/organizations/{s.OrgId}/audit-events")) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var res = await AuditAsync(s.Admin, s.OrgId);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("no-store", res.Headers.CacheControl!.ToString());
        var raw = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain("203.0.113.9", raw);
        Assert.DoesNotContain("\"ip\"", raw, StringComparison.OrdinalIgnoreCase);
        foreach (var forbidden in new[] { "candidate.deletion", "storage.", "auth.", "application.withdrawn", "retention." })
            Assert.DoesNotContain(forbidden, raw);
        Assert.Contains("organization.created", raw);
        Assert.Contains("invitation.created", raw);

        // Exactly one admin.audit.read per successful request, targeting the organization (never a cursor).
        using var second = await AuditAsync(s.Admin, s.OrgId);
        var items = (await JsonAsync(second)).GetProperty("items").EnumerateArray().ToList();
        var reads = items.Where(e => e.GetProperty("action").GetString() == "admin.audit.read").ToList();
        Assert.Single(reads);
        Assert.Equal(s.OrgId.ToString(), reads[0].GetProperty("targetId").GetString());
        Assert.Equal("Organization", reads[0].GetProperty("targetType").GetString());
    }

    [Theory]
    [InlineData("from=2026-01-01T00:00:00Z&to=2026-06-01T00:00:00Z")]       // > 90 days
    [InlineData("from=2026-02-01T00:00:00Z&to=2026-01-01T00:00:00Z")]       // from > to
    [InlineData("from=2026-01-01T00:00:00")]                                // no offset
    [InlineData("to=2026-01-01")]                                           // no offset
    [InlineData("from=garbage")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=51")]
    [InlineData("pageSize=abc")]
    [InlineData("cursor=AAAA")]
    [InlineData("actor=11111111-1111-1111-1111-111111111111")]
    [InlineData("action=candidate.deletion.requested")]
    [InlineData("from=2026-01-01T00:00:00Z&from=2026-01-02T00:00:00Z")]
    public async Task Invalid_windows_cursors_and_unknown_parameters_are_400(string query)
    {
        var s = await NewOrgAsync();
        using var res = await AuditAsync(s.Admin, s.OrgId, "?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("no-store", res.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task A_giant_or_tampered_cursor_or_one_from_another_organization_or_window_is_400()
    {
        var s = await NewOrgAsync();
        var other = await NewOrgAsync();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 3; i++) await InsertAuditAsync(s.OrgId, "note.created", now.AddMinutes(-10 - i));
        for (var i = 0; i < 3; i++) await InsertAuditAsync(other.OrgId, "note.created", now.AddMinutes(-10 - i));
        var first = await JsonAsync(await AuditAsync(s.Admin, s.OrgId, "?pageSize=1"));
        var cursor = first.GetProperty("nextCursor").GetString()!;
        var otherFirst = await JsonAsync(await AuditAsync(other.Admin, other.OrgId, "?pageSize=1"));
        var otherCursor = otherFirst.GetProperty("nextCursor").GetString()!;

        foreach (var bad in new[] { new string('A', 129), cursor[..^2] + (cursor[^2] == 'A' ? "BB" : "AA"), otherCursor, cursor + "A" })
        {
            using var res = await AuditAsync(s.Admin, s.OrgId, $"?pageSize=1&cursor={bad}");
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }
        // Same cursor with a different window (from) is a different signature.
        using var moved = await AuditAsync(s.Admin, s.OrgId, $"?pageSize=1&from={Uri.EscapeDataString(now.AddDays(-5).ToString("O"))}&cursor={cursor}");
        Assert.Equal(HttpStatusCode.BadRequest, moved.StatusCode);
    }

    [Fact]
    public async Task Cursor_paging_walks_every_event_once_even_with_identical_timestamps()
    {
        var s = await NewOrgAsync();
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        var ids = Enumerable.Range(0, 7).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids) await InsertAuditAsync(s.OrgId, "note.updated", at, id);   // same instant, different ids

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var q = "?pageSize=2&from=" + Uri.EscapeDataString(at.AddHours(-1).ToString("O")) + "&to=" + Uri.EscapeDataString(at.AddHours(1).ToString("O"))
                + (cursor is null ? "" : "&cursor=" + cursor);
            var page = await JsonAsync(await AuditAsync(s.Admin, s.OrgId, q));
            seen.AddRange(page.GetProperty("items").EnumerateArray().Where(e => e.GetProperty("action").GetString() == "note.updated")
                .Select(e => e.GetProperty("at").GetString()! + "|" + pages));
            cursor = page.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : page.GetProperty("nextCursor").GetString();
            pages++;
        } while (cursor is not null && pages < 20);
        Assert.Equal(7, seen.Count);
        Assert.Equal(4, pages);   // 7 events, 2 per page
    }

    // ---------------- rate limits ----------------

    [Fact]
    public async Task Audit_and_members_reads_and_membership_writes_have_separate_user_budgets()
    {
        var s = await NewOrgAsync();
        var (_, membershipId) = await AddAsync(s, "Recruiter");

        var audit = new List<HttpStatusCode>();
        for (var i = 0; i < 61; i++) { using var r = await AuditAsync(s.Admin, s.OrgId, "?pageSize=1"); audit.Add(r.StatusCode); }
        Assert.Equal(60, audit.Count(c => c == HttpStatusCode.OK));
        Assert.Equal(HttpStatusCode.TooManyRequests, audit[^1]);

        var members = new List<HttpStatusCode>();
        for (var i = 0; i < 61; i++) { using var r = await CallAsync(HttpMethod.Get, $"/api/organizations/{s.OrgId}/members", s.Admin, s.OrgId); members.Add(r.StatusCode); }
        Assert.InRange(members.Count(c => c == HttpStatusCode.OK), 57, 60);   // setup already spent a few reads of this budget
        Assert.Equal(HttpStatusCode.TooManyRequests, members[^1]);

        var writes = new List<HttpStatusCode>();
        for (var i = 0; i < 21; i++)
        {
            using var r = await CallAsync(HttpMethod.Patch, $"/api/organizations/{s.OrgId}/members/{membershipId}", s.Admin, s.OrgId, new { role = "Recruiter" });
            writes.Add(r.StatusCode);
            if (r.StatusCode == HttpStatusCode.TooManyRequests) { Assert.True(r.Headers.Contains("Retry-After")); Assert.Contains("no-store", r.Headers.CacheControl!.ToString()); }
        }
        Assert.Equal(20, writes.Count(c => c == HttpStatusCode.OK));
        Assert.Equal(HttpStatusCode.TooManyRequests, writes[^1]);
    }
}

public class AuditCursorTests
{
    private static readonly byte[] Key = AuditCursor.DeriveKey("unit-test-secret-unit-test-secret");
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly DateTimeOffset From = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), To = From.AddDays(30);

    [Fact]
    public void A_cursor_round_trips_and_is_short_and_opaque()
    {
        var at = new DateTimeOffset(2026, 1, 5, 10, 11, 12, TimeSpan.Zero).AddTicks(1234);
        var id = Guid.NewGuid();
        var cursor = AuditCursor.Create(Key, Org, From, To, at, id);
        Assert.True(cursor.Length <= AuditCursor.MaxLength);
        Assert.DoesNotContain(Org.ToString("N"), cursor);
        Assert.True(AuditCursor.TryParse(Key, cursor, Org, From, To, out var at2, out var id2));
        Assert.Equal((at, id), (at2, id2));
    }

    [Fact]
    public void Any_change_of_organization_window_key_or_a_flipped_character_is_rejected()
    {
        var cursor = AuditCursor.Create(Key, Org, From, To, From.AddDays(1), Guid.NewGuid());
        Assert.False(AuditCursor.TryParse(Key, cursor, Guid.NewGuid(), From, To, out _, out _));
        Assert.False(AuditCursor.TryParse(Key, cursor, Org, From.AddDays(1), To, out _, out _));
        Assert.False(AuditCursor.TryParse(Key, cursor, Org, From, To.AddDays(1), out _, out _));
        Assert.False(AuditCursor.TryParse(AuditCursor.DeriveKey("another-secret-another-secret-xx"), cursor, Org, From, To, out _, out _));
        var flipped = (cursor[0] == 'A' ? "B" : "A") + cursor[1..];
        Assert.False(AuditCursor.TryParse(Key, flipped, Org, From, To, out _, out _));
        Assert.False(AuditCursor.TryParse(Key, "", Org, From, To, out _, out _));
        Assert.False(AuditCursor.TryParse(Key, new string('A', 500), Org, From, To, out _, out _));
        Assert.False(AuditCursor.TryParse(Key, "!!not-base64!!", Org, From, To, out _, out _));
    }
}
