using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TalentFlow.Api.Http;
using TalentFlow.Infrastructure.Services;

namespace TalentFlow.Api.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController(AuthService auth, TalentFlow.Infrastructure.Email.EmailConfirmationService confirmation) : ControllerBase
{
    public sealed record RegisterRequest([Required, EmailAddress, StringLength(256)] string Email,
        [Required, MinLength(10), StringLength(128)] string Password, [Required, StringLength(200)] string DisplayName);
    public sealed record LoginRequest([Required, EmailAddress] string Email, [Required, StringLength(128)] string Password);
    public sealed record RefreshRequest([Required, StringLength(256)] string RefreshToken);
    public sealed record LogoutRequest([Required, StringLength(256)] string RefreshToken);
    public sealed record ConfirmEmailRequest(string? Token);
    public sealed record ResendConfirmationRequest(string? Email);

    [AllowAnonymous, EnableRateLimiting("auth-register")]
    [HttpPost("register")]
    public async Task<IActionResult> Register(RegisterRequest request, CancellationToken ct)
    {
        var (result, profile) = await auth.RegisterAsync(request.Email, request.Password, request.DisplayName, ct);
        if (result?.Succeeded == true) return StatusCode(StatusCodes.Status201Created, profile);
        if (result?.Errors.Any(e => e.Code is "DuplicateUserName" or "DuplicateEmail") == true)
            return Problem(statusCode: StatusCodes.Status409Conflict, title: "Email already registered.");
        return ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { ["registration"] = ["Registration could not be completed."] }));
    }

    /// <summary>
    /// Confirms the address. The token travels ONLY in the POST body (never URL or query). Every failure (malformed, unknown, expired, used, revoked,
    /// address changed, inactive account) is the SAME 400 answer. Limited to 10/minute per IP.
    /// </summary>
    [AllowAnonymous, EnableRateLimiting("auth-email-confirm")]
    [HttpPost("confirm-email"), StrictQuery, RequestSizeLimit(4096), BodyLimit(4096)]
    public async Task<IActionResult> ConfirmEmail([FromBody] ConfirmEmailRequest? request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!await confirmation.ConfirmAsync(request?.Token, Ip(), ct))
            return ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { ["token"] = ["The confirmation link is invalid or has expired."] }));
        return Ok(new { confirmed = true });
    }

    /// <summary>Always 202 with the same body: it never says whether the address has an account, is confirmed, or was throttled by the per-account cooldown.</summary>
    [AllowAnonymous, EnableRateLimiting("auth-email-resend")]
    [HttpPost("resend-confirmation"), StrictQuery, RequestSizeLimit(4096), BodyLimit(4096)]
    public async Task<IActionResult> ResendConfirmation([FromBody] ResendConfirmationRequest? request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        await confirmation.ResendAsync(request?.Email, ct);
        return Accepted(new { accepted = true });
    }

    [AllowAnonymous, EnableRateLimiting("auth-login")]
    [HttpPost("login")]
    public async Task<IActionResult> Login(LoginRequest request, CancellationToken ct)
    {
        var result = await auth.LoginAsync(request.Email, request.Password, Ip(), ct);
        if (result is null) return Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Invalid email or password.");
        Response.Headers.CacheControl = "no-store";
        return Ok(result);
    }

    [AllowAnonymous, EnableRateLimiting("auth-refresh")]
    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh(RefreshRequest request, CancellationToken ct)
    {
        var result = await auth.RefreshAsync(request.RefreshToken, Ip(), ct);
        if (result is null) return Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Refresh token is invalid.");
        Response.Headers.CacheControl = "no-store";
        return Ok(result);
    }

    [EnableRateLimiting("auth-session-write")]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(LogoutRequest request, CancellationToken ct)
    {
        var userId = UserId();
        // Logout is scoped to the authenticated session family, so a submitted token cannot revoke another user's session.
        var familyClaim = User.FindFirstValue("sid");
        if (!Guid.TryParse(familyClaim, out var family)) return Unauthorized();
        if (!await auth.LogoutAsync(userId, family, request.RefreshToken, Ip(), ct)) return Unauthorized();
        Response.Headers.CacheControl = "no-store";
        return NoContent();
    }

    [EnableRateLimiting("auth-session-write")]
    [HttpPost("logout-all")]
    public async Task<IActionResult> LogoutAll(CancellationToken ct)
    {
        await auth.LogoutAllAsync(UserId(), Ip(), ct);
        Response.Headers.CacheControl = "no-store";
        return NoContent();
    }

    [EnableRateLimiting("auth-me")]
    [HttpGet("me")]
    public async Task<IActionResult> Me()
    {
        var profile = await auth.GetProfileAsync(UserId());
        return profile is null ? NotFound() : Ok(profile);
    }

    private Guid UserId() => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub")!);
    private string? Ip() => HttpContext.Connection.RemoteIpAddress?.ToString();
}
