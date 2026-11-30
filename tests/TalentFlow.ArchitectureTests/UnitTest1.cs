using System.Reflection;

namespace TalentFlow.ArchitectureTests;

public class LayerTests
{
    private static string[] Refs(Assembly a) => a.GetReferencedAssemblies().Select(r => r.Name!).ToArray();

    [Fact]
    public void Domain_has_no_project_dependencies() =>
        Assert.DoesNotContain(Refs(typeof(TalentFlow.Domain.AssemblyMarker).Assembly), n => n.StartsWith("TalentFlow."));

    [Fact]
    public void Application_depends_only_on_Domain() =>
        Assert.DoesNotContain(Refs(typeof(TalentFlow.Application.AssemblyMarker).Assembly),
            n => n.StartsWith("TalentFlow.") && n != "TalentFlow.Domain");
}
