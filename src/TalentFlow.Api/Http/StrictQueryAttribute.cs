using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace TalentFlow.Api.Http;

/// <summary>
/// Rejects any query key that is not in the allowlist (400, uniform problem details, nothing echoed). As a RESOURCE filter it runs AFTER the
/// endpoint authorization (authentication 401, OrganizationRoute* 404 / role 404) and BEFORE model binding and the body: so an anonymous caller or a
/// non-member never learns which parameters a route accepts (no 400 oracle), and an authorized caller is refused before any body is read.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class StrictQueryAttribute(params string[] allowed) : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var query = context.HttpContext.Request.Query;
        foreach (var key in query.Keys)
        {
            if (!allowed.Contains(key, StringComparer.OrdinalIgnoreCase) || query[key].Count > 1)
            {
                context.Result = new BadRequestObjectResult(new ValidationProblemDetails(new Dictionary<string, string[]> { ["query"] = ["Unsupported query parameter."] })
                    { Status = StatusCodes.Status400BadRequest });
                return;
            }
        }
    }

    public void OnResourceExecuted(ResourceExecutedContext context) { }
}
