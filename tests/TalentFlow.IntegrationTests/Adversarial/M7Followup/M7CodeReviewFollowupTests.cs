using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentFlow.Domain.Notifications;
using TalentFlow.Infrastructure.Notifications;

namespace TalentFlow.IntegrationTests.Adversarial.M7Followup;

/// <summary>Regression tests for docs/security/M7_CODE_REVIEW.md I5 (competing member reads rivals' interviews), I6 (poison notification) and O3 (closed interviews keep their link).</summary>
[Collection(AdversarialCollection.Name)]
public sealed class M7CodeReviewFollowupTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    private const string Pdf = "%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n";
    private const string Link = "https://meet.example.com/room/RIVAL_LINK_CANARY";
    private sealed record Setup(Session Admin, Guid OrgId, Guid JobId, Dictionary<string, Guid> Stages);

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, Session user, object? body = null, string? ifMatch = null, Guid? orgHeader = null)
    {
        using var request = orgHeader is null ? AuthorizedRequest(method, path, user) : OrgRequest(method, path, user, orgHeader.Value);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await Client.SendAsync(request);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private async Task<Setup> JobAsync(Session? admin = null, Guid? orgId = null)
    {
        admin ??= await CreateSessionAsync();
        var org = orgId ?? (await CreateOrgAsync(admin)).Id;
        var create = await Send(HttpMethod.Post, $"/api/organizations/{org}/jobs", admin, new
        {
            title = "Backend Engineer", description = "Build APIs.", location = "Remote", workMode = "Remote", employmentType = "FullTime", seniority = "Senior", showSalary = false
        }, orgHeader: org);
        var jobId = (await Json(create)).GetProperty("id").GetGuid();
        var etag = create.Headers.ETag!.Tag;
        await Send(HttpMethod.Post, $"/api/organizations/{org}/jobs/{jobId}/requirements", admin, new { kind = "Skill", text = "C#", isRequired = true }, etag, org);
        etag = (await Send(HttpMethod.Get, $"/api/organizations/{org}/jobs/{jobId}", admin, orgHeader: org)).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"/api/organizations/{org}/jobs/{jobId}/publish", admin, new { }, etag, org)).StatusCode);
        var stages = await Json(await Send(HttpMethod.Get, $"/api/organizations/{org}/jobs/{jobId}/stages", admin, orgHeader: org));
        return new Setup(admin, org, jobId, stages.EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!, s => s.GetProperty("id").GetGuid()));
    }

    private async Task<Session> CandidateAsync()
    {
        var c = await CreateSessionAsync();
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Put, "/api/candidates/me/profile", c, new
        {
            fullName = "Ada Candidate", headline = "Engineer", summary = "x", phone = "+55 11 99999-0000", city = "Sao Paulo", state = "SP", country = "BR", visibility = "VisibleToApplied"
        })).StatusCode);
        using var request = AuthorizedRequest(HttpMethod.Post, "/api/candidates/me/resumes", c);
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.ASCII.GetBytes(Pdf));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        content.Add(file, "file", "cv.pdf");
        request.Content = content;
        Assert.Equal(HttpStatusCode.Created, (await Client.SendAsync(request)).StatusCode);
        return c;
    }

    private static string AppPath(Setup s, Guid id) => $"/api/organizations/{s.OrgId}/jobs/{s.JobId}/applications/{id}";

    private async Task<Guid> ApplyAsync(Setup s, Session candidate) =>
        (await Json(await Send(HttpMethod.Post, $"/api/jobs/{s.JobId}/applications", candidate, new { shareContactInfo = true, shareProfileDetails = true }))).GetProperty("id").GetGuid();

    private async Task MoveToInterviewAsync(Setup s, Guid appId)
    {
        foreach (var stage in new[] { "Resume Screening", "Assessment", "HR Interview" })
        {
            var etag = (await Send(HttpMethod.Get, AppPath(s, appId), s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;
            Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{AppPath(s, appId)}/move", s.Admin, new { targetStageId = s.Stages[stage] }, etag, s.OrgId)).StatusCode);
        }
    }

    private async Task<Guid> InterviewAsync(Setup s, Guid appId, Guid leadUserId, int day)
    {
        var start = new DateTimeOffset(DateTimeOffset.UtcNow.Date.AddDays(day).AddHours(10), TimeSpan.Zero);
        var res = await Send(HttpMethod.Post, $"{AppPath(s, appId)}/interviews", s.Admin, new
        {
            startsAt = start.ToString("o"), durationMinutes = 60, mode = "Online", meetingUrl = Link, participants = new[] { new { userId = leadUserId, role = "Lead" } }
        }, orgHeader: s.OrgId);
        Assert.True(res.StatusCode == HttpStatusCode.Created, $"{(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return (await Json(res)).GetProperty("id").GetGuid();
    }

    [Fact]
    [Trait("finding", "M7-CR-I5")]
    public async Task A_member_who_competes_for_the_job_cannot_read_the_rivals_interviews_but_can_on_other_jobs()
    {
        var s = await JobAsync();
        var reg = await RegisterAsync();
        await AddMemberAsync(s.Admin, s.OrgId, reg.Email, "Recruiter");
        var lead = await LoginAsync(reg.Email) with { UserId = reg.Id, Email = reg.Email };
        // U applied to job J before becoming a member.
        var rival = await CandidateAsync();
        var rivalApp = await ApplyAsync(s, rival);
        var peer = await CandidateAsync();
        var peerApp = await ApplyAsync(s, peer);
        await MoveToInterviewAsync(s, peerApp);
        var peerInterview = await InterviewAsync(s, peerApp, lead.UserId, 4);
        await AddMemberAsync(s.Admin, s.OrgId, rival.Email, "Recruiter");
        var asMember = await LoginAsync(rival.Email) with { UserId = rival.UserId, Email = rival.Email };

        var violations = new List<string>();
        foreach (var path in new[] { $"{AppPath(s, peerApp)}/interviews", $"{AppPath(s, peerApp)}/interviews/{peerInterview}" })
        {
            using var res = await Send(HttpMethod.Get, path, asMember, orgHeader: s.OrgId);
            var body = await res.Content.ReadAsStringAsync();
            if (res.StatusCode != HttpStatusCode.NotFound || body.Contains("RIVAL_LINK_CANARY")) violations.Add($"GET {path} -> {(int)res.StatusCode}");
        }
        Assert.True(violations.Count == 0, "A competing member read a rival's interview:\n- " + string.Join("\n- ", violations));
        Assert.NotNull(rivalApp.ToString());

        // On ANOTHER job of the same organization, where the member is not a candidate, the read works.
        var s2 = await JobAsync(s.Admin, s.OrgId);
        var other = await CandidateAsync();
        var otherApp = await ApplyAsync(s2, other);
        await MoveToInterviewAsync(s2, otherApp);
        var otherInterview = await InterviewAsync(s2, otherApp, lead.UserId, 5);
        var ok = await Send(HttpMethod.Get, $"{AppPath(s2, otherApp)}/interviews/{otherInterview}", asMember, orgHeader: s2.OrgId);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    [Trait("finding", "M7-CR-O3")]
    public async Task A_closed_interview_keeps_neither_link_nor_location_on_the_recruiter_view()
    {
        var s = await JobAsync();
        var reg = await RegisterAsync();
        await AddMemberAsync(s.Admin, s.OrgId, reg.Email, "Recruiter");
        var candidate = await CandidateAsync();
        var appId = await ApplyAsync(s, candidate);
        await MoveToInterviewAsync(s, appId);
        var id = await InterviewAsync(s, appId, reg.Id, 6);
        var path = $"{AppPath(s, appId)}/interviews/{id}";
        var open = await Json(await Send(HttpMethod.Get, path, s.Admin, orgHeader: s.OrgId));
        Assert.Equal(Link, open.GetProperty("meetingUrl").GetString());
        var tag = (await Send(HttpMethod.Get, path, s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{path}/cancel", s.Admin, null, tag, s.OrgId)).StatusCode);
        var closed = await (await Send(HttpMethod.Get, path, s.Admin, orgHeader: s.OrgId)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("RIVAL_LINK_CANARY", closed);
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(closed).RootElement.GetProperty("meetingUrl").ValueKind);
    }

    [Fact]
    [Trait("finding", "M7-CR-I6")]
    public async Task A_notification_stuck_in_processing_after_the_fifth_attempt_is_marked_dead_not_sent_again()
    {
        var admin = await CreateSessionAsync();
        var key = "followup:" + Guid.NewGuid().ToString("N");
        var id = await InDbAsync(async db =>
        {
            var n = new Notification(admin.UserId, null, NotificationType.ApplicationClosed, new Dictionary<string, string>(), key, DateTimeOffset.UtcNow);
            db.Notifications.Add(n);
            await db.SaveChangesAsync();
            return n.Id;
        });
        await InDbAsync(db => db.Notifications.Where(n => n.Id == id).ExecuteUpdateAsync(x => x
            .SetProperty(n => n.DeliveryStatus, DeliveryStatus.Processing).SetProperty(n => n.Attempts, 5).SetProperty(n => n.LockedUntil, DateTimeOffset.UtcNow.AddMinutes(-5))));

        using var scope = CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<InMemoryNotificationSender>();
        var worker = scope.ServiceProvider.GetRequiredService<NotificationDispatcher>();
        while (await worker.DispatchOnceAsync(CancellationToken.None) > 0) { }
        Assert.DoesNotContain(sender.Sent, d => d.NotificationId == id);
        var row = await InDbAsync(db => db.Notifications.Where(n => n.Id == id).Select(n => new { n.DeliveryStatus, n.Attempts }).SingleAsync());
        Assert.Equal((DeliveryStatus.Dead, 5), (row.DeliveryStatus, row.Attempts));
    }
}
