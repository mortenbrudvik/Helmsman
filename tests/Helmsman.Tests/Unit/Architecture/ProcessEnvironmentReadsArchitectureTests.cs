using System.Text.RegularExpressions;

namespace Helmsman.Tests.Unit.Architecture;

/// <summary>
/// Keeps the engine library (src\Helmsman) from reading the process environment behind an embedding app's back: a setting is
/// read through the reader the registration was given (AddHelmsmanServices' environment, which AddHelmsmanEngine replaces
/// with a reader that finds nothing unless ReadEnvironment is true), never through a call that falls back to the process
/// environment on its own. This scans the library's source for those calls: a FromEnvironment without a reader (or with a
/// null one), a SettingNames.Read or FindOld without a reader, a reader passed as <c>environment: null</c>, and
/// Environment.GetEnvironmentVariable. Only the lines below may hold one, each with its reason; a line listed here that is
/// gone fails too, so the list stays short. A null reader held in a variable, Environment.ExpandEnvironmentVariables (paths
/// such as %LOCALAPPDATA%\x, which a tool or folder setting may hold) and a ProcessStartInfo's environment are not checked.
/// SettingNamesArchitectureTests keeps every variable read inside SettingNames.
/// </summary>
public sealed partial class ProcessEnvironmentReadsArchitectureTests
{
    /// <summary>The lines that may read the process environment, by file (under src\Helmsman) and text, with the reason.</summary>
    private static readonly Dictionary<(string File, string Line), string> Allowed = new()
    {
        [("Infrastructure/EngineRegistration.cs", "services.AddHelmsmanEngine(options, environment: null);")] =
            "the public overload without a reader: the process environment, read only when ReadEnvironment is true",
        [("Infrastructure/ServiceRegistration.cs", "services.AddHelmsmanServices(layoutStorage, auditLog, environment: null);")] =
            "helmsman.exe's registration, which reads the process environment; AddHelmsmanEngine calls the overload with a reader",
        [("Infrastructure/ToolsetSelection.cs", "public static ToolsetSelection FromEnvironment() => FromEnvironment(null, Toolsets.Server);")] =
            "helmsman.exe's toolset selection (Program.cs); an embedding app passes its own selection to AddHelmsmanTools",
        [("Models/TargetPolicySettings.cs", "public static TargetPolicySettings FromEnvironment() => FromEnvironment(null);")] =
            "a public convenience overload for helmsman.exe's reading; the library calls the one with a reader",
        [("Services/InputGuardOptions.cs", "public static InputGuardOptions FromEnvironment() => FromEnvironment(null);")] =
            "a public convenience overload for helmsman.exe's reading; the library calls the one with a reader",
        [("Models/SettingNames.cs", "private static readonly Func<string, string?> ProcessEnvironment = Environment.GetEnvironmentVariable;")] =
            "what a null reader means: the process environment, for helmsman.exe",
        [("Services/ExecutableResolver.cs", "() => Environment.GetEnvironmentVariable(\"PATH\"),")] =
            "where a command is looked up, not a setting: the search path, as Windows uses it for the app",
        [("Services/ExecutableResolver.cs", "() => Environment.GetEnvironmentVariable(\"PATHEXT\"))")] =
            "where a command is looked up, not a setting: the extensions the shell runs",
        [("Services/DebugBrowserProfiles.cs", "public static DebugBrowserProfiles FromEnvironment() => new(")] =
            "reads no variable: the profile folders under the local application data folder and the temp folder",
        [("Infrastructure/ServiceRegistration.cs", "services.AddSingleton(_ => DebugBrowserProfiles.FromEnvironment());")] =
            "DebugBrowserProfiles.FromEnvironment reads no variable (folders only)",
        [("Services/DebugBrowserLauncher.cs", "_debugBrowserProfiles = debugBrowserProfiles ?? DebugBrowserProfiles.FromEnvironment();")] =
            "DebugBrowserProfiles.FromEnvironment reads no variable (folders only)",
    };

    [GeneratedRegex(
        @"\bFromEnvironment\(\s*(null\b[^)]*)?\)|\bFromEnvironment\(\s*null\b|\bSettingNames\.Read\(\s*null\b|\bFindOld\(\s*(null\s*)?\)|" +
        @"\benvironment:\s*null\b|\bEnvironment\.GetEnvironmentVariable\b")]
    private static partial Regex ImplicitRead();

    [Fact]
    public void TheLibrary_ReadsTheProcessEnvironment_OnlyWhereListed()
    {
        // Arrange
        var libraryRoot = RepositoryFiles.PathOf("src", "Helmsman");
        var files = Directory.EnumerateFiles(libraryRoot, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .ToList();

        // Act - every code line (not a comment line) with a read that falls back to the process environment
        var found = files
            .SelectMany(f => File.ReadAllLines(f).Select(line => (
                File: Path.GetRelativePath(libraryRoot, f).Replace(Path.DirectorySeparatorChar, '/'),
                Line: line.Trim())))
            .Where(l => !l.Line.StartsWith("//", StringComparison.Ordinal) && ImplicitRead().IsMatch(l.Line))
            .ToList();

        // Assert
        files.Should().Contain(f => f.EndsWith("SettingNames.cs", StringComparison.Ordinal), "the scan must reach the library");
        found.Where(l => !Allowed.ContainsKey(l)).Select(l => $"{l.File}: {l.Line}").Should().BeEmpty(
            "a setting is read through the registration's reader, so an embedded engine reads no variable unless " +
            "ReadEnvironment is true; pass the reader on, or list the line here with the reason it may read the process");
        Allowed.Keys.Where(k => !found.Contains(k)).Select(k => $"{k.File}: {k.Line}").Should().BeEmpty(
            "a line listed here that is gone is taken off the list");
    }

    [Theory]
    [InlineData("var options = LayoutStorageOptions.FromEnvironment();", true)]
    [InlineData("var options = LayoutStorageOptions.FromEnvironment(null);", true)]
    [InlineData("var selection = ToolsetSelection.FromEnvironment(null, catalog);", true)]
    [InlineData("var value = SettingNames.Read(null, SettingNames.UiaEngine);", true)]
    [InlineData("var old = SettingNames.FindOld();", true)]
    [InlineData("var old = SettingNames.FindOld(null);", true)]
    [InlineData("services.AddHelmsmanServices(a, b, environment: null);", true)]
    [InlineData("var path = Environment.GetEnvironmentVariable(\"X\");", true)]
    [InlineData("var options = LayoutStorageOptions.FromEnvironment(environment);", false)]
    [InlineData("var value = SettingNames.Read(environment, SettingNames.UiaEngine);", false)]
    [InlineData("var old = SettingNames.FindOld(reader);", false)]
    public void TheReadPattern_FindsAReadWithoutAReader_AndNotOneWithIt(string line, bool found)
    {
        ImplicitRead().IsMatch(line).Should().Be(found);
    }
}
