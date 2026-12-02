using System.Xml.Linq;

namespace TalentFlow.ArchitectureTests;

/// <summary>
/// Enforces layering on the declared ProjectReferences (csproj), which is stricter than
/// inspecting compiled assembly references (the compiler drops unused references).
/// Rules: Domain -> nothing; Application -> Domain; Infrastructure -> Application(+Domain);
/// Api -> Application, Infrastructure; nothing in src references Api or a test project.
/// </summary>
public class LayerDependencyTests
{
    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TalentFlow.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Solution root not found.");
    }

    private static string[] ProjectRefs(string project)
    {
        var path = Path.Combine(Root, "src", $"TalentFlow.{project}", $"TalentFlow.{project}.csproj");
        return XDocument.Load(path).Descendants("ProjectReference")
            .Select(e => Path.GetFileNameWithoutExtension(((string)e.Attribute("Include")!).Replace('\\', '/')))
            .ToArray();
    }

    [Fact]
    public void Domain_references_no_project() => Assert.Empty(ProjectRefs("Domain"));

    [Fact]
    public void Application_references_only_Domain() =>
        Assert.Equal(["TalentFlow.Domain"], ProjectRefs("Application"));

    [Fact]
    public void Infrastructure_does_not_reference_Api() =>
        Assert.DoesNotContain("TalentFlow.Api", ProjectRefs("Infrastructure"));

    [Theory]
    [InlineData("Domain")]
    [InlineData("Application")]
    [InlineData("Infrastructure")]
    public void Inner_layers_never_reference_Api_or_tests(string project)
    {
        Assert.DoesNotContain(ProjectRefs(project),
            r => r == "TalentFlow.Api" || r.EndsWith("Tests", StringComparison.Ordinal));
    }

    [Fact]
    public void Domain_has_no_framework_package_references()
    {
        var path = Path.Combine(Root, "src", "TalentFlow.Domain", "TalentFlow.Domain.csproj");
        Assert.Empty(XDocument.Load(path).Descendants("PackageReference"));
    }

    [Fact]
    public void Tenant_filter_bypasses_and_raw_sql_calls_are_allowlisted()
    {
        var migrations = new[]
        {
            "src/TalentFlow.Infrastructure/Migrations/20261130121102_InitialM1.cs",
            "src/TalentFlow.Infrastructure/Migrations/20261130124438_AddOrganizationMembershipForeignKeys.cs"
        };
        var allowlist = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["IgnoreQueryFilters"] = [
                "src/TalentFlow.Infrastructure/Persistence/MembershipQueries.cs",
                // M3: the single audited entry point for public job reads and candidate favorites.
                "src/TalentFlow.Infrastructure/Persistence/PublicJobQueries.cs",
                // M4: the single audited entry point for a candidate's own applications (and the retained resume of an application).
                "src/TalentFlow.Infrastructure/Persistence/CandidateApplicationQueries.cs",
                // M6: the single audited entry point for a candidate's own assessments (and the set-based expiry); a candidate has no tenant.
                "src/TalentFlow.Infrastructure/Persistence/CandidateAssessmentQueries.cs",
                // M7: the candidate's own interviews (no tenant) and the invitation acceptance by exact token hash (the invitee is not a member yet).
                "src/TalentFlow.Infrastructure/Persistence/CandidateInterviewQueries.cs",
                "src/TalentFlow.Infrastructure/Persistence/InvitationAcceptQueries.cs",
                // M8: audited cross-tenant deletion and retention maintenance only.
                "src/TalentFlow.Infrastructure/Persistence/DeletionMaintenanceQueries.cs",
                "src/TalentFlow.Infrastructure/Persistence/RetentionMaintenanceQueries.cs"
            ],
            ["FromSqlRaw"] = migrations,
            ["ExecuteSqlRaw"] = migrations
        };
        var patterns = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["IgnoreQueryFilters"] = @"\bIgnoreQueryFilters\s*(?:<[^>]+>)?\s*\(",
            ["FromSqlRaw"] = @"\bFromSqlRaw(?:Async)?\s*(?:<[^>]+>)?\s*\(",
            ["ExecuteSqlRaw"] = @"\bExecuteSqlRaw(?:Async)?\s*(?:<[^>]+>)?\s*\("
        };
        var violations = Directory.GetFiles(Path.Combine(Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(file => new
            {
                Path = Path.GetRelativePath(Root, file).Replace('\\', '/'),
                Source = File.ReadAllText(file)
            })
            .SelectMany(file => patterns
                .Where(entry => System.Text.RegularExpressions.Regex.IsMatch(file.Source, entry.Value))
                .Where(entry => !allowlist[entry.Key].Contains(file.Path, StringComparer.Ordinal))
                .Select(entry => $"{entry.Key} in {file.Path}"))
            .ToArray();

        Assert.Empty(violations);
    }

    [Fact]
    public void Anonymous_endpoints_are_allowlisted()
    {
        // Every anonymous surface must be listed here on purpose (and documented in docs/SECURITY.md).
        string[] allowed =
        [
            "src/TalentFlow.Api/Controllers/AuthController.cs",
            "src/TalentFlow.Api/Controllers/PublicJobsController.cs",
            "src/TalentFlow.Api/Program.cs"
        ];
        var violations = Directory.GetFiles(Path.Combine(Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(Root, file).Replace('\\', '/'))
            .Where(path => !path.Contains("/obj/") && !path.Contains("/bin/"))
            .Where(path => File.ReadAllText(Path.Combine(Root, path)).Contains("AllowAnonymous", StringComparison.Ordinal))
            .Where(path => !allowed.Contains(path, StringComparer.Ordinal))
            .ToArray();
        Assert.Empty(violations);
    }
}
