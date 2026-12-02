using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TalentFlow.Domain.Invitations;
using TalentFlow.Domain.Notifications;
using TalentFlow.Infrastructure.Notifications;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.IntegrationTests.Adversarial.M7;

[Collection(AdversarialCollection.Name)]
public sealed class M7InvitationsAndOutboxTests(PostgresFixture postgres)
    : InterviewAdversarialTestBase(postgres)
{
    protected override bool UseFakeClock => true;

    [Fact]
    public async Task Old_POST_members_is_removed_and_invitations_prevent_enumeration_escalation_and_token_leaks()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var existingUser = await CreateSessionAsync();
        var outsider = await CreateSessionAsync();
        var nonexistentEmail = $"ghost-{Guid.NewGuid():N}@example.test";

        // 1. Old POST /api/organizations/{orgId}/members is NO LONGER accepted
        using var oldPost = await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/members", admin,
            new { email = existingUser.Email, role = "Recruiter" }, orgHeader: org.Id);
        Assert.True(oldPost.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"Expected 404/405 for removed POST /members, got {(int)oldPost.StatusCode}");

        // 2. Role escalation via invitation blocked (only Recruiter allowed)
        foreach (var badRole in new[] { "OrganizationAdmin", "+2", "2", "Recruiter, OrganizationAdmin", "PlatformAdmin" })
        {
            AssertProblemJson(await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations", admin,
                new { email = $"esc-{Guid.NewGuid():N}@example.test", role = badRole }, orgHeader: org.Id), HttpStatusCode.BadRequest);
        }

        // 3. Non-enumeration: existing vs non-existing account returns identical 201 structure without token/hash
        using var invExisting = await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations", admin,
            new { email = existingUser.Email, role = "Recruiter" }, orgHeader: org.Id);
        using var invGhost = await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations", admin,
            new { email = nonexistentEmail, role = "Recruiter" }, orgHeader: org.Id);
        Assert.Equal(HttpStatusCode.Created, invExisting.StatusCode);
        Assert.Equal(HttpStatusCode.Created, invGhost.StatusCode);
        AssertNoStore(invExisting);
        AssertNoStore(invGhost);

        var rawExisting = await invExisting.Content.ReadAsStringAsync();
        var rawGhost = await invGhost.Content.ReadAsStringAsync();
        var keysExisting = JsonDocument.Parse(rawExisting).RootElement.EnumerateObject().Select(p => p.Name).OrderBy(x => x).ToArray();
        var keysGhost = JsonDocument.Parse(rawGhost).RootElement.EnumerateObject().Select(p => p.Name).OrderBy(x => x).ToArray();
        Assert.Equal(keysExisting, keysGhost);

        var msgExisting = InvitationDelivery.Messages.Last(m => m.OrganizationId == org.Id && m.Email == existingUser.Email);
        Assert.True(msgExisting.RawToken.Length >= 43, "Token must be >= 256 bits Base64Url");

        // 4. Raw token NEVER in HTTP response, GET /invitations, OrganizationInvitations, Notifications, or AuditEvents
        Assert.DoesNotContain(msgExisting.RawToken, rawExisting, StringComparison.Ordinal);
        Assert.DoesNotContain("tokenHash", rawExisting, StringComparison.OrdinalIgnoreCase);

        using var listInv = await SendAsync(HttpMethod.Get, $"/api/organizations/{org.Id}/invitations", admin, orgHeader: org.Id);
        Assert.Equal(HttpStatusCode.OK, listInv.StatusCode);
        var listRaw = await listInv.Content.ReadAsStringAsync();
        Assert.DoesNotContain(msgExisting.RawToken, listRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("tokenHash", listRaw, StringComparison.OrdinalIgnoreCase);

        await InDbAsync(async db =>
        {
            var invRow = await db.OrganizationInvitations.IgnoreQueryFilters().SingleAsync(i => i.Id == msgExisting.InvitationId);
            Assert.NotEqual(msgExisting.RawToken, invRow.TokenHash);
            Assert.Equal(OrganizationInvitation.HashToken(msgExisting.RawToken), invRow.TokenHash);
            var payloads = await db.Notifications.AsNoTracking().Select(n => n.PayloadJson).ToListAsync();
            Assert.DoesNotContain(payloads, p => p.Contains(msgExisting.RawToken, StringComparison.Ordinal));
            Assert.False(await db.AuditEvents.AnyAsync(a => a.TargetId == msgExisting.RawToken));
        });

        // 5. Uniform 404 invitation_invalid across wrong email, unknown token, revoked token, expired token, used token
        using var wrongEmail = await SendAsync(HttpMethod.Post, "/api/invitations/accept", outsider, new { token = msgExisting.RawToken });
        using var unknownToken = await SendAsync(HttpMethod.Post, "/api/invitations/accept", outsider, new { token = new string('A', 43) });
        await AssertProblemCodeAsync(wrongEmail, HttpStatusCode.NotFound, "invitation_invalid");
        await AssertProblemCodeAsync(unknownToken, HttpStatusCode.NotFound, "invitation_invalid");
        var baselineErr = await unknownToken.Content.ReadAsStringAsync();
        Assert.Equal(baselineErr, await wrongEmail.Content.ReadAsStringAsync());

        // Huge/malformed token -> 400 fast
        AssertProblemJson(await SendAsync(HttpMethod.Post, "/api/invitations/accept", outsider, new { token = new string('a', 200) }), HttpStatusCode.BadRequest);
        AssertProblemJson(await SendAsync(HttpMethod.Post, "/api/invitations/accept", outsider, new { token = "bad token!@#" }), HttpStatusCode.BadRequest);

        // Mass assignment on accept ignored (trying to inject role=OrganizationAdmin & fake orgId)
        using var accepted = await SendAsync(HttpMethod.Post, "/api/invitations/accept", existingUser, new
        {
            token = msgExisting.RawToken,
            role = "OrganizationAdmin",
            organizationId = Guid.NewGuid(),
            userId = outsider.UserId
        });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        AssertNoStore(accepted);

        // Membership created as Recruiter (NOT OrganizationAdmin)
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{org.Id}/members", existingUser, orgHeader: org.Id), HttpStatusCode.NotFound);

        // Single-use: second accept with same token -> same uniform 404
        using var replay = await SendAsync(HttpMethod.Post, "/api/invitations/accept", existingUser, new { token = msgExisting.RawToken });
        await AssertProblemCodeAsync(replay, HttpStatusCode.NotFound, "invitation_invalid");
        Assert.Equal(baselineErr, await replay.Content.ReadAsStringAsync());

        // Revoking an Accepted invitation -> 409 invitation_accepted
        await AssertProblemCodeAsync(await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations/{msgExisting.InvitationId}/revoke",
            admin, orgHeader: org.Id), HttpStatusCode.Conflict, "invitation_accepted");

        // Revoked token -> same uniform 404 (and revoke is idempotent)
        var msgGhost = InvitationDelivery.Messages.Last(m => m.OrganizationId == org.Id && m.Email == nonexistentEmail);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations/{msgGhost.InvitationId}/revoke", admin, orgHeader: org.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations/{msgGhost.InvitationId}/revoke", admin, orgHeader: org.Id)).StatusCode);
        using var acceptRevoked = await SendAsync(HttpMethod.Post, "/api/invitations/accept", outsider, new { token = msgGhost.RawToken });
        Assert.Equal(baselineErr, await acceptRevoked.Content.ReadAsStringAsync());

        // Expired token (+7d + 1s) -> same uniform 404 AND next Create expires it lazily so re-inviting succeeds!
        var expTarget = await CreateSessionAsync();
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations", admin,
            new { email = expTarget.Email, role = "Recruiter" }, orgHeader: org.Id)).StatusCode);
        var msgExp = InvitationDelivery.Messages.Last(m => m.OrganizationId == org.Id && m.Email == expTarget.Email);
        FakeClock!.Advance(TimeSpan.FromDays(7) + TimeSpan.FromSeconds(5));
        var adminFresh = await LoginAsync(admin.Email) with { UserId = admin.UserId, Email = admin.Email };
        var expTargetFresh = await LoginAsync(expTarget.Email) with { UserId = expTarget.UserId, Email = expTarget.Email };

        using var acceptExpired = await SendAsync(HttpMethod.Post, "/api/invitations/accept", expTargetFresh, new { token = msgExp.RawToken });
        Assert.Equal(baselineErr, await acceptExpired.Content.ReadAsStringAsync());

        // Re-inviting same email now succeeds because overdue invitation is lazily marked Expired
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations", adminFresh,
            new { email = expTarget.Email, role = "Recruiter" }, orgHeader: org.Id)).StatusCode);

        // DbContext guard: TokenHash/Email immutable and invitation never deleted
        await Assert.ThrowsAsync<InvalidOperationException>(() => InDbAsync(async db =>
        {
            var inv = await db.OrganizationInvitations.IgnoreQueryFilters().FirstAsync(i => i.Id == msgExisting.InvitationId);
            db.OrganizationInvitations.Remove(inv);
            await db.SaveChangesAsync();
        }));
    }

    [Fact]
    public void Invitations_enabled_in_Production_fails_closed_at_startup()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
            builder.UseSetting("Jwt:SigningKey", TestSigningKey);
            builder.UseSetting("Jwt:Issuer", TestIssuer);
            builder.UseSetting("Jwt:Audience", TestAudience);
            builder.UseSetting("AllowedHosts", "api.talentflow.test");
            builder.UseSetting("Proxy:Mode", "Direct");
            builder.UseSetting("Storage:Root", StorageRoot);
            builder.UseSetting("Storage:Encryption:KeyId", "m7test");
            builder.UseSetting("Storage:Encryption:Key", Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()));
            builder.UseSetting("Scanner:Mode", "ClamAv");
            builder.UseSetting("Scanner:ClamAv:Host", "127.0.0.1");
            builder.UseSetting("Scanner:ClamAv:Port", "3310");
            builder.UseSetting("Invitations:Enabled", "true");
        });

        Assert.ThrowsAny<InvalidOperationException>(() => factory.CreateClient());
    }

    [Fact]
    public async Task Outbox_atomicity_hidden_stage_suppression_payload_safety_worker_immutability_and_dead_letter()
    {
        var job = await CreateJobAsync();
        var cand = await CreateCandidateReadyAsync("Cand Outbox");

        // Create a hidden stage (VisibleToCandidate = false) before applying
        using var jobGet = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}", job.Admin, orgHeader: job.OrgId);
        using var paused = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/pause", job.Admin, new { }, ifMatch: jobGet.Headers.ETag!.Tag, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, paused.StatusCode);
        using var hiddenStageRes = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/stages", job.Admin,
            new { name = "SECRET_HIDDEN_STAGE", kind = "Custom", visibleToCandidate = false, position = 2 }, ifMatch: paused.Headers.ETag!.Tag, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.Created, hiddenStageRes.StatusCode);
        var hiddenStageId = JsonDocument.Parse(await hiddenStageRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        using var resumed = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/resume", job.Admin, new { }, ifMatch: hiddenStageRes.Headers.ETag!.Tag, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);

        // Apply and move to hidden stage -> ZERO notifications created!
        using var apply = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session,
            new { coverLetter = "Hi", shareContactInfo = true, shareProfileDetails = true });
        Assert.Equal(HttpStatusCode.Created, apply.StatusCode);
        var appId = JsonDocument.Parse(await apply.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var appTag = apply.Headers.ETag!.Tag;

        using var moveHidden = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/move", job.Admin,
            new { targetStageId = hiddenStageId, note = "SECRET_MOVE_NOTE_CANARY" }, ifMatch: appTag, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, moveHidden.StatusCode);
        Assert.Equal(0, await InDbAsync(db => db.Notifications.CountAsync(n => n.RecipientUserId == cand.Session.UserId)));

        // Move to visible stage HR Interview -> creates StageChanged notification
        using var moveVis = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/move", job.Admin,
            new { targetStageId = job.Stages["HR Interview"].Id, reasonCode = "FastTrack", note = "SECRET_MOVE_NOTE_CANARY" },
            ifMatch: moveHidden.Headers.ETag!.Tag, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, moveVis.StatusCode);
        Assert.Equal(1, await InDbAsync(db => db.Notifications.CountAsync(n => n.RecipientUserId == cand.Session.UserId && n.Type == NotificationType.StageChanged)));

        // Schedule an interview with canary URL, then trigger a conflict (rollback) -> ZERO notifications added for the failed attempt
        const string linkCanary = "https://meet.example.com/room/SECRET_OUTBOX_LINK";
        var slot = Now.AddDays(2);
        _ = await CreateInterviewSuccessAsync(job, appId, slot, job.Admin.UserId, meetingUrl: linkCanary);
        var countBeforeConflict = await InDbAsync(db => db.Notifications.CountAsync(n => n.RecipientUserId == cand.Session.UserId));

        using var conflictRes = await SendAsync(HttpMethod.Post, InterviewsPath(job, appId), job.Admin, new
        {
            startsAt = slot.AddMinutes(10).ToString("O"),
            durationMinutes = 30,
            mode = "Online",
            meetingUrl = "https://meet.example.com/room/ROLLED_BACK_LINK",
            participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
        }, orgHeader: job.OrgId);
        await AssertProblemCodeAsync(conflictRes, HttpStatusCode.Conflict, "interview_conflict");
        var countAfterConflict = await InDbAsync(db => db.Notifications.CountAsync(n => n.RecipientUserId == cand.Session.UserId));
        Assert.Equal(countBeforeConflict, countAfterConflict);

        // Reject with secret note -> ApplicationClosed notification with NO reason/note/hidden stage/link
        using var reject = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/reject", job.Admin,
            new { reasonCode = "RequirementsNotMet", note = "SECRET_REJECT_CANARY" }, ifMatch: moveVis.Headers.ETag!.Tag, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, reject.StatusCode);

        using var inboxRes = await SendAsync(HttpMethod.Get, "/api/notifications", cand.Session);
        Assert.Equal(HttpStatusCode.OK, inboxRes.StatusCode);
        var inboxRaw = await inboxRes.Content.ReadAsStringAsync();
        Assert.DoesNotContain(linkCanary, inboxRaw);
        Assert.DoesNotContain("ROLLED_BACK_LINK", inboxRaw);
        Assert.DoesNotContain("SECRET_HIDDEN_STAGE", inboxRaw);
        Assert.DoesNotContain("SECRET_MOVE_NOTE_CANARY", inboxRaw);
        Assert.DoesNotContain("SECRET_REJECT_CANARY", inboxRaw);
        Assert.DoesNotContain("RequirementsNotMet", inboxRaw);

        // Worker delivery: Sent is immutable, never re-dispatched, concurrent dispatchers don't double-send
        using var scope1 = CreateScope();
        using var scope2 = CreateScope();
        var sender = scope1.ServiceProvider.GetRequiredService<InMemoryNotificationSender>();
        var d1 = scope1.ServiceProvider.GetRequiredService<NotificationDispatcher>();
        var d2 = scope2.ServiceProvider.GetRequiredService<NotificationDispatcher>();
        var results = await Task.WhenAll(d1.DispatchOnceAsync(CancellationToken.None), d2.DispatchOnceAsync(CancellationToken.None));
        Assert.True(results.Sum() > 0);
        var sentIds = sender.Sent.Select(s => s.NotificationId).ToList();
        Assert.Equal(sentIds.Distinct().Count(), sentIds.Count); // zero duplicates!

        // Next dispatch claims 0 (Sent never reverts)
        Assert.Equal(0, await d1.DispatchOnceAsync(CancellationToken.None));

        // ChangeTracker immutability guard on Sent notification (except ReadAt)
        var sentNotifId = sentIds[0];
        await Assert.ThrowsAsync<InvalidOperationException>(() => InDbAsync(async db =>
        {
            var n = await db.Notifications.FirstAsync(x => x.Id == sentNotifId);
            db.Entry(n).Property(x => x.DeliveryStatus).CurrentValue = DeliveryStatus.Pending;
            await db.SaveChangesAsync();
        }));

        // 5 failures -> Dead
        var deadCand = await CreateCandidateReadyAsync("Cand Dead");
        var (deadApp, _) = await ApplyAndMoveToStageAsync(deadCand.Session, job);
        sender.Fail = true;
        try
        {
            var deadNotifId = await InDbAsync(db => db.Notifications
                .Where(n => n.RecipientUserId == deadCand.Session.UserId)
                .Select(n => n.Id).FirstAsync());

            for (var attempt = 1; attempt <= 5; attempt++)
            {
                await d1.DispatchOnceAsync(CancellationToken.None);
                FakeClock!.Advance(TimeSpan.FromHours(2));
            }
            var final = await InDbAsync(db => db.Notifications.AsNoTracking().SingleAsync(n => n.Id == deadNotifId));
            Assert.Equal(DeliveryStatus.Dead, final.DeliveryStatus);
            Assert.Equal(5, final.Attempts);
        }
        finally { sender.Fail = false; }

        // Preferences: disabling critical types -> 400; disabling StageChanged -> 200 (refresh token after clock advance)
        var candFresh = await LoginAsync(cand.Session.Email) with { UserId = cand.Session.UserId, Email = cand.Session.Email };
        foreach (var critical in new[] { "ApplicationClosed", "ApplicationHired", "AssessmentAssigned", "InterviewProposed", "InterviewRescheduled", "InterviewCancelled", "InterviewConfirmed", "InterviewDeclined" })
        {
            AssertProblemJson(await SendAsync(HttpMethod.Put, "/api/notifications/preferences", candFresh,
                new { preferences = new[] { new { type = critical, enabled = false } } }), HttpStatusCode.BadRequest);
        }
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/notifications/preferences", candFresh,
            new { preferences = new[] { new { type = "StageChanged", enabled = false } } })).StatusCode);
    }

    [Fact]
    [Trait("finding", "M7-ADV-004")]
    public async Task Duplicate_notification_type_in_single_PUT_preferences_request_must_not_cause_500()
    {
        var user = await CreateSessionAsync();

        // Two entries for the same NotificationType in one PUT before any preference row exists
        using var res = await SendAsync(HttpMethod.Put, "/api/notifications/preferences", user, new
        {
            preferences = new[]
            {
                new { type = "StageChanged", enabled = false },
                new { type = "StageChanged", enabled = true }
            }
        });
        Assert.NotEqual(HttpStatusCode.InternalServerError, res.StatusCode);
        Assert.True(res.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.OK,
            $"Expected 400 or 200 for duplicate preference type, got {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
    }
}
