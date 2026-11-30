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
}
