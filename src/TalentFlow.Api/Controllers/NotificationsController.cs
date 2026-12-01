using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TalentFlow.Domain.Notifications;
using TalentFlow.Infrastructure.Services;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// The caller's own notifications (every statement is scoped by RecipientUserId == sub; a foreign id is the same 404 as an unknown one; PlatformAdmin
/// has no special access). The payload holds ids and codes only. Reading in the app does not depend on the external delivery state.
/// </summary>
[ApiController]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/notifications")]
public sealed class NotificationsController(NotificationInboxService inbox) : ControllerBase
{
    public sealed record PreferenceDto(string? Type, bool? Enabled);
    public sealed record PreferencesRequest(List<PreferenceDto>? Preferences);

    [HttpGet, EnableRateLimiting("notifications-read")]
    public async Task<IActionResult> List(CancellationToken ct, [FromQuery] bool unread = false, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        if (page < 1) return this.Invalid("page", "page must be at least 1.");
        if (pageSize is < 1 or > NotificationInboxService.MaxPageSize) return this.Invalid("pageSize", $"pageSize must be between 1 and {NotificationInboxService.MaxPageSize}.");
        if ((long)page * pageSize > NotificationInboxService.MaxDepth) return this.Invalid("page", "Requested page is too deep.");
        return Ok(await inbox.ListAsync(this.UserId(), unread, page, pageSize, ct));
    }

    [HttpPatch("{id:guid}/read"), EnableRateLimiting("notifications-write")]
    public async Task<IActionResult> MarkRead(Guid id, CancellationToken ct) =>
        await inbox.MarkReadAsync(this.UserId(), id, ct) ? NoContent() : this.NotFoundProblem();

    [HttpGet("preferences"), EnableRateLimiting("notifications-read")]
    public async Task<IActionResult> Preferences(CancellationToken ct) => Ok(await inbox.PreferencesAsync(this.UserId(), ct));

    [HttpPut("preferences"), EnableRateLimiting("notifications-write"), RequestSizeLimit(32 * 1024)]
    public async Task<IActionResult> SetPreferences([FromBody] PreferencesRequest? request, CancellationToken ct)
    {
        var changes = new List<(NotificationType, bool)>();
        foreach (var p in request?.Preferences ?? [])
        {
            if (p is null || p.Enabled is not { } enabled || !JobApiSupport.TryParseNamedEnum<NotificationType>(p.Type, out var type))
                return this.Invalid("preferences", "preferences are invalid.");
            if (!NotificationTypes.IsOptional(type) && !enabled) return this.Invalid("preferences", "A critical notification cannot be turned off.");
            changes.Add((type, enabled));
        }
        if (changes.Count == 0 || changes.Count > 20 || changes.Select(c => c.Item1).Distinct().Count() != changes.Count)
            return this.Invalid("preferences", "preferences are invalid.");
        await inbox.SetPreferencesAsync(this.UserId(), changes, this.Ip(), ct);
        return Ok(await inbox.PreferencesAsync(this.UserId(), ct));
    }
}
