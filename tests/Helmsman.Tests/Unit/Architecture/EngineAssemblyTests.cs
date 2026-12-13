namespace Helmsman.Tests.Unit.Architecture;

/// <summary>
/// The engine is a library, Helmsman.Engine, that another app can host in-process; the server exe (src/Helmsman.Server,
/// helmsman.exe) holds only the entry point. These tests read the loaded assemblies' metadata only.
/// </summary>
public class EngineAssemblyTests
{
    [Fact]
    public void TheEngine_IsALibraryNamedHelmsmanEngine()
    {
        var engine = typeof(Helmsman.Infrastructure.ServiceRegistration).Assembly;
        engine.GetName().Name.Should().Be("Helmsman.Engine");
        engine.EntryPoint.Should().BeNull();
    }

    [Fact]
    public void TheServerExe_HoldsOnlyTheEntryPoint()
    {
        // Code in the exe would be missing from an app that hosts the engine; Coverlet's trackers and the compiler's
        // helper types are not server code
        var exe = ServerAssemblies.Exe;

        exe.GetName().Name.Should().Be("helmsman");
        exe.EntryPoint.Should().NotBeNull();
        exe.GetTypes()
            .Select(IlCalls.OutermostType)
            .Where(t => !t.Name.StartsWith('<') && t.Namespace?.StartsWith("Coverlet.", StringComparison.Ordinal) != true)
            .Select(t => t.FullName)
            .Distinct()
            .Should().Equal(["Program"]);
    }
}
