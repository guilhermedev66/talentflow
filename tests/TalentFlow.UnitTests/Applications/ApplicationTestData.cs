using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;

namespace TalentFlow.UnitTests.Applications;

internal static class ApplicationTestData
{
    public static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
    public static readonly DateOnly Today = DateOnly.FromDateTime(Now.UtcDateTime);
    public static readonly Guid UserId = Guid.NewGuid();
    public const string Phone = "+55 11 99999-0000";
    public const string Email = "ada@example.test";

    public static CandidateProfile Profile(ProfileVisibility visibility = ProfileVisibility.VisibleToApplied, string fullName = "Ada Candidate")
    {
        var profile = new CandidateProfile(UserId, Now);
        profile.Update(fullName, "Engineer", "Builds things.", Phone, "Sao Paulo", "SP", "BR", visibility, Now);
        return profile;
    }

    public static ResumeFile Resume(Guid? profileId = null, bool isCurrent = true) =>
        new(profileId ?? Guid.NewGuid(), "cv.pdf", ResumeKind.Pdf, 1234, new string('A', 64), Now, isCurrent);

    public static SnapshotParts Snapshot(bool details = true, bool contact = true, string? cover = "Hello") =>
        ApplicationSnapshotBuilder.Build(Profile(), cover, Email, details, contact, [], [], [], [], [], []);

    public static JobApplication MakeApplication(bool shareDetails = true, bool shareContact = true, string? key = null, string? bodyHash = null,
        ResumeFile? resume = null, DateTimeOffset? retainUntil = null, string? cover = "Hello", Guid? orgId = null, Guid? currentStageId = null) =>
        new(Guid.NewGuid(), orgId ?? Guid.NewGuid(), UserId, "Backend Engineer", "Acme", cover,
            Snapshot(shareDetails, shareContact, cover), shareDetails, shareContact, resume ?? Resume(), key, bodyHash,
            // M5 adjustment: the constructor now requires the initial stage id (set on the server from the job's Application stage).
            retainUntil ?? Now.AddMonths(12), currentStageId ?? Guid.NewGuid(), Now);
}
