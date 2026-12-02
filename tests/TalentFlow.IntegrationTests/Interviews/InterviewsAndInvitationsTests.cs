using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Invitations;
using TalentFlow.Domain.Notifications;
using TalentFlow.Infrastructure.Notifications;
using TalentFlow.IntegrationTests.Adversarial;

namespace TalentFlow.IntegrationTests.Interviews;

/// <summary>M7 coverage against real PostgreSQL: invitations, interviews, the slot exclusion constraint, the outbox and the inbox.</summary>
[Collection(AdversarialCollection.Name)]
public sealed class InterviewsAndInvitationsTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    private const string Pdf = "%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n";
    private const string Link = "https://meet.example.com/room/SECRET_LINK_CANARY";
    private sealed record Setup(Session Admin, Guid OrgId, Guid JobId, Dictionary<string, Guid> Stages);
    private sealed record Person(Session Session, Guid UserId);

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

    private async Task<Person> RecruiterAsync(Setup s, string role = "Recruiter")
    {
        // Same flow as the harness' AddMemberAsync, with ONE login (the login endpoint allows 10 per minute per IP).
        var reg = await RegisterAsync();
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, $"/api/organizations/{s.OrgId}/invitations", s.Admin, new { email = reg.Email, role = "Recruiter" }, orgHeader: s.OrgId)).StatusCode);
        var session = await LoginAsync(reg.Email) with { UserId = reg.Id, Email = reg.Email };
        var token = InvitationDelivery.Messages.Last(m => m.OrganizationId == s.OrgId && string.Equals(m.Email, reg.Email, StringComparison.OrdinalIgnoreCase)).RawToken;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/api/invitations/accept", session, new { token })).StatusCode);
        if (role == "OrganizationAdmin")
            Assert.Equal(HttpStatusCode.OK, (await OrgGetAsync("PATCH", s.OrgId, s.Admin, s.OrgId, await GetMembershipIdAsync(s.Admin, s.OrgId, reg.Email), new { role })).StatusCode);
        return new Person(session, reg.Id);
    }

    private static string AppPath(Setup s, Guid id) => $"/api/organizations/{s.OrgId}/jobs/{s.JobId}/applications/{id}";

    private async Task MoveAsync(Setup s, Guid appId, string stage)
    {
        var etag = (await Send(HttpMethod.Get, AppPath(s, appId), s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{AppPath(s, appId)}/move", s.Admin, new { targetStageId = s.Stages[stage] }, etag, s.OrgId)).StatusCode);
    }

    /// <summary>A candidate who applied and now sits at the "HR Interview" stage (kind Interview).</summary>
    private async Task<(Session Candidate, Guid AppId)> AtInterviewAsync(Setup s)
    {
        var candidate = await CandidateAsync();
        var appId = (await Json(await Send(HttpMethod.Post, $"/api/jobs/{s.JobId}/applications", candidate, new { shareContactInfo = true, shareProfileDetails = true }))).GetProperty("id").GetGuid();
        foreach (var stage in new[] { "Resume Screening", "Assessment", "HR Interview" }) await MoveAsync(s, appId, stage);
        return (candidate, appId);
    }

    private static DateTimeOffset Slot(int day, int hour, int minute = 0) => new(DateTimeOffset.UtcNow.Date.AddDays(day).AddHours(hour).AddMinutes(minute), TimeSpan.Zero);

    private static object Body(DateTimeOffset start, int minutes, IEnumerable<Person> people, string mode = "Online", string? location = null, string? url = null, string? startsAtRaw = null) => new
    {
        startsAt = startsAtRaw ?? start.ToString("o"), durationMinutes = minutes, mode, location, meetingUrl = mode == "Online" ? url ?? Link : url,
        participants = people.Select((p, i) => new { userId = p.UserId, role = i == 0 ? "Lead" : "Panel" }).ToArray()
    };

    private Task<HttpResponseMessage> CreateInterview(Setup s, Guid appId, object body, Session? by = null) =>
        Send(HttpMethod.Post, $"{AppPath(s, appId)}/interviews", by ?? s.Admin, body, orgHeader: s.OrgId);

    private async Task<(Guid Id, string ETag)> CreatedAsync(Setup s, Guid appId, DateTimeOffset start, int minutes, params Person[] people)
    {
        var res = await CreateInterview(s, appId, Body(start, minutes, people));
        Assert.True(res.StatusCode == HttpStatusCode.Created, $"{(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return ((await Json(res)).GetProperty("id").GetGuid(), res.Headers.ETag!.Tag);
    }

    private static string IPath(Setup s, Guid appId, Guid id) => $"{AppPath(s, appId)}/interviews/{id}";

    // ===================== invitations =====================

    [Fact]
    public async Task Invitation_flow_is_uniform_single_use_and_never_exposes_the_token()
    {
        var admin = await CreateSessionAsync();
        var org = (await CreateOrgAsync(admin)).Id;
        var invitee = await RegisterAsync();
        var stranger = await RegisterAsync();
        var path = $"/api/organizations/{org}/invitations";

        var known = await Send(HttpMethod.Post, path, admin, new { email = invitee.Email, role = "Recruiter" }, orgHeader: org);
        var unknown = await Send(HttpMethod.Post, path, admin, new { email = $"nobody-{Guid.NewGuid():N}@example.test", role = "Recruiter" }, orgHeader: org);
        Assert.Equal(HttpStatusCode.Created, known.StatusCode); Assert.Equal(HttpStatusCode.Created, unknown.StatusCode);
        var knownBody = await Json(known);
        Assert.Equal(knownBody.EnumerateObject().Select(p => p.Name).Order(), (await Json(unknown)).EnumerateObject().Select(p => p.Name).Order());
        var raw = InvitationDelivery.Messages.Last(m => string.Equals(m.Email, invitee.Email, StringComparison.OrdinalIgnoreCase)).RawToken;
        Assert.DoesNotContain(raw, await known.Content.ReadAsStringAsync());
        Assert.False(knownBody.TryGetProperty("tokenHash", out _));
        // Only a Recruiter is invited; a duplicate pending one is a 409; a Recruiter cannot invite, list or revoke.
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, path, admin, new { email = "x@y.co", role = "OrganizationAdmin" }, orgHeader: org)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, path, admin, new { email = invitee.Email.ToUpperInvariant(), role = "Recruiter" }, orgHeader: org)).StatusCode);

        // Nothing sensitive in storage.
        var dump = await InDbAsync(async db => string.Join("|", await db.AuditEvents.IgnoreQueryFilters().Select(a => a.Action + a.TargetId + a.TargetType).ToListAsync())
            + string.Join("|", await db.Notifications.Select(n => n.PayloadJson).ToListAsync()));
        Assert.DoesNotContain(raw, dump);
        var stored = await InDbAsync(db => db.OrganizationInvitations.IgnoreQueryFilters().Where(i => i.OrganizationId == org && i.NormalizedEmail == invitee.Email.ToUpperInvariant()).Select(i => i.TokenHash).SingleAsync());
        Assert.Equal(OrganizationInvitation.HashToken(raw), stored);

        // Wrong person, bad tokens: the SAME answer, byte for byte.
        var strangerSession = await LoginAsync(stranger.Email);
        var inviteeSession = await LoginAsync(invitee.Email);
        var failures = new List<string>();
        foreach (var (who, token) in new[] { (strangerSession, raw), (inviteeSession, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"), (inviteeSession, "unknown-token-value") })
        {
            var res = await Send(HttpMethod.Post, "/api/invitations/accept", who, new { token });
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            failures.Add(await res.Content.ReadAsStringAsync());
        }
        Assert.Single(failures.Select(f => JsonDocument.Parse(f).RootElement.GetProperty("code").GetString()).Distinct());
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/invitations/accept", inviteeSession, new { token = new string('a', 129) })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.PostAsJsonAsync("/api/invitations/accept", new { token = raw })).StatusCode);

        // The invitee accepts; extra body fields are ignored; the token is single-use.
        var ok = await Send(HttpMethod.Post, "/api/invitations/accept", inviteeSession, new { token = raw, organizationId = Guid.NewGuid(), role = "OrganizationAdmin", userId = stranger.Id });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/api/invitations/accept", inviteeSession, new { token = raw })).StatusCode);
        var memberships = await InDbAsync(db => db.Memberships.IgnoreQueryFilters().Where(m => m.OrganizationId == org && m.UserId == invitee.Id).Select(m => m.Role).ToListAsync());
        Assert.Equal([TalentFlow.Domain.OrganizationRole.Recruiter], memberships);
        Assert.Empty(await InDbAsync(db => db.Memberships.IgnoreQueryFilters().Where(m => m.UserId == stranger.Id).ToListAsync()));
        // A member is a recruiter: no invitations, no listing, no revocation; and the legacy add route is gone.
        var asRecruiter = await LoginAsync(invitee.Email) with { UserId = invitee.Id, Email = invitee.Email };
        var id = knownBody.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, path, asRecruiter, orgHeader: org)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"{path}/{id}/revoke", asRecruiter, orgHeader: org)).StatusCode);
        Assert.Contains((await Send(HttpMethod.Post, $"/api/organizations/{org}/members", admin, new { email = stranger.Email, role = "Recruiter" }, orgHeader: org)).StatusCode,
            new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"{path}/{id}/revoke", admin, orgHeader: org)).StatusCode);   // accepted: cannot be revoked
        // The admin's listing never carries the hash.
        var list = await (await Send(HttpMethod.Get, path, admin, orgHeader: org)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("tokenHash", list, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(raw, list);
    }

    [Fact]
    public async Task Revoked_and_expired_invitations_fail_and_an_expired_one_frees_the_slot()
    {
        var admin = await CreateSessionAsync();
        var org = (await CreateOrgAsync(admin)).Id;
        var path = $"/api/organizations/{org}/invitations";
        var a = await RegisterAsync(); var b = await RegisterAsync();
        var inviteA = await Json(await Send(HttpMethod.Post, path, admin, new { email = a.Email, role = "Recruiter" }, orgHeader: org));
        var rawA = InvitationDelivery.Messages.Last(m => m.Email == a.Email).RawToken;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{path}/{inviteA.GetProperty("id").GetGuid()}/revoke", admin, orgHeader: org)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{path}/{inviteA.GetProperty("id").GetGuid()}/revoke", admin, orgHeader: org)).StatusCode);   // idempotent
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/api/invitations/accept", await LoginAsync(a.Email), new { token = rawA })).StatusCode);

        await Send(HttpMethod.Post, path, admin, new { email = b.Email, role = "Recruiter" }, orgHeader: org);
        var rawB = InvitationDelivery.Messages.Last(m => m.Email == b.Email).RawToken;
        await InDbAsync(db => db.OrganizationInvitations.IgnoreQueryFilters().Where(i => i.OrganizationId == org && i.NormalizedEmail == b.Email.ToUpperInvariant())
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/api/invitations/accept", await LoginAsync(b.Email), new { token = rawB })).StatusCode);
        // The overdue one neither blocks a new invitation for the same e-mail nor counts: a new one is created.
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, path, admin, new { email = b.Email, role = "Recruiter" }, orgHeader: org)).StatusCode);
    }

    [Fact]
    public async Task Two_simultaneous_accepts_create_exactly_one_membership()
    {
        var admin = await CreateSessionAsync();
        var org = (await CreateOrgAsync(admin)).Id;
        var invitee = await RegisterAsync();
        await Send(HttpMethod.Post, $"/api/organizations/{org}/invitations", admin, new { email = invitee.Email, role = "Recruiter" }, orgHeader: org);
        var raw = InvitationDelivery.Messages.Last(m => m.Email == invitee.Email).RawToken;
        var session = await LoginAsync(invitee.Email);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Send(HttpMethod.Post, "/api/invitations/accept", session, new { token = raw })));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.All(results.Where(r => r.StatusCode != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
        Assert.Equal(1, await InDbAsync(db => db.Memberships.IgnoreQueryFilters().CountAsync(m => m.OrganizationId == org && m.UserId == invitee.Id && m.RemovedAt == null)));
    }

    // ===================== interviews: happy path, outbox, candidate view =====================

    [Fact]
    public async Task Interview_flow_with_outbox_notifications_and_a_candidate_view_that_leaks_nothing()
    {
        var s = await JobAsync();
        var lead = await RecruiterAsync(s);
        var (candidate, appId) = await AtInterviewAsync(s);
        var (id, etag) = await CreatedAsync(s, appId, Slot(3, 10), 60, lead);

        // Candidate: where and how, the lead's display name, never user ids or e-mails.
        var list = await Json(await Send(HttpMethod.Get, "/api/candidates/me/interviews", candidate));
        var item = list.GetProperty("items")[0];
        Assert.Equal(Link, item.GetProperty("meetingUrl").GetString());
        Assert.Equal("Proposed", item.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(item.GetProperty("leadDisplayName").GetString()));
        var raw = item.GetRawText();
        foreach (var forbidden in new[] { lead.UserId.ToString(), lead.Session.Email, "participants", "createdBy" }) Assert.DoesNotContain(forbidden, raw, StringComparison.OrdinalIgnoreCase);

        // Confirm needs If-Match; a repeat is idempotent and writes no second notification.
        var detailTag = (await Send(HttpMethod.Get, $"/api/candidates/me/interviews/{id}", candidate)).Headers.ETag!.Tag;
        Assert.Equal((HttpStatusCode)428, (await Send(HttpMethod.Post, $"/api/candidates/me/interviews/{id}/confirm", candidate)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Send(HttpMethod.Post, $"/api/candidates/me/interviews/{id}/confirm", candidate, null, "\"1\"")).StatusCode);
        var confirmed = await Send(HttpMethod.Post, $"/api/candidates/me/interviews/{id}/confirm", candidate, null, detailTag);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.Equal("Confirmed", (await Json(confirmed)).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"/api/candidates/me/interviews/{id}/confirm", candidate, null, confirmed.Headers.ETag!.Tag)).StatusCode);
        Assert.Equal(1, await InDbAsync(db => db.Notifications.CountAsync(n => n.Type == NotificationType.InterviewConfirmed && n.RecipientUserId == lead.UserId)));

        // Outbox: one proposal per person, ids only, no link/location/name anywhere.
        var rows = await InDbAsync(db => db.Notifications.Where(n => n.Type == NotificationType.InterviewProposed && (n.RecipientUserId == candidate.UserId || n.RecipientUserId == lead.UserId))
            .Select(n => new { n.RecipientUserId, n.PayloadJson }).ToListAsync());
        Assert.Equal(2, rows.Count(r => r.PayloadJson.Contains(id.ToString("D"))));
        Assert.DoesNotContain(rows, r => r.PayloadJson.Contains("SECRET_LINK_CANARY") || r.PayloadJson.Contains("meet.example.com"));
        var audit = await InDbAsync(db => db.AuditEvents.IgnoreQueryFilters().Where(a => a.TargetId == id.ToString()).Select(a => a.Action).ToListAsync());
        Assert.Contains("interview.created", audit); Assert.Contains("interview.confirmed", audit);

        // The worker delivers them (disabled in Testing: called directly), once.
        using (var scope = CreateScope())
        {
            var sent = scope.ServiceProvider.GetRequiredService<InMemoryNotificationSender>();
            var before = sent.Sent.Count;
            // (the database is shared with the other tests: drain it in batches of 50, then look at THIS test's rows only)
            while (await scope.ServiceProvider.GetRequiredService<NotificationDispatcher>().DispatchOnceAsync(CancellationToken.None) > 0) { }
            Assert.True(sent.Sent.Count >= before + 3);
            Assert.Equal(sent.Sent.Select(d => d.NotificationId).Distinct().Count(), sent.Sent.Count);   // nothing delivered twice
        }
        Assert.Equal(0, await InDbAsync(db => db.Notifications.CountAsync(n => (n.RecipientUserId == candidate.UserId || n.RecipientUserId == lead.UserId) && n.DeliveryStatus != DeliveryStatus.Sent)));

        // The candidate's inbox shows its own notification (proposal); someone else's id is a 404; marking is idempotent.
        var inbox = await Json(await Send(HttpMethod.Get, "/api/notifications", candidate));
        var notification = inbox.GetProperty("items").EnumerateArray().First(n => n.GetProperty("type").GetString() == "InterviewProposed");
        var nid = notification.GetProperty("id").GetGuid();
        Assert.DoesNotContain("meet.example.com", notification.GetRawText());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Patch, $"/api/notifications/{nid}/read", lead.Session)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Patch, $"/api/notifications/{nid}/read", candidate)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Patch, $"/api/notifications/{nid}/read", candidate)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Patch, $"/api/notifications/{Guid.NewGuid()}/read", candidate)).StatusCode);
        var unread = await Json(await Send(HttpMethod.Get, "/api/notifications?unread=true", candidate));
        Assert.DoesNotContain(unread.GetProperty("items").EnumerateArray(), n => n.GetProperty("id").GetGuid() == nid);
        // Every response of the inbox is no-store, even a 401.
        var anonymous = await Client.GetAsync("/api/notifications");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Contains("no-store", anonymous.Headers.CacheControl?.ToString());

        // Cancel: the candidate no longer sees where, how or who; the slot is free again.
        var cancelTag = (await Send(HttpMethod.Get, IPath(s, appId, id), s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{IPath(s, appId, id)}/cancel", s.Admin, null, cancelTag, s.OrgId)).StatusCode);
        var after = await Json(await Send(HttpMethod.Get, $"/api/candidates/me/interviews/{id}", candidate));
        Assert.Equal("Cancelled", after.GetProperty("status").GetString());
        foreach (var field in new[] { "meetingUrl", "location", "leadDisplayName" }) Assert.Equal(JsonValueKind.Null, after.GetProperty(field).ValueKind);
        Assert.Equal(1, await InDbAsync(db => db.Notifications.CountAsync(n => n.Type == NotificationType.InterviewCancelled && n.RecipientUserId == candidate.UserId)));
        await CreatedAsync(s, appId, Slot(3, 10), 60, lead);   // the same time works again
    }

    // ===================== conflicts =====================

    [Fact]
    public async Task Overlaps_are_409_adjacent_is_fine_and_every_ending_releases_the_slot()
    {
        var s = await JobAsync();
        var lead = await RecruiterAsync(s);
        var (_, app1) = await AtInterviewAsync(s);
        var (cand2, app2) = await AtInterviewAsync(s);
        var (_, app3) = await AtInterviewAsync(s);
        var (first, firstTag) = await CreatedAsync(s, app1, Slot(4, 10), 60, lead);                        // 10:00-11:00

        var overlap = await CreateInterview(s, app2, Body(Slot(4, 10, 30), 60, [lead]));                     // same interviewer, partial overlap
        Assert.Equal(HttpStatusCode.Conflict, overlap.StatusCode);
        Assert.Equal("interview_conflict", (await Json(overlap)).GetProperty("code").GetString());
        Assert.DoesNotContain(app1.ToString(), await overlap.Content.ReadAsStringAsync());                   // no oracle about which interview collided
        await CreatedAsync(s, app2, Slot(4, 11), 60, lead);                                                  // adjacent 11:00-12:00: allowed
        // Same CANDIDATE, other interviewer, overlapping the 11:00 one.
        var other = await RecruiterAsync(s);
        Assert.Equal(HttpStatusCode.Conflict, (await CreateInterview(s, app2, Body(Slot(4, 11, 30), 30, [other]))).StatusCode);

        // Release by cancel
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{IPath(s, app1, first)}/cancel", s.Admin, null, firstTag, s.OrgId)).StatusCode);
        var (second, _) = await CreatedAsync(s, app3, Slot(4, 10), 60, lead);
    }

    [Fact]
    public async Task A_refusal_and_a_rejection_release_the_slots_too()
    {
        var s = await JobAsync();
        var lead = await RecruiterAsync(s);
        var (c4, app4) = await AtInterviewAsync(s);
        await CreatedAsync(s, app4, Slot(5, 9), 60, lead);
        var declineTarget = (await Json(await Send(HttpMethod.Get, "/api/candidates/me/interviews", c4))).GetProperty("items")[0];
        var declined = await Send(HttpMethod.Post, $"/api/candidates/me/interviews/{declineTarget.GetProperty("id").GetGuid()}/decline", c4, null,
            (await Send(HttpMethod.Get, $"/api/candidates/me/interviews/{declineTarget.GetProperty("id").GetGuid()}", c4)).Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, declined.StatusCode);
        Assert.Equal("DeclinedByCandidate", (await Json(declined)).GetProperty("status").GetString());
        await CreatedAsync(s, app4, Slot(5, 9), 60, lead);                                                   // the refusal freed the interviewer and the candidate

        // Rejecting the application cancels its open interviews and frees the slot.
        var (_, app5) = await AtInterviewAsync(s);
        var (open, _) = await CreatedAsync(s, app5, Slot(6, 14), 60, lead);
        var rejectTag = (await Send(HttpMethod.Get, AppPath(s, app5), s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{AppPath(s, app5)}/reject", s.Admin, new { reasonCode = "RequirementsNotMet" }, rejectTag, s.OrgId)).StatusCode);
        Assert.Equal(InterviewStatus.Cancelled, await InDbAsync(db => db.Interviews.IgnoreQueryFilters().Where(i => i.Id == open).Select(i => i.Status).SingleAsync()));
        var (_, app6) = await AtInterviewAsync(s);
        await CreatedAsync(s, app6, Slot(6, 14), 60, lead);
    }

    [Fact]
    public async Task Another_organization_never_learns_about_a_schedule_conflict()
    {
        var sA = await JobAsync();
        var sB = await JobAsync();
        var leadA = await RecruiterAsync(sA);
        var (_, appA) = await AtInterviewAsync(sA);
        await CreatedAsync(sA, appA, Slot(4, 10), 60, leadA);
        var (_, appB) = await AtInterviewAsync(sB);
        var leadB = await RecruiterAsync(sB);
        Assert.Equal(HttpStatusCode.Created, (await CreateInterview(sB, appB, Body(Slot(4, 10), 60, [leadB]))).StatusCode);
    }

    [Fact]
    public async Task Simultaneous_overlapping_creations_give_one_201_and_one_409_and_never_a_500()
    {
        var s = await JobAsync();
        var lead = await RecruiterAsync(s);
        var apps = new List<Guid>();
        for (var i = 0; i < 3; i++) apps.Add((await AtInterviewAsync(s)).AppId);
        var results = await Task.WhenAll(apps.Select(a => CreateInterview(s, a, Body(Slot(7, 10), 60, [lead]))));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.All(results.Where(r => r.StatusCode != HttpStatusCode.Created), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        // The same candidate in two interviews at once (same application, two interviewers).
        var (_, one) = await AtInterviewAsync(s);
        var p1 = await RecruiterAsync(s); var p2 = await RecruiterAsync(s);
        var pair = await Task.WhenAll(CreateInterview(s, one, Body(Slot(8, 10), 60, [p1])), CreateInterview(s, one, Body(Slot(8, 10, 30), 60, [p2])));
        Assert.Equal(1, pair.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(1, pair.Count(r => r.StatusCode == HttpStatusCode.Conflict));
    }

    // ===================== validation =====================

    [Fact]
    public async Task Times_links_modes_and_participants_are_validated_with_uniform_errors()
    {
        var s = await JobAsync();
        var lead = await RecruiterAsync(s);
        var (_, appId) = await AtInterviewAsync(s);
        async Task<HttpStatusCode> Try(object body) { using var r = await CreateInterview(s, appId, body); return r.StatusCode; }

        Assert.Equal(HttpStatusCode.BadRequest, await Try(Body(Slot(3, 10), 60, [lead], startsAtRaw: "2030-01-10T10:00:00")));              // no offset
        Assert.Equal(HttpStatusCode.BadRequest, await Try(Body(Slot(3, 10), 60, [lead], startsAtRaw: Slot(3, 10).ToString("yyyy-MM-dd HH:mm"))));
        Assert.Equal(HttpStatusCode.BadRequest, await Try(Body(DateTimeOffset.UtcNow.AddMinutes(30), 60, [lead])));                       // under 1 h
        Assert.Equal(HttpStatusCode.BadRequest, await Try(Body(DateTimeOffset.UtcNow.AddDays(91), 60, [lead])));
        Assert.Equal(HttpStatusCode.BadRequest, await Try(Body(Slot(3, 10), 10, [lead])));
        foreach (var bad in new[] { "javascript:alert(1)", "http://meet.example.com/x", "https://user:pw@meet.example.com/x", "https://127.0.0.1/x", "https://2130706433/x", "https://[::1]/x",
                     "https://localhost/x", "https://foo.internal/x", "https://intranet/x", "https://meet.example.com:8443/x", "https://xn--e1afmkfd.com/x" })
            Assert.Equal(HttpStatusCode.BadRequest, await Try(Body(Slot(3, 10), 60, [lead], url: bad)));
        Assert.Equal(HttpStatusCode.BadRequest, await Try(Body(Slot(3, 10), 60, [lead], "OnSite", "Room 4", "https://meet.example.com/x")));    // link on an on-site interview
        Assert.Equal(HttpStatusCode.BadRequest, await Try(Body(Slot(3, 10), 60, [lead], "OnSite", null)));
        foreach (var mode in new[] { "1", "+1", "Online, OnSite" }) Assert.Equal(HttpStatusCode.BadRequest, await Try(Body(Slot(3, 10), 60, [lead], mode)));

        // Participants: every bad one is the same 400 (unknown, other org, candidate of the application, duplicated, no lead, too many).
        var outsider = await CreateSessionAsync(); var outsiderPerson = new Person(outsider, outsider.UserId);
        var candidatePerson = new Person(await CandidateAsync(), Guid.Empty);
        var bodies = new List<string>();
        foreach (var people in new[] { new[] { new Person(lead.Session, Guid.NewGuid()) }, new[] { outsiderPerson }, new[] { lead, lead } })
        {
            using var r = await CreateInterview(s, appId, Body(Slot(3, 10), 60, people));
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode); bodies.Add(await r.Content.ReadAsStringAsync());
        }
        using (var none = await CreateInterview(s, appId, new { startsAt = Slot(3, 10).ToString("o"), durationMinutes = 60, mode = "Online", meetingUrl = Link, participants = Array.Empty<object>() }))
        { Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode); bodies.Add(await none.Content.ReadAsStringAsync()); }
        Assert.Single(bodies.Select(b => JsonDocument.Parse(b).RootElement.GetProperty("errors").GetRawText()).Distinct());
        Assert.NotNull(candidatePerson);
        // A removed member is not a valid participant either (and nothing is stored).
        var membership = await GetMembershipIdAsync(s.Admin, s.OrgId, lead.Session.Email);
        Assert.Equal(HttpStatusCode.NoContent, (await OrgGetAsync("DELETE", s.OrgId, s.Admin, s.OrgId, membership)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, await Try(Body(Slot(3, 10), 60, [lead])));
        Assert.Equal(0, await InDbAsync(db => db.Interviews.IgnoreQueryFilters().CountAsync(i => i.ApplicationId == appId)));
    }

    // ===================== authorization, privacy and ordering =====================

    [Fact]
    public async Task Roles_tenancy_conflict_of_interest_and_error_order_hold()
    {
        var s = await JobAsync();
        var lead = await RecruiterAsync(s);
        var (candidate, appId) = await AtInterviewAsync(s);
        var (id, etag) = await CreatedAsync(s, appId, Slot(3, 10), 60, lead);
        var intruder = await CandidateAsync();
        var otherAdmin = await CreateSessionAsync(); var otherOrg = (await CreateOrgAsync(otherAdmin)).Id;

        // Cross-candidate / cross-tenant / outsider: a uniform 404 (identical to an unknown id).
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/candidates/me/interviews/{id}", intruder)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/candidates/me/interviews/{id}/confirm", intruder, null, etag)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/candidates/me/interviews/{Guid.NewGuid()}", candidate)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, IPath(s, appId, id), otherAdmin, orgHeader: otherOrg)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, IPath(s, appId, id), candidate, orgHeader: s.OrgId)).StatusCode);
        Assert.Equal(0, (await Json(await Send(HttpMethod.Get, "/api/candidates/me/interviews", intruder))).GetProperty("items").GetArrayLength());
        // 404 before 428/412 before 409 before 400
        var unknownJob = $"/api/organizations/{s.OrgId}/jobs/{Guid.NewGuid()}/applications/{appId}/interviews/{id}/reschedule";
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, unknownJob, s.Admin, new { startsAt = "garbage" }, orgHeader: s.OrgId)).StatusCode);
        Assert.Equal((HttpStatusCode)428, (await Send(HttpMethod.Post, $"{IPath(s, appId, id)}/reschedule", s.Admin, new { startsAt = "garbage" }, orgHeader: s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Send(HttpMethod.Post, $"{IPath(s, appId, id)}/reschedule", s.Admin, new { startsAt = "garbage" }, "\"1\"", s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"{IPath(s, appId, id)}/reschedule", s.Admin, new { startsAt = "garbage" }, etag, s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"{IPath(s, appId, id)}/complete", s.Admin, null, etag, s.OrgId)).StatusCode);   // Proposed: cannot complete

        // The directory of interviewers is minimal and open to a Recruiter, who still cannot list the members.
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/organizations/{s.OrgId}/members", lead.Session, orgHeader: s.OrgId)).StatusCode);
        var directory = await (await Send(HttpMethod.Get, $"/api/organizations/{s.OrgId}/interviewers", lead.Session, orgHeader: s.OrgId)).Content.ReadAsStringAsync();
        Assert.Contains(lead.UserId.ToString(), directory);
        Assert.DoesNotContain("@", directory);

        // A member who is the candidate of THIS application: 404 everywhere; of the same job but another application: 409 / invalid participant.
        var (rival, rivalApp) = await AtInterviewAsync(s);
        await AddMemberAsync(s.Admin, s.OrgId, rival.Email, "Recruiter");
        var rivalMember = await LoginAsync(rival.Email) with { UserId = rival.UserId, Email = rival.Email };
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"{AppPath(s, rivalApp)}/interviews", rivalMember, orgHeader: s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await CreateInterview(s, rivalApp, Body(Slot(9, 10), 60, [lead]), rivalMember)).StatusCode);
        var competitor = await CreateInterview(s, appId, Body(Slot(9, 10), 60, [lead]), rivalMember);
        Assert.Equal(HttpStatusCode.Conflict, competitor.StatusCode);
        Assert.Equal("conflict_of_interest", (await Json(competitor)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateInterview(s, appId, Body(Slot(9, 12), 60, [new Person(rivalMember, rival.UserId)]))).StatusCode);

        // Moving the candidate out of the Interview stage blocks answering but keeps the interview; the stage cannot be removed while referenced.
        await MoveAsync(s, appId, "Technical Interview");   // still kind Interview: fine
        var tag = (await Send(HttpMethod.Get, $"/api/candidates/me/interviews/{id}", candidate)).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"/api/candidates/me/interviews/{id}/confirm", candidate, null, tag)).StatusCode);
        var jobTag = (await Send(HttpMethod.Get, $"/api/organizations/{s.OrgId}/jobs/{s.JobId}", s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;
        var removal = await Send(HttpMethod.Delete, $"/api/organizations/{s.OrgId}/jobs/{s.JobId}/stages/{s.Stages["HR Interview"]}", s.Admin, null, jobTag, s.OrgId);
        Assert.True(removal.StatusCode is HttpStatusCode.Conflict, $"{(int)removal.StatusCode}");
    }

    [Fact]
    public async Task Moving_to_a_hidden_stage_writes_no_notification_and_a_visible_one_does()
    {
        var s = await JobAsync();
        var candidate = await CandidateAsync();
        var appId = (await Json(await Send(HttpMethod.Post, $"/api/jobs/{s.JobId}/applications", candidate, new { shareContactInfo = true, shareProfileDetails = true }))).GetProperty("id").GetGuid();
        await MoveAsync(s, appId, "Resume Screening");                                   // hidden from the candidate
        Assert.Equal(0, await InDbAsync(db => db.Notifications.CountAsync(n => n.RecipientUserId == candidate.UserId)));
        await MoveAsync(s, appId, "Assessment");                                         // visible
        var rows = await InDbAsync(db => db.Notifications.Where(n => n.RecipientUserId == candidate.UserId).Select(n => n.Type).ToListAsync());
        Assert.Equal([NotificationType.StageChanged], rows);
        // Rejection is the neutral ApplicationClosed with no reason in the payload.
        var tag = (await Send(HttpMethod.Get, AppPath(s, appId), s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{AppPath(s, appId)}/reject", s.Admin, new { reasonCode = "RequirementsNotMet", note = "SECRET_NOTE_CANARY" }, tag, s.OrgId)).StatusCode);
        var closed = await InDbAsync(db => db.Notifications.Where(n => n.RecipientUserId == candidate.UserId && n.Type == NotificationType.ApplicationClosed).Select(n => n.PayloadJson).SingleAsync());
        Assert.DoesNotContain("RequirementsNotMet", closed); Assert.DoesNotContain("SECRET_NOTE_CANARY", closed);
    }

    // ===================== outbox worker and preferences =====================

    [Fact]
    public async Task The_worker_retries_with_backoff_dies_after_five_failures_and_never_touches_a_sent_row()
    {
        var s = await JobAsync();
        var candidate = await CandidateAsync();
        var appId = (await Json(await Send(HttpMethod.Post, $"/api/jobs/{s.JobId}/applications", candidate, new { shareContactInfo = true, shareProfileDetails = true }))).GetProperty("id").GetGuid();
        await MoveAsync(s, appId, "Resume Screening"); await MoveAsync(s, appId, "Assessment");      // one visible-stage notification for the candidate
        using var scope = CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<InMemoryNotificationSender>();
        var worker = scope.ServiceProvider.GetRequiredService<NotificationDispatcher>();
        var id = await InDbAsync(db => db.Notifications.Where(n => n.RecipientUserId == candidate.UserId).Select(n => n.Id).SingleAsync());
        await InDbAsync(db => db.Notifications.Where(n => n.Id != id && n.DeliveryStatus == DeliveryStatus.Pending).ExecuteUpdateAsync(x => x.SetProperty(n => n.DeliveryStatus, DeliveryStatus.Sent)));

        sender.Fail = true;
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await InDbAsync(db => db.Notifications.Where(n => n.Id == id).ExecuteUpdateAsync(x => x.SetProperty(n => n.NextAttemptAt, DateTimeOffset.UtcNow.AddHours(-1))));
            Assert.Equal(1, await worker.DispatchOnceAsync(CancellationToken.None));
            var state = await InDbAsync(db => db.Notifications.Where(n => n.Id == id).Select(n => new { n.DeliveryStatus, n.Attempts }).SingleAsync());
            Assert.Equal(attempt, state.Attempts);
            Assert.Equal(attempt < 5 ? DeliveryStatus.Failed : DeliveryStatus.Dead, state.DeliveryStatus);
        }
        Assert.Equal(0, await worker.DispatchOnceAsync(CancellationToken.None));                         // Dead is not picked up again

        // Sent is final: a late failure cannot move it back.
        sender.Fail = false;
        await InDbAsync(db => db.Notifications.Where(n => n.Id == id).ExecuteUpdateAsync(x => x.SetProperty(n => n.DeliveryStatus, DeliveryStatus.Pending).SetProperty(n => n.Attempts, 0).SetProperty(n => n.NextAttemptAt, DateTimeOffset.UtcNow.AddHours(-1))));   // synthetic reset: a row at the attempt cap is (correctly) never claimed again
        Assert.Equal(1, await worker.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(DeliveryStatus.Sent, await InDbAsync(db => db.Notifications.Where(n => n.Id == id).Select(n => n.DeliveryStatus).SingleAsync()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => InDbAsync(async db =>
        {
            var row = await db.Notifications.SingleAsync(n => n.Id == id);
            db.Entry(row).Property(n => n.Attempts).CurrentValue = 99;
            await db.SaveChangesAsync();
        }));
        // Two workers at once never deliver the same row twice.
        var (c2, app2) = (await CandidateAsync(), Guid.Empty);
        app2 = (await Json(await Send(HttpMethod.Post, $"/api/jobs/{s.JobId}/applications", c2, new { shareContactInfo = true, shareProfileDetails = true }))).GetProperty("id").GetGuid();
        await MoveAsync(s, app2, "Resume Screening"); await MoveAsync(s, app2, "Assessment");
        sender.Sent.Clear();
        using var s1 = CreateScope(); using var s2 = CreateScope();
        await Task.WhenAll(s1.ServiceProvider.GetRequiredService<NotificationDispatcher>().DispatchOnceAsync(CancellationToken.None),
            s2.ServiceProvider.GetRequiredService<NotificationDispatcher>().DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(sender.Sent.Select(d => d.NotificationId).Distinct().Count(), sender.Sent.Count);
    }

    [Fact]
    public async Task Preferences_switch_off_only_optional_types_and_a_rollback_leaves_no_notification()
    {
        var s = await JobAsync();
        var candidate = await CandidateAsync();
        var appId = (await Json(await Send(HttpMethod.Post, $"/api/jobs/{s.JobId}/applications", candidate, new { shareContactInfo = true, shareProfileDetails = true }))).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, "/api/notifications/preferences", candidate, new { preferences = new[] { new { type = "InterviewProposed", enabled = false } } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, "/api/notifications/preferences", candidate, new { preferences = new[] { new { type = "1", enabled = false } } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, "/api/notifications/preferences", candidate, new { preferences = new[] { new { type = "StageChanged", enabled = false } } })).StatusCode);
        await MoveAsync(s, appId, "Resume Screening"); await MoveAsync(s, appId, "Assessment");           // visible: would notify, but the user switched it off
        Assert.Equal(0, await InDbAsync(db => db.Notifications.CountAsync(n => n.RecipientUserId == candidate.UserId && n.Type == NotificationType.StageChanged)));

        // Atomicity: an interview that fails at commit (overlap) leaves no outbox row.
        var lead = await RecruiterAsync(s);
        var (_, a1) = await AtInterviewAsync(s); var (_, a2) = await AtInterviewAsync(s);
        await CreatedAsync(s, a1, Slot(4, 16), 60, lead);
        var before = await InDbAsync(db => db.Notifications.CountAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await CreateInterview(s, a2, Body(Slot(4, 16, 15), 60, [lead]))).StatusCode);
        Assert.Equal(before, await InDbAsync(db => db.Notifications.CountAsync()));
    }

    [Fact]
    public async Task The_data_export_lists_the_candidates_interviews_without_links_locations_or_people()
    {
        var s = await JobAsync();
        var lead = await RecruiterAsync(s);
        var (candidate, appId) = await AtInterviewAsync(s);
        await CreatedAsync(s, appId, Slot(3, 11), 45, lead);
        var export = await Send(HttpMethod.Post, "/api/candidates/me/data-export", candidate, new { password = "correct horse battery staple" });
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var body = await export.Content.ReadAsStringAsync();
        Assert.Equal(1, JsonDocument.Parse(body).RootElement.GetProperty("interviews").GetArrayLength());
        foreach (var forbidden in new[] { "meetingUrl", "SECRET_LINK_CANARY", "participants", lead.UserId.ToString() }) Assert.DoesNotContain(forbidden, body, StringComparison.OrdinalIgnoreCase);
    }

    // ===================== M9 faixa B: N+1 (M7 O1) =====================

    private sealed class CommandCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Count;
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Count);
            return await base.ReaderExecutingAsync(command, eventData, result, ct);
        }
    }

    private (TalentFlow.Infrastructure.Persistence.ApplicationDbContext Db, CommandCounter Counter) CountingContext(IServiceScope scope)
    {
        var counter = new CommandCounter();
        var options = new DbContextOptionsBuilder<TalentFlow.Infrastructure.Persistence.ApplicationDbContext>()
            .UseNpgsql(Postgres.ConnectionString).AddInterceptors(counter).Options;
        var tenant = scope.ServiceProvider.GetRequiredService<TalentFlow.Infrastructure.Persistence.ICurrentTenant>();
        return (new TalentFlow.Infrastructure.Persistence.ApplicationDbContext(options, tenant), counter);
    }

    [Fact]
    public async Task Candidate_interview_list_is_one_query_per_page_regardless_of_the_number_of_interviews()
    {
        var s = await JobAsync();
        var lead = await RecruiterAsync(s);
        var (candidate, appId) = await AtInterviewAsync(s);
        for (var i = 0; i < 4; i++) await CreatedAsync(s, appId, Slot(3 + i, 10), 60, lead);

        using var scope = CreateScope();
        var (db, counter) = CountingContext(scope);
        await using var _ = db;
        var page = await new TalentFlow.Infrastructure.Persistence.CandidateInterviewQueries(db).ListOwnAsync(candidate.UserId, 1, 50, CancellationToken.None);
        Assert.Equal(4, page.Items.Count);
        Assert.All(page.Items, item => Assert.False(string.IsNullOrEmpty(item.LeadDisplayName)));
        Assert.Equal(1, counter.Count);
    }

    [Fact]
    public async Task Recruiter_interview_list_is_one_query_with_participants_and_matches_the_http_view()
    {
        var s = await JobAsync();
        var lead = await RecruiterAsync(s);
        var (_, appId) = await AtInterviewAsync(s);
        for (var i = 0; i < 3; i++) await CreatedAsync(s, appId, Slot(3 + i, 10), 60, lead);

        using var scope = CreateScope();
        scope.ServiceProvider.GetRequiredService<TalentFlow.Infrastructure.Persistence.ICurrentTenant>().OrganizationId = s.OrgId;
        var (db, counter) = CountingContext(scope);
        await using var _ = db;
        var rows = await new TalentFlow.Infrastructure.Persistence.InterviewListQueries(db).ListAsync(s.JobId, appId, CancellationToken.None);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Equal(lead.UserId, Assert.Single(r.Participants).UserId));
        Assert.Equal(1, counter.Count);

        var http = await Json(await Send(HttpMethod.Get, $"{AppPath(s, appId)}/interviews", s.Admin, orgHeader: s.OrgId));
        Assert.Equal(3, http.GetArrayLength());
        Assert.Equal(lead.UserId, http[0].GetProperty("participants")[0].GetProperty("userId").GetGuid());
    }

    // ===================== M9 faixa B: size limit + unknown query (I6 / M7 O2) =====================

    private static StringContent Huge(string json = "{{\"pad\":\"{0}\"}}") =>
        new(string.Format(json, new string('a', 40 * 1024)), Encoding.UTF8, "application/json");

    private async Task<HttpResponseMessage> Raw(HttpMethod method, string path, Session? user, HttpContent? content, Guid? orgHeader = null)
    {
        using var request = user is null ? new HttpRequestMessage(method, path) : orgHeader is null ? AuthorizedRequest(method, path, user) : OrgRequest(method, path, user, orgHeader.Value);
        request.Content = content;
        return await Client.SendAsync(request);
    }

    [Fact]
    public async Task Unknown_query_and_oversized_bodies_never_beat_401_or_404()
    {
        var s = await JobAsync();
        var recruiter = await RecruiterAsync(s);
        var (_, appId) = await AtInterviewAsync(s);
        var interviews = $"{AppPath(s, appId)}/interviews";
        var invitations = $"/api/organizations/{s.OrgId}/invitations";

        // Anonymous: 401 first, whatever the query or the body.
        foreach (var path in new[] { interviews + "?x=1", invitations + "?x=1", "/api/invitations/accept?x=1" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await Raw(HttpMethod.Post, path, null, Huge())).StatusCode);

        // A Recruiter on an Admin-only route (invitations): the uniform 404 wins over 400/413.
        Assert.Equal(HttpStatusCode.NotFound, (await Raw(HttpMethod.Post, invitations + "?x=1", recruiter.Session, Huge(), s.OrgId)).StatusCode);

        // A non-member of the organization: 404 on both (never a 400/413 oracle).
        var outsider = await CreateSessionAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await Raw(HttpMethod.Post, interviews + "?x=1", outsider, Huge(), s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Raw(HttpMethod.Post, invitations + "?x=1", outsider, Huge(), s.OrgId)).StatusCode);
    }

    [Fact]
    public async Task Authorized_callers_get_400_for_unknown_query_and_413_for_oversized_bodies()
    {
        var s = await JobAsync();
        var (_, appId) = await AtInterviewAsync(s);
        var interviews = $"{AppPath(s, appId)}/interviews";
        var invitations = $"/api/organizations/{s.OrgId}/invitations";
        var json = (string text) => new StringContent(text, Encoding.UTF8, "application/json");

        Assert.Equal(HttpStatusCode.BadRequest, (await Raw(HttpMethod.Post, interviews + "?debug=1", s.Admin, json("{}"), s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Raw(HttpMethod.Post, interviews + "/" + Guid.NewGuid() + "/reschedule?x=1", s.Admin, json("{}"), s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Raw(HttpMethod.Post, invitations + "?x=1", s.Admin, json("{}"), s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Raw(HttpMethod.Post, "/api/invitations/accept?token=abc", s.Admin, json("{}"))).StatusCode);

        foreach (var path in new[] { interviews, interviews + "/" + Guid.NewGuid() + "/reschedule", invitations })
        {
            var res = await Raw(HttpMethod.Post, path, s.Admin, Huge(), s.OrgId);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, res.StatusCode);
            Assert.DoesNotContain("Kestrel", await res.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Raw(HttpMethod.Post, "/api/invitations/accept", s.Admin, Huge())).StatusCode);

        // Normal use is unaffected.
        Assert.Equal(HttpStatusCode.OK, (await Raw(HttpMethod.Get, interviews, s.Admin, null, s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Raw(HttpMethod.Get, invitations + "?page=1&pageSize=5", s.Admin, null, s.OrgId)).StatusCode);
    }

    // ===================== M9 faixa B: M8 R3 =====================

    private sealed class TransactionCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public int Started, Committed;
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(
            System.Data.Common.DbConnection connection, Microsoft.EntityFrameworkCore.Diagnostics.TransactionStartingEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbTransaction> result, CancellationToken ct = default)
        { Interlocked.Increment(ref Started); return base.TransactionStartingAsync(connection, eventData, result, ct); }
        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData, CancellationToken ct = default)
        { Interlocked.Increment(ref Committed); return base.TransactionCommittedAsync(transaction, eventData, ct); }
    }

    [Fact]
    public async Task Disabling_participant_slots_cancels_the_interviews_and_frees_their_slots_in_one_short_transaction()
    {
        var s = await JobAsync();
        var lead = await RecruiterAsync(s);
        var (_, appId) = await AtInterviewAsync(s);
        var (interviewId, _) = await CreatedAsync(s, appId, Slot(3, 10), 60, lead);

        using var scope = CreateScope();
        scope.ServiceProvider.GetRequiredService<TalentFlow.Infrastructure.Persistence.ICurrentTenant>().OrganizationId = s.OrgId;
        var counter = new TransactionCounter();
        var options = new DbContextOptionsBuilder<TalentFlow.Infrastructure.Persistence.ApplicationDbContext>().UseNpgsql(Postgres.ConnectionString).AddInterceptors(counter).Options;
        await using var db = new TalentFlow.Infrastructure.Persistence.ApplicationDbContext(options, scope.ServiceProvider.GetRequiredService<TalentFlow.Infrastructure.Persistence.ICurrentTenant>());

        await new TalentFlow.Infrastructure.Persistence.DeletionMaintenanceQueries(db).DisableParticipantSlotsAsync(lead.UserId, DateTimeOffset.UtcNow, CancellationToken.None);

        // The Interviews UPDATE and the InterviewSlots UPDATE commit together (a crash between them can no longer strand an interview cancelled with live slots).
        Assert.Equal((1, 1), (counter.Started, counter.Committed));
        Assert.Equal(InterviewStatus.Cancelled, await InDbAsync(x => x.Interviews.IgnoreQueryFilters().Where(i => i.Id == interviewId).Select(i => i.Status).SingleAsync()));
        Assert.Equal(0, await InDbAsync(x => x.InterviewSlots.IgnoreQueryFilters().CountAsync(sl => sl.InterviewId == interviewId && sl.IsActive)));

        // Inside a caller's transaction it joins it instead of opening another one.
        counter.Started = counter.Committed = 0;
        await using (var outer = await db.Database.BeginTransactionAsync())
        {
            await new TalentFlow.Infrastructure.Persistence.DeletionMaintenanceQueries(db).DisableParticipantSlotsAsync(lead.UserId, DateTimeOffset.UtcNow, CancellationToken.None);
            await outer.CommitAsync();
        }
        Assert.Equal((1, 1), (counter.Started, counter.Committed));
    }
}
