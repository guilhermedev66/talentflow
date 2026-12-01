using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;

namespace TalentFlow.IntegrationTests.Adversarial;

[Collection(AdversarialCollection.Name)]
public sealed class MembershipAdversarialTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    [Fact]
    public async Task Last_organization_admin_cannot_be_removed_or_demoted()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var selfMembership = await InDbAsync(db => db.Memberships.IgnoreQueryFilters()
            .Where(m => m.OrganizationId == org.Id && m.UserId == admin.UserId && m.RemovedAt == null)
            .Select(m => m.Id).SingleAsync());

        Assert.Equal(HttpStatusCode.Conflict, (await OrgGetAsync("DELETE", org.Id, admin, org.Id, selfMembership)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await OrgGetAsync("PATCH", org.Id, admin, org.Id, selfMembership, new { role = "Recruiter" })).StatusCode);
        var remainsAdmin = await InDbAsync(db => db.Memberships.IgnoreQueryFilters()
            .AnyAsync(m => m.Id == selfMembership && m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin));
        Assert.True(remainsAdmin);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)]
    [InlineData(6)] [InlineData(7)] [InlineData(8)] [InlineData(9)] [InlineData(10)]
    [InlineData(11)] [InlineData(12)] [InlineData(13)] [InlineData(14)] [InlineData(15)]
    public async Task Two_concurrent_admin_demotions_preserve_at_least_one_admin(int iteration)
    {
        var adminA = await CreateSessionAsync();
        var adminB = await CreateSessionAsync();
        var org = await CreateOrgAsync(adminA);
        var membershipB = await AddMemberAsync(adminA, org.Id, adminB.Email, "OrganizationAdmin");
        var membershipA = await InDbAsync(db => db.Memberships.IgnoreQueryFilters()
            .Where(m => m.OrganizationId == org.Id && m.UserId == adminA.UserId && m.RemovedAt == null)
            .Select(m => m.Id).SingleAsync());

        var first = OrgGetAsync("PATCH", org.Id, adminA, org.Id, membershipB, new { role = "Recruiter" });
        var second = OrgGetAsync("PATCH", org.Id, adminB, org.Id, membershipA, new { role = "Recruiter" });
        var responses = await Task.WhenAll(first, second);
        var outcome = (responses[0].StatusCode, responses[1].StatusCode);
        var validOutcomes = new[]
        {
            (HttpStatusCode.OK, HttpStatusCode.Conflict),
            (HttpStatusCode.OK, HttpStatusCode.NotFound),
            (HttpStatusCode.NotFound, HttpStatusCode.OK),
        };
        Assert.Contains(outcome, validOutcomes);

        var activeRoles = await InDbAsync(db => db.Memberships.IgnoreQueryFilters()
            .Where(m => m.OrganizationId == org.Id && m.RemovedAt == null)
            .Select(m => new { m.UserId, m.Role }).ToListAsync());
        Assert.True(activeRoles.Count(m => m.Role == OrganizationRole.OrganizationAdmin) >= 1,
            $"Iteration {iteration}: concurrent membership changes removed every active organization admin.");
        if (outcome.Item1 == HttpStatusCode.NotFound)
            Assert.Contains(activeRoles, m => m.UserId == adminB.UserId && m.Role == OrganizationRole.OrganizationAdmin);
        if (outcome.Item2 == HttpStatusCode.NotFound)
            Assert.Contains(activeRoles, m => m.UserId == adminA.UserId && m.Role == OrganizationRole.OrganizationAdmin);
    }

    [Fact]
    public async Task User_can_create_at_most_three_organizations()
    {
        var user = await CreateSessionAsync();
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.Created, (await CreateOrganizationResponseAsync(user, $"limit-{Guid.NewGuid():N}")).StatusCode);

        var fourth = await CreateOrganizationResponseAsync(user, $"limit-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.TooManyRequests, fourth.StatusCode);
        var mine = OrgRequest(HttpMethod.Get, "/api/organizations", user, Guid.Empty);
        mine.Headers.Remove("X-Organization-Id");
        var response = await Client.SendAsync(mine);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(3, json.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Concurrent_duplicate_invitation_returns_one_created_and_one_conflict()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var target = await RegisterAsync();
        var addOne = AddMemberResponseAsync(admin, org.Id, target.Email);
        var addTwo = AddMemberResponseAsync(admin, org.Id, target.Email);
        var responses = await Task.WhenAll(addOne, addTwo);

        Assert.Contains((responses[0].StatusCode, responses[1].StatusCode), new[]
        {
            (HttpStatusCode.Created, HttpStatusCode.Conflict),
            (HttpStatusCode.Conflict, HttpStatusCode.Created)
        });
        var activeCount = await InDbAsync(db => db.OrganizationInvitations.IgnoreQueryFilters()
            .CountAsync(i => i.OrganizationId == org.Id && i.Email == target.Email && i.Status == TalentFlow.Domain.Invitations.InvitationStatus.Pending));
        Assert.Equal(1, activeCount);
    }

    private async Task<HttpResponseMessage> AddMemberResponseAsync(Session admin, Guid orgId, string email)
    {
        using var request = OrgRequest(HttpMethod.Post, $"/api/organizations/{orgId}/invitations", admin, orgId);
        request.Content = System.Net.Http.Json.JsonContent.Create(new { email, role = "Recruiter" });
        return await Client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> CreateOrganizationResponseAsync(Session user, string slug)
    {
        using var request = AuthorizedRequest(HttpMethod.Post, "/api/organizations", user);
        request.Content = System.Net.Http.Json.JsonContent.Create(new { name = "limit test", slug });
        return await Client.SendAsync(request);
    }
}
