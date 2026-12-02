using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace TalentFlow.IntegrationTests.Adversarial.M3;

[Collection(AdversarialCollection.Name)]
public sealed class AnonymousSurfaceAllowlistTests(PostgresFixture postgres) : JobAdversarialTestBase(postgres)
{
    /// <summary>
    /// Strengthens the static file-name check in LayerDependencyTests.Anonymous_endpoints_are_allowlisted
    /// by inspecting the actual runtime EndpointDataSource: every RouteEndpoint carrying IAllowAnonymous
    /// metadata (whether via [AllowAnonymous], .AllowAnonymous(), or a custom attribute) must match the
    /// exact explicit allowlist of anonymous routes and HTTP methods.
    /// </summary>
    [Fact]
    public void Anonymous_endpoints_are_allowlisted()
    {
        using var scope = CreateScope();
        var dataSource = scope.ServiceProvider.GetRequiredService<EndpointDataSource>();

        var routeEndpoints = dataSource.Endpoints.OfType<RouteEndpoint>().ToList();
        Assert.NotEmpty(routeEndpoints);

        static string NormalizeRoute(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "/";
            var trimmed = raw.Trim();
            return trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
        }

        static string FormatEndpoint(RouteEndpoint endpoint)
        {
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
            var methodPart = methods is null || methods.Count == 0
                ? "ANY"
                : string.Join(",", methods.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).Select(m => m.ToUpperInvariant()));
            return $"{methodPart} {NormalizeRoute(endpoint.RoutePattern.RawText)}";
        }

        var actualAnonymous = routeEndpoints
            .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            .Select(FormatEndpoint)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        string[] expectedAllowlist =
        [
            "ANY /health/live",
            "ANY /health/ready",
            "GET /api/jobs",
            "GET /api/jobs/{id}",
            "POST /api/auth/confirm-email",
            "POST /api/auth/login",
            "POST /api/auth/refresh",
            "POST /api/auth/register",
            "POST /api/auth/resend-confirmation"
        ];
        Array.Sort(expectedAllowlist, StringComparer.Ordinal);

        Assert.Equal(expectedAllowlist, actualAnonymous);

        // Confirm there is NO DELETE endpoint for jobs in the registered route table.
        var jobDeleteEndpoints = routeEndpoints
            .Where(e => NormalizeRoute(e.RoutePattern.RawText).Equals("/api/organizations/{orgId:guid}/jobs/{id:guid}", StringComparison.OrdinalIgnoreCase))
            .Where(e =>
            {
                var methods = e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
                return methods is not null && methods.Any(m => string.Equals(m, "DELETE", StringComparison.OrdinalIgnoreCase));
            })
            .ToArray();
        Assert.Empty(jobDeleteEndpoints);
    }

    [Fact]
    public async Task Unauthenticated_requests_to_every_m3_management_and_favorites_route_return_401_with_no_store()
    {
        var orgId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var reqId = Guid.NewGuid();

        var calls = new (HttpMethod Method, string Uri, object? Body)[]
        {
            (HttpMethod.Get, $"/api/organizations/{orgId}/jobs", null),
            (HttpMethod.Post, $"/api/organizations/{orgId}/jobs", ValidJobBody()),
            (HttpMethod.Get, $"/api/organizations/{orgId}/jobs/{jobId}", null),
            (HttpMethod.Put, $"/api/organizations/{orgId}/jobs/{jobId}", ValidJobBody()),
            (HttpMethod.Post, $"/api/organizations/{orgId}/jobs/{jobId}/publish", new { reason = "anon" }),
            (HttpMethod.Post, $"/api/organizations/{orgId}/jobs/{jobId}/resume", new { reason = "anon" }),
            (HttpMethod.Post, $"/api/organizations/{orgId}/jobs/{jobId}/pause", new { reason = "anon" }),
            (HttpMethod.Post, $"/api/organizations/{orgId}/jobs/{jobId}/close", new { reason = "anon" }),
            (HttpMethod.Post, $"/api/organizations/{orgId}/jobs/{jobId}/archive", new { reason = "anon" }),
            (HttpMethod.Get, $"/api/organizations/{orgId}/jobs/{jobId}/history", null),
            (HttpMethod.Get, $"/api/organizations/{orgId}/jobs/{jobId}/requirements", null),
            (HttpMethod.Post, $"/api/organizations/{orgId}/jobs/{jobId}/requirements", ValidRequirementBody()),
            (HttpMethod.Put, $"/api/organizations/{orgId}/jobs/{jobId}/requirements/{reqId}", ValidRequirementBody()),
            (HttpMethod.Delete, $"/api/organizations/{orgId}/jobs/{jobId}/requirements/{reqId}", null),
            (HttpMethod.Get, "/api/candidates/me/favorites", null),
            (HttpMethod.Put, $"/api/candidates/me/favorites/{jobId}", null),
            (HttpMethod.Delete, $"/api/candidates/me/favorites/{jobId}", null)
        };

        foreach (var (method, uri, body) in calls)
        {
            using var req = new HttpRequestMessage(method, uri);
            if (body is not null) req.Content = System.Net.Http.Json.JsonContent.Create(body);
            using var res = await Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            AssertNoStore(res);
        }
    }
}
