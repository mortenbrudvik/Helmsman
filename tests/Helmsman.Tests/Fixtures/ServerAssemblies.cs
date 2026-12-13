using System.Reflection;
using Helmsman.Infrastructure;

namespace Helmsman.Tests.Fixtures;

/// <summary>
/// The server's own code is in two assemblies: the engine library (Helmsman.Engine, src/Helmsman), with every tool, service
/// and wrapper, and the server exe (helmsman, src/Helmsman.Server), whose code is Program.cs's top-level statements. The
/// architecture tests that scan the server's code scan both, so the entry point stays under the same rules as the engine.
/// </summary>
public static class ServerAssemblies
{
    /// <summary>The engine library, Helmsman.Engine.</summary>
    public static Assembly Engine { get; } = typeof(ServiceRegistration).Assembly;

    /// <summary>The server exe's assembly, helmsman (the test project references src/Helmsman.Server).</summary>
    public static Assembly Exe { get; } = Assembly.Load(new AssemblyName("helmsman"));

    /// <summary>Both, the engine first.</summary>
    public static IReadOnlyList<Assembly> All { get; } = [Engine, Exe];

    /// <summary>Every type of both assemblies, nested types included.</summary>
    public static IEnumerable<Type> Types => All.SelectMany(assembly => assembly.GetTypes());

    /// <summary>True when <paramref name="type"/> is defined in the engine or the exe.</summary>
    public static bool Defines(Type type) => All.Contains(type.Assembly);

    /// <summary>The type named <paramref name="fullName"/> in the engine or the exe, or null.</summary>
    public static Type? TypeNamed(string fullName) =>
        All.Select(assembly => assembly.GetType(fullName)).FirstOrDefault(type => type != null);
}
