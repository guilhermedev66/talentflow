using Microsoft.EntityFrameworkCore;

namespace TalentFlow.Infrastructure.Persistence;

/// <summary>
/// Transaction-scoped PostgreSQL advisory locks used to serialize per-candidate work (daily application cap, favorites cap)
/// WITHOUT taking row locks on AspNetUsers: a row lock there would conflict with the FOR KEY SHARE that foreign keys take
/// (deadlock with job transitions) and would block refresh/logout. Released automatically at commit/rollback.
/// Lock order for applying is: advisory(user) -> Job (FOR SHARE) -> ResumeFile (FOR SHARE) -> Application (insert).
/// </summary>
public static class AdvisoryLocks
{
    public const int ApplyScope = 0x4D340001;
    public const int FavoritesScope = 0x4D340002;
    public const int AssessmentScope = 0x4D360001;
    public const int InterviewScope = 0x4D370001;
    public const int PreferencesScope = 0x4D370002;
    public const int SlotScope = 0x4D370003;

    public static async Task LockUserAsync(this DbContext db, int scope, Guid userId, CancellationToken ct)
    {
        var bytes = userId.ToByteArray();
        var key1 = BitConverter.ToInt32(bytes, 0) ^ scope;   // deterministic, namespaced by scope
        var key2 = BitConverter.ToInt32(bytes, 4);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key1}, {key2})", ct);
    }
}
