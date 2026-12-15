using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Helmsman.Infrastructure;

namespace Helmsman.Tests.Contract;

/// <summary>
/// Contract: get_server_info over MCP, through the production tool and filter registrations with the contract services
/// (a real report over mocked sources). It reports the revision and client of the session it is called on, on every
/// revision a client may negotiate, and how many tools the server serves; read-only mode serves it.
/// </summary>
public class ServerInfoToolContractTests
{
    public static TheoryData<string?> Revisions => InProcessMcpServer.Revisions();

    [Theory]
    [MemberData(nameof(Revisions))]
    public async Task GetServerInfo_ReportsTheSessionItIsCalledOn(string? revision)
    {
        // Arrange
        using var services = new ContractServices(ContractMode.Typical);
        var client = new McpClientOptions { ClientInfo = new Implementation { Name = "contract-test", Version = "3.1.4" } };
        await using var server = await InProcessMcpServer.StartAsync(
            [],
            builder => builder.AddHelmsmanTools(),
            clientOptions: InProcessMcpServer.WithRevision(client, revision),
            configureServices: services.Register);

        // Act
        var info = Json(await server.CallToolAsync("get_server_info"));

        // Assert
        var connection = info.GetProperty("connection");
        connection.GetProperty("protocolVersion").GetString().Should().Be(revision ?? InProcessMcpServer.LatestRevision);
        connection.GetProperty("clientName").GetString().Should().Be("contract-test");
        connection.GetProperty("clientVersion").GetString().Should().Be("3.1.4");
        info.GetProperty("toolsets").GetProperty("servedTools").GetInt32().Should().Be(ServerToolCatalog.ServedToolNames.Count);
    }

    [Fact]
    public async Task GetServerInfo_WarnsAboutSettingsStillGivenUnderTheirOldNames()
    {
        // Arrange - what SettingNames.FindOld found in the server's environment at start
        using var services = new ContractServices(ContractMode.Typical);
        var old = SettingNames.FindOld(name => name switch
        {
            "WAM_TOOLSETS" => "all",
            "WAM_DENY_PROCESSES" => "keepass",
            "HELMSMAN_DENY_PROCESSES" => "notepad",
            _ => null
        });
        await using var server = await InProcessMcpServer.StartAsync(
            [], builder => builder.AddHelmsmanTools(),
            configureServices: host =>
            {
                services.Register(host);
                host.AddSingleton(old);
            });

        // Act
        var warnings = Json(await server.CallToolAsync("get_server_info")).GetProperty("warnings").EnumerateArray()
            .Select(w => w.GetString()!).ToList();

        // Assert
        warnings.Should().Equal(old.Warnings);
        warnings.Should().Contain(w => w.StartsWith("WAM_TOOLSETS is the name") && w.Contains("HELMSMAN_TOOLSETS"));
        warnings.Should().Contain(w => w.StartsWith("WAM_DENY_PROCESSES is ignored"));
        warnings.Should().OnlyContain(w => !w.Contains("keepass") && !w.Contains("notepad"));
    }

    [Fact]
    public async Task GetServerInfo_ReportsTheEnvironment()
    {
        using var services = new ContractServices(ContractMode.Typical);
        await using var server = await InProcessMcpServer.StartAsync(
            [], builder => builder.AddHelmsmanTools(), configureServices: services.Register);

        var info = Json(await server.CallToolAsync("get_server_info"));

        info.GetProperty("server").GetProperty("name").GetString().Should().Be("helmsman");
        info.GetProperty("server").GetProperty("sdkVersion").GetString().Should().Be(ServerVersion.SdkVersion);
        info.GetProperty("process").GetProperty("integrityLevel").GetString().Should().Be("Medium");
        info.GetProperty("process").GetProperty("dpiAwareness").GetString().Should().Be("PerMonitorV2");
        info.GetProperty("desktop").GetProperty("inputDesktopAvailable").GetBoolean().Should().BeTrue();
        info.GetProperty("monitors").GetArrayLength().Should().Be(TypicalDesktop.Monitors.Count);
        info.GetProperty("host").GetProperty("windows")[0].GetProperty("processName").GetString().Should().Be("WindowsTerminal");
        info.GetProperty("input").GetProperty("hotkey").GetProperty("state").GetString().Should().Be("Registered");
        info.GetProperty("toolsets").GetProperty("source").GetString().Should().Be(ToolsetSelection.AllKeyword);
        info.GetProperty("paths").GetProperty("auditLog").GetString().Should().Be(services.AuditFolder);
        info.TryGetProperty("warnings", out _).Should().BeFalse("nothing is wrong on the typical desktop");
    }

    [Fact]
    public async Task GetServerInfo_OnALockedDesktop_ReportsWarnings()
    {
        using var services = new ContractServices(ContractMode.Failing);
        await using var server = await InProcessMcpServer.StartAsync(
            [], builder => builder.AddHelmsmanTools(), configureServices: services.Register);

        var result = await server.CallToolAsync("get_server_info");

        result.IsError.Should().NotBe(true, "the report itself succeeds; the warnings say what will fail");
        var warnings = Json(result).GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).ToList();
        warnings.Should().Contain(w => w!.Contains("locked")).And.Contain(w => w!.Contains("DPI awareness"));
    }

    [Fact]
    public async Task ReadOnlyMode_ServesGetServerInfo_AndItReportsTheMode()
    {
        // Arrange
        using var services = new ContractServices(ContractMode.Typical);
        var readOnly = ToolsetSelection.FromEnvironment(name => name == ToolsetSelection.ReadOnlyVariable ? "1" : null, Toolsets.Server);
        await using var server = await InProcessMcpServer.StartAsync(
            [], builder => builder.AddHelmsmanTools(readOnly), configureServices: services.Register);

        // Act
        var listed = await server.Client.ListToolsAsync();
        var info = Json(await server.CallToolAsync("get_server_info"));

        // Assert
        listed.Select(t => t.Name).Should().Contain("get_server_info");
        info.GetProperty("toolsets").GetProperty("readOnly").GetBoolean().Should().BeTrue();
        info.GetProperty("toolsets").GetProperty("servedTools").GetInt32().Should().Be(listed.Count);
    }

    [Fact]
    public async Task GetServerInfo_ListsTheServedResourcesAndPrompts()
    {
        // Roadmap M6.9: an agent whose client shows resources and prompts only to the user still learns they exist, and
        // read-only mode leaves out the prompts that act
        using var services = new ContractServices(ContractMode.Typical);
        var readOnly = ToolsetSelection.FromEnvironment(name => name == ToolsetSelection.ReadOnlyVariable ? "1" : null, Toolsets.Server);
        await using var all = await InProcessMcpServer.StartAsync(
            [], builder => builder.AddHelmsmanTools(), configureServices: services.Register);
        await using var reading = await InProcessMcpServer.StartAsync(
            [], builder => builder.AddHelmsmanTools(readOnly), configureServices: services.Register);

        var toolsets = Json(await all.CallToolAsync("get_server_info")).GetProperty("toolsets");
        var readOnlyToolsets = Json(await reading.CallToolAsync("get_server_info")).GetProperty("toolsets");

        Names(toolsets, "resources").Should().Equal("helmsman://layouts/{name}", "helmsman://monitors", "helmsman://windows");
        Names(toolsets, "prompts").Should().Equal("arrange_workspace", "automate_app", "diagnose_click", "fill_form");
        Names(readOnlyToolsets, "prompts").Should().Equal("diagnose_click");
    }

    [Fact]
    public async Task GetServerInfo_LeavesOutResourcesAndPrompts_WhenNoneIsServed()
    {
        using var services = new ContractServices(ContractMode.Typical);
        var serverOnly = ToolsetSelection.FromEnvironment(name => name == ToolsetSelection.ToolsetsVariable ? "server" : null, Toolsets.Server);
        await using var server = await InProcessMcpServer.StartAsync(
            [], builder => builder.AddHelmsmanTools(serverOnly), configureServices: services.Register);

        var toolsets = Json(await server.CallToolAsync("get_server_info")).GetProperty("toolsets");

        toolsets.TryGetProperty("resources", out _).Should().BeFalse();
        toolsets.TryGetProperty("prompts", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetServerInfo_OfAnEngineConfiguredByOptions_ReportsTheOptionsSource_AndNoOldNameWarnings()
    {
        // Arrange - an engine an app configured in code, given an environment whose variables (old names and new) would change
        // every setting and add warnings if the engine read them; get_server_info over the engine's own settings
        const string source = "Glimt settings";
        using var services = new ContractServices(ContractMode.Typical);
        var environment = new Dictionary<string, string>
        {
            ["WAM_TOOLSETS"] = "all",
            ["WAM_DENY_PROCESSES"] = "notepad",
            ["HELMSMAN_DESTRUCTIVE_CHORDS"] = "^{NOPE}",
            ["HELMSMAN_ALLOWED_PROTOCOLS"] = "javascript",
            ["HELMSMAN_UIA_ENGINE"] = "uia9",
            ["HELMSMAN_ALLOW_USER_CLIPBOARD"] = "maybe",
        };
        var engineServices = new ServiceCollection();
        engineServices.AddLogging();
        engineServices.AddHelmsmanEngine(
            new HelmsmanEngineOptions(services.AuditFolder)
            {
                SettingsSource = source,
                TakeoverDetection = TakeoverMode.Warn,
                PauseHotkey = PauseHotkeyOptions.ForChord("Ctrl+Alt+F12", source),
                DestructiveChords = ["^q"],
                AllowUserClipboard = true,
                AllowedProtocols = ["vscode"],
                UiaEngine = UiaEngine.Uia3,
                DeniedProcesses = () => ["KeePass"],
            },
            name => environment.GetValueOrDefault(name));
        engineServices.AddSingleton(Permissive.Windows);
        using var engine = engineServices.BuildServiceProvider();
        await using var server = await InProcessMcpServer.StartAsync(
            [], builder => builder.AddHelmsmanTools(ToolsetSelection.For()),
            configureServices: host =>
            {
                services.Register(host);
                var safety = new InputSafetyInfo(Permissive.HostGuard, engine.GetRequiredService<ITargetPolicy>(),
                    engine.GetRequiredService<InputGuardOptions>());
                var hotkey = new PauseHotkeyListener(new FakeHotkeyWrapper(), engine.GetRequiredService<PauseHotkeyOptions>());
                host.AddSingleton<IServerInfoService>(sp => new ServerInfoService(
                    services.SystemInfo.Object, services.SecurityProbe.Object, services.Monitors.Object, safety, services.Session,
                    hotkey, services.Layouts.Object, services.NativeWindows.Object, sp.GetService<ToolsetSelection>(), services.Audit,
                    engine.GetRequiredService<ClipboardOptions>(), engine.GetRequiredService<ProtocolAllowlist>(),
                    engine.GetRequiredService<UiaEngineOptions>(), oldSettingNames: engine.GetRequiredService<OldSettingNames>()));
            });

        // Act
        var info = Json(await server.CallToolAsync("get_server_info"));

        // Assert - each setting given in code reports the app's source, and nothing names a variable the engine never read
        var safetyInfo = info.GetProperty("safety");
        safetyInfo.GetProperty("deniedProcesses").EnumerateArray().Select(e => e.GetString()).Should().Equal("KeePass");
        safetyInfo.GetProperty("denyListSource").GetString().Should().Be(source);
        safetyInfo.GetProperty("destructiveChords").EnumerateArray().Select(e => e.GetString()).Should().Equal("^q");
        safetyInfo.GetProperty("destructiveChordSource").GetString().Should().Be(source);
        safetyInfo.GetProperty("userClipboardAllowed").GetBoolean().Should().BeTrue();
        safetyInfo.GetProperty("allowedProtocols").EnumerateArray().Select(e => e.GetString()).Should().Contain("vscode").And.NotContain("javascript");
        var hotkeyInfo = info.GetProperty("input").GetProperty("hotkey");
        hotkeyInfo.GetProperty("chord").GetString().Should().Be("Ctrl+Alt+F12");
        hotkeyInfo.GetProperty("source").GetString().Should().Be(source);
        info.GetProperty("uiAutomation").GetProperty("source").GetString().Should().Be(source);
        info.GetProperty("toolsets").GetProperty("source").GetString().Should().Be(ToolsetSelection.OptionsSource);
        var warnings = info.TryGetProperty("warnings", out var list) ? list.EnumerateArray().Select(w => w.GetString()!).ToList() : [];
        warnings.Should().NotContain(w => w.Contains("WAM_") || w.Contains("HELMSMAN_"));
        info.GetRawText().Should().NotContain("WAM_").And.NotContain("HELMSMAN_");
    }

    private static IEnumerable<string?> Names(JsonElement toolsets, string member) =>
        toolsets.GetProperty(member).EnumerateArray().Select(e => e.GetString());

    private static JsonElement Json(CallToolResult result)
    {
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, "the call failed with: {0}", text);
        return JsonDocument.Parse(text).RootElement;
    }
}
