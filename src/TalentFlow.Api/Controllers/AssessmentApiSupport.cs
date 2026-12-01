using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using TalentFlow.Domain.Assessments;
using TalentFlow.Domain.Jobs;

namespace TalentFlow.Api.Controllers;

/// <summary>Small shared helpers of the M6 controllers. Error bodies carry field names, stable codes and generic messages, never submitted values.</summary>
internal static class AssessmentApiSupport
{
    public static Guid UserId(this ControllerBase c) => Guid.Parse(c.User.FindFirstValue("sub") ?? c.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    public static string? Ip(this ControllerBase c) => c.HttpContext.Connection.RemoteIpAddress?.ToString();

    /// <summary>Absent header -> null (428 after the 404 checks); malformed -> a value that can never match (412).</summary>
    public static uint? IfMatch(this ControllerBase c)
    {
        if (!c.Request.Headers.TryGetValue("If-Match", out var header) || string.IsNullOrWhiteSpace(header.ToString())) return null;
        return JobApiSupport.TryParseIfMatch(header.ToString(), out var version) ? version : uint.MaxValue;
    }

    public static IActionResult NotFoundProblem(this ControllerBase c) =>
        c.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found", type: "https://tools.ietf.org/html/rfc9110#section-15.5.5");

    public static IActionResult Coded(this ControllerBase c, int status, string code, string title) =>
        c.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });

    public static IActionResult ConflictCode(this ControllerBase c, string code) =>
        c.Coded(StatusCodes.Status409Conflict, code, "The request conflicts with the current state.");

    public static IActionResult Precondition(this ControllerBase c, bool required) => required
        ? c.Problem(statusCode: StatusCodes.Status428PreconditionRequired, title: "If-Match header is required.")
        : c.Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The resource was modified by another request.");

    public static IActionResult Invalid(this ControllerBase c, string field, string message) =>
        c.ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { [field] = [message] }));

    public static IActionResult Invalid(this ControllerBase c, AssessmentValidationException e) => c.Invalid(e.Field, e.Message);
    public static IActionResult Invalid(this ControllerBase c, JobValidationException e) => c.Invalid(e.Field, e.Message);

    public static string ETag(uint version) => JobApiSupport.ETag(version);
}
