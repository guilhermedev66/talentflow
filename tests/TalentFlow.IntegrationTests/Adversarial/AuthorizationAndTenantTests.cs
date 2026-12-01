using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace TalentFlow.IntegrationTests.Adversarial;

[Collection(AdversarialCollection.Name)]
public sealed class AuthorizationAndTenantTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    [Fact]
    public async Task Registration_ignores_role_organization_and_admin_escalation_fields()
    {
        var (userId, _) = await RegisterAsync();
        var profile = await InDbAsync(async db => new
        {
            Roles = await (from userRole in db.UserRoles
                           join role in db.Roles on userRole.RoleId equals role.Id
                           where userRole.UserId == userId
                           select role.Name).ToListAsync(),
            MembershipCount = await db.Memberships.IgnoreQueryFilters().CountAsync(m => m.UserId == userId)
        });
        Assert.Equal(["Candidate"], profile.Roles);
        Assert.Equal(0, profile.MembershipCount);
    }

    [Fact]
    public async Task User_without_membership_cannot_access_foreign_organization()
    {
        var owner = await CreateSessionAsync();
        var outsider = await CreateSessionAsync();
        var org = await CreateOrgAsync(owner);
        using var request = OrgRequest(HttpMethod.Get, $"/api/organizations/{org.Id}", outsider, org.Id);
        var response = await Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Foreign_organization_header_is_rejected_without_data()
    {
        var ownerA = await CreateSessionAsync();
        var ownerB = await CreateSessionAsync();
        var orgA = await CreateOrgAsync(ownerA);
        var orgB = await CreateOrgAsync(ownerB);
        using var request = OrgRequest(HttpMethod.Get, $"/api/organizations/{orgA.Id}", ownerA, orgB.Id);
        var response = await Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var error = await response.Content.ReadAsStringAsync();
        using (var problem = System.Text.Json.JsonDocument.Parse(error))
            Assert.Equal(404, problem.RootElement.GetProperty("status").GetInt32());
        Assert.DoesNotContain("QA organization", error, StringComparison.Ordinal);
        Assert.DoesNotContain(orgB.Id.ToString(), error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Route_organization_must_equal_resolved_tenant()
    {
        var ownerA = await CreateSessionAsync();
        var ownerB = await CreateSessionAsync();
        var orgA = await CreateOrgAsync(ownerA);
        var orgB = await CreateOrgAsync(ownerB);
        using var request = OrgRequest(HttpMethod.Get, $"/api/organizations/{orgB.Id}", ownerA, orgA.Id);
        var response = await Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Organization_admin_of_A_gets_404_for_get_patch_delete_in_B()
    {
        var adminA = await CreateSessionAsync();
        var adminB = await CreateSessionAsync();
        var orgA = await CreateOrgAsync(adminA);
        var orgB = await CreateOrgAsync(adminB);
        var target = await RegisterAsync();
        var memberId = await AddMemberAsync(adminB, orgB.Id, target.Email, "Recruiter");

        Assert.Equal(HttpStatusCode.NotFound, (await OrgGetAsync("GET", orgB.Id, adminA, orgB.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await OrgGetAsync("PATCH", orgB.Id, adminA, orgB.Id, memberId, new { role = "OrganizationAdmin" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await OrgGetAsync("DELETE", orgB.Id, adminA, orgB.Id, memberId)).StatusCode);
        Assert.NotEqual(orgA.Id, orgB.Id);
    }

    [Fact]
    public async Task Recruiter_cannot_manage_members()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var recruiter = await RegisterAsync();
        var recruiterMembership = await AddMemberAsync(admin, org.Id, recruiter.Email, "Recruiter");
        var victim = await RegisterAsync();
        var victimMembership = await AddMemberAsync(admin, org.Id, victim.Email, "Recruiter");

        var recruiterSession = await LoginAsync(recruiter.Email) with { UserId = recruiter.Id, Email = recruiter.Email };
        var listing = OrgRequest(HttpMethod.Get, $"/api/organizations/{org.Id}/members", recruiterSession, org.Id);
        // docs/API_CONTRACTS.md: GET /members is OrganizationAdmin-only, so a Recruiter gets 404 (contract restored; N1).
        Assert.Equal(HttpStatusCode.NotFound, (await Client.SendAsync(listing)).StatusCode);
        // M7: members are invited, never added directly. A Recruiter cannot invite (uniform 404) and the old POST route no longer exists.
        using var add = OrgRequest(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations", recruiterSession, org.Id);
        add.Content = System.Net.Http.Json.JsonContent.Create(new { email = victim.Email, role = "Recruiter" });
        Assert.Equal(HttpStatusCode.NotFound, (await Client.SendAsync(add)).StatusCode);
        using var legacy = OrgRequest(HttpMethod.Post, $"/api/organizations/{org.Id}/members", recruiterSession, org.Id);
        legacy.Content = System.Net.Http.Json.JsonContent.Create(new { email = victim.Email, role = "Recruiter" });
        Assert.Contains((await Client.SendAsync(legacy)).StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        Assert.Equal(HttpStatusCode.NotFound, (await OrgGetAsync("PATCH", org.Id, recruiterSession, org.Id, victimMembership, new { role = "OrganizationAdmin" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await OrgGetAsync("PATCH", org.Id, recruiterSession, org.Id, victimMembership, new { role = "invalid-role" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await OrgGetAsync("DELETE", org.Id, recruiterSession, org.Id, victimMembership)).StatusCode);
        Assert.NotEqual(Guid.Empty, recruiterMembership);
    }

    [Fact]
    public async Task Invalid_role_by_cross_tenant_caller_is_404_not_400()
    {
        var adminA = await CreateSessionAsync();
        var adminB = await CreateSessionAsync();
        var orgA = await CreateOrgAsync(adminA);
        var orgB = await CreateOrgAsync(adminB);
        using var request = OrgRequest(HttpMethod.Patch, $"/api/organizations/{orgB.Id}/members/{Guid.NewGuid()}", adminA, orgB.Id);
        request.Content = System.Net.Http.Json.JsonContent.Create(new { role = "invalid-role" });
        var response = await Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.NotEqual(orgA.Id, orgB.Id);
    }

    [Fact]
    public async Task Deactivated_organization_rejects_all_member_routes_with_404()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var member = await RegisterAsync();
        var membershipId = await AddMemberAsync(admin, org.Id, member.Email, "Recruiter");
        await InDbAsync(async db =>
        {
            var organization = await db.Organizations.SingleAsync(x => x.Id == org.Id);
            organization.Deactivate();
            await db.SaveChangesAsync();
        });

        Assert.Equal(HttpStatusCode.NotFound, (await MemberRouteAsync(HttpMethod.Get, org.Id, admin, null, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await MemberRouteAsync(HttpMethod.Post, org.Id, admin, null,
            new { email = $"missing-{Guid.NewGuid():N}@example.test", role = "Recruiter" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await MemberRouteAsync(HttpMethod.Patch, org.Id, admin, membershipId, new { role = "OrganizationAdmin" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await MemberRouteAsync(HttpMethod.Delete, org.Id, admin, membershipId, null)).StatusCode);
    }

    [Fact]
    public async Task Invitation_response_does_not_disclose_target_user_id_or_display_name_and_is_identical_for_unknown_accounts()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var target = await RegisterAsync();
        async Task<(HttpStatusCode Status, JsonElement Body)> Invite(string email)
        {
            using var request = OrgRequest(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations", admin, org.Id);
            request.Content = System.Net.Http.Json.JsonContent.Create(new { email, role = "Recruiter" });
            var response = await Client.SendAsync(request);
            return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone());
        }
        var existing = await Invite(target.Email);
        var unknown = await Invite($"nobody-{Guid.NewGuid():N}@example.test");
        Assert.Equal(HttpStatusCode.Created, existing.Status);
        Assert.Equal(HttpStatusCode.Created, unknown.Status);
        Assert.False(existing.Body.TryGetProperty("userId", out _));
        Assert.False(existing.Body.TryGetProperty("displayName", out _));
        Assert.False(existing.Body.TryGetProperty("token", out _));
        Assert.Equal(existing.Body.EnumerateObject().Select(p => p.Name).Order(), unknown.Body.EnumerateObject().Select(p => p.Name).Order());   // same shape
    }

    private async Task<HttpResponseMessage> MemberRouteAsync(HttpMethod method, Guid orgId, Session admin, Guid? membershipId, object? body)
    {
        var suffix = membershipId is null ? "/members" : $"/members/{membershipId}";
        using var request = OrgRequest(method, $"/api/organizations/{orgId}{suffix}", admin, orgId);
        if (body is not null) request.Content = System.Net.Http.Json.JsonContent.Create(body);
        return await Client.SendAsync(request);
    }
}
