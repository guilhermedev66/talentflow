using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace TalentFlow.Api.Http;

/// <summary>
/// Companion of <c>[RequestSizeLimit]</c>: a resource filter (so it runs after 401/404 authorization) that answers a declared Content-Length above the
/// limit with a uniform 413 problem document BEFORE any byte of the body is read. A chunked body is still stopped by <c>[RequestSizeLimit]</c> on the
/// server. Nothing about the request is echoed.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class BodyLimitAttribute(long maxBytes) : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        if (context.HttpContext.Request.ContentLength is { } length && length > maxBytes)
            context.Result = new ObjectResult(new ProblemDetails { Status = StatusCodes.Status413PayloadTooLarge, Title = "Request body too large." })
                { StatusCode = StatusCodes.Status413PayloadTooLarge };
    }

    public void OnResourceExecuted(ResourceExecutedContext context) { }
}
