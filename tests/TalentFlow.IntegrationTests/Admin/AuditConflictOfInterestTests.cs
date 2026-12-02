using System.Net;
using System.Text.Json;
using Npgsql;
using TalentFlow.IntegrationTests.Adversarial;
using TalentFlow.IntegrationTests.Adversarial.M7;

namespace TalentFlow.IntegrationTests.Admin;

/// <summary>M8 R2: an admin who is also a candidate of the organization never reads events about notes that can no longer be tied to someone else's application.</summary>
[Collection(AdversarialCollection.Name)]
public sealed class AuditConflictOfInterestTests(PostgresFixture postgres) : InterviewAdversarialTestBase(postgres)
{
    private async Task InsertAsync(Guid orgId, string action, string targetType, string targetId)
    {
        await using var connection = new NpgsqlConnection(Postgres.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO \"AuditEvents\" (\"Id\",\"At\",\"ActorUserId\",\"OrganizationId\",\"Action\",\"TargetType\",\"TargetId\",\"Ip\") VALUES (@id,now(),NULL,@org,@action,@tt,@tid,NULL)", connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("org", orgId);
        command.Parameters.AddWithValue("action", action);
        command.Parameters.AddWithValue("tt", targetType);
        command.Parameters.AddWithValue("tid", targetId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<string>> ActionsAsync(Session who, Guid orgId)
    {
        using var res = await SendAsync(HttpMethod.Get, $"/api/organizations/{orgId}/audit-events?pageSize=50", who, orgHeader: orgId);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("action").GetString()!).ToList();
    }

    [Fact]
    public async Task Note_events_of_notes_that_no_longer_exist_are_hidden_from_an_admin_who_is_also_a_candidate()
    {
        var job = await CreateJobAsync();
        var admin2 = await CreateCandidateReadyAsync("Admin Candidate");
        using (var apply = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", admin2.Session,
            new { coverLetter = "Hello.", shareContactInfo = false, shareProfileDetails = false }))
            Assert.Equal(HttpStatusCode.Created, apply.StatusCode);
        await AddMemberSessionAsync(job.Admin, job.OrgId, admin2.Session, "OrganizationAdmin");

        // Notes that were physically deleted: no row is left to prove which application they belonged to.
        var gone = Guid.NewGuid().ToString();
        foreach (var action in new[] { "note.created", "note.updated", "note.deleted" }) await InsertAsync(job.OrgId, action, "ApplicationNote", gone);

        var plain = await ActionsAsync(job.Admin, job.OrgId);
        Assert.Equal(3, plain.Count(a => a.StartsWith("note.")));   // an admin with no candidacy still sees the organizational history

        var conflicted = await ActionsAsync(await LoginAsync(admin2.Session.Email) with { UserId = admin2.Session.UserId, Email = admin2.Session.Email }, job.OrgId);
        Assert.DoesNotContain(conflicted, a => a.StartsWith("note."));
    }
}
