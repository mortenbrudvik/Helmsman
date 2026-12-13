using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Helmsman.Infrastructure;

namespace Helmsman.Tests.Integration;

/// <summary>
/// AddHelmsmanEngine, the one registration call of an embedding app. Resolving only constructs services; the audit and
/// layout folders are temporary, so nothing is created under %LOCALAPPDATA%.
/// </summary>
[Collection(RealUiAutomationCollection.Name)]
public class EngineRegistrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"EngineTests_{Guid.NewGuid()}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ServiceProvider BuildEngine(string? layouts = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHelmsmanEngine(new HelmsmanEngineOptions(Path.Combine(_root, "audit")) { LayoutsFolder = layouts });
        return services.BuildServiceProvider();
    }

    [Fact]
    public void AddHelmsmanEngine_EveryServiceAndToolClassResolves()
    {
        using var provider = BuildEngine();
        var services = new ServiceCollection();
        services.AddHelmsmanEngine(new HelmsmanEngineOptions(Path.Combine(_root, "audit")));

        foreach (var registration in services.Where(r => r.ServiceType.Assembly == typeof(ServiceRegistration).Assembly))
        {
            provider.GetService(registration.ServiceType).Should().NotBeNull("{0} must resolve", registration.ServiceType.Name);
        }

        var toolTypes = typeof(ServiceRegistration).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() != null).ToList();
        toolTypes.Should().NotBeEmpty();
        foreach (var toolType in toolTypes)
        {
            provider.GetService(toolType).Should().NotBeNull("{0} must be registered", toolType.Name);
        }
    }

    [Fact]
    public void AddHelmsmanEngine_HostGuardIsOwnProcessOnly()
    {
        using var provider = BuildEngine();

        provider.GetRequiredService<HostGuardOptions>().Mode.Should().Be(HostGuardMode.OwnProcessOnly);
    }

    [Fact]
    public async Task AddHelmsmanEngine_AuditLog_WritesToTheGivenFolder()
    {
        using var provider = BuildEngine();
        var log = provider.GetRequiredService<IAuditLog>();
        var expected = Path.Combine(_root, "audit");

        log.Folder.Should().Be(expected);
        var call = log.Begin("get_monitors", new Dictionary<string, System.Text.Json.JsonElement>(), "1");
        await log.EndAsync(call, null, AuditOutcome.Ok);

        var file = Path.Combine(expected, $"{DateTime.Now:yyyy-MM-dd}.jsonl");
        File.Exists(file).Should().BeTrue("the entry lands in the given folder");
        Directory.GetFiles(expected, "*.jsonl").Should().OnlyContain(f => Path.GetFileName(f) == Path.GetFileName(file));
    }

    [Fact]
    public void AddHelmsmanEngine_LayoutsFolder_WhenGiven_IsUsed()
    {
        var layouts = Path.Combine(_root, "layouts");
        using var provider = BuildEngine(layouts);

        provider.GetRequiredService<ILayoutService>().LayoutsPath.Should().Be(layouts);
    }

    [Fact]
    public void AddHelmsmanServices_StillUsesAgentAncestors()
    {
        using var provider = new ServiceCollection()
            .AddHelmsmanServices(() => LayoutStorageOptions.ForPath(Path.Combine(_root, "layouts")),
                () => AuditLogOptions.ForFolder(Path.Combine(_root, "audit")))
            .BuildServiceProvider();

        provider.GetRequiredService<HostGuardOptions>().Should().BeSameAs(HostGuardOptions.Default);
        HostGuardOptions.Default.Mode.Should().Be(HostGuardMode.AgentAncestors);
    }
}
