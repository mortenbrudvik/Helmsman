using System.Globalization;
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
        var before = DateTime.Now;
        var call = log.Begin("get_monitors", new Dictionary<string, System.Text.Json.JsonElement>(), "1");
        await log.EndAsync(call, null, AuditOutcome.Ok);
        var after = DateTime.Now;

        // The local day the call started, named as AuditLog names it (invariant culture); either side of a midnight it spans
        var days = new[] { before, after }
            .Select(time => time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl")
            .Distinct()
            .ToList();
        var file = Directory.GetFiles(expected, "*.jsonl").Should().ContainSingle("the entry lands in the given folder").Subject;
        days.Should().Contain(Path.GetFileName(file));
    }

    [Fact]
    public async Task AddHelmsmanEngine_ADirectCall_IsWrittenToTheGivenAuditFolder()
    {
        // An invented call that returns a constant: it touches no window, and takes no gate
        using var provider = BuildEngine();
        var calls = provider.GetRequiredService<IEngineCalls>();
        var folder = Path.Combine(_root, "audit");

        var result = await calls.RunAsync("engine_registration_check", new { count = 3 },
            _ => Task.FromResult(new { Success = true }), CancellationToken.None);

        result.Success.Should().BeTrue();
        ((AuditLog)provider.GetRequiredService<IAuditLog>()).WaitForPendingLines(TimeSpan.FromSeconds(10)).Should().BeTrue();
        var line = Directory.GetFiles(folder, "*.jsonl").SelectMany(File.ReadAllLines).Should().ContainSingle().Subject;
        using var json = System.Text.Json.JsonDocument.Parse(line);
        json.RootElement.GetProperty("tool").GetString().Should().Be("engine_registration_check");
        json.RootElement.GetProperty("outcome").GetString().Should().Be(AuditOutcome.Ok);
        json.RootElement.GetProperty("via").GetString().Should().Be(AuditVia.Direct);
        json.RootElement.GetProperty("args").GetProperty("count").GetInt32().Should().Be(3);
    }

    [Fact]
    public void AddHelmsmanEngine_ResolvedHostGuard_RunsInOwnProcessMode()
    {
        using var provider = BuildEngine();

        var guard = provider.GetRequiredService<IHostGuard>();

        guard.Host.Ancestors.Should().BeEmpty("own-process mode records no ancestors");
        guard.Host.StartupForegroundWindow.Should().BeNull("own-process mode records no window in front at start");
        guard.IsHostProcess(Environment.ProcessId).Should().BeTrue();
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

    #region Settings given in code, and the environment read only when asked

    private const string Source = "Glimt settings";

    /// <summary>The option types AddHelmsmanEngine registers once each, and the services that read a setting.</summary>
    private static readonly Type[] SettingServices =
    [
        typeof(TakeoverOptions), typeof(PauseHotkeyOptions), typeof(InputGuardOptions), typeof(ClipboardOptions),
        typeof(ProtocolAllowlist), typeof(UiaEngineOptions), typeof(ProviderContainsOptions), typeof(ITargetPolicy),
        typeof(OldSettingNames), typeof(ILayoutService), typeof(IAuditLog), typeof(HostGuardOptions),
    ];

    private string AuditFolder => Path.Combine(_root, "audit");

    private string LayoutsFolder => Path.Combine(_root, "layouts");

    /// <summary>A value for every setting, under its HELMSMAN_ name, none of them the default: what a user set for helmsman.exe.</summary>
    private Dictionary<string, string> Variables => new()
    {
        [SettingNames.Toolsets] = "all",
        [SettingNames.ExcludeTools] = "kill_process",
        [SettingNames.ReadOnly] = "1",
        [SettingNames.DenyProcesses] = "notepad",
        [SettingNames.AllowProcesses] = "notepad, calc",
        [SettingNames.DestructiveChords] = "^{F5}",
        [SettingNames.AllowedProtocols] = "vscode",
        [SettingNames.AllowUserClipboard] = "1",
        [SettingNames.PauseHotkey] = "Ctrl+Alt+F12",
        [SettingNames.TakeoverDetection] = "stop",
        [SettingNames.AuditPath] = Path.Combine(_root, "variable-audit"),
        [SettingNames.LayoutsPath] = Path.Combine(_root, "variable-layouts"),
        [SettingNames.UiaEngine] = "uia2",
        [SettingNames.UiaProviderContains] = "1",
    };

    /// <summary>The same values under the names from before release 4.0.0 (WAM_), which get_server_info warns about.</summary>
    private Dictionary<string, string> OldVariables =>
        Variables.ToDictionary(variable => SettingNames.OldNameOf(variable.Key), variable => variable.Value);

    /// <summary>Every option set, none to the value of <see cref="Variables"/>.</summary>
    private HelmsmanEngineOptions AllOptions(bool readEnvironment = false) => new(AuditFolder)
    {
        ReadEnvironment = readEnvironment,
        SettingsSource = Source,
        LayoutsFolder = LayoutsFolder,
        TakeoverDetection = TakeoverMode.Warn,
        PauseHotkey = PauseHotkeyOptions.ForChord("Ctrl+Alt+F11", Source),
        DestructiveChords = ["^q", "%{F4}"],
        AllowUserClipboard = false,
        AllowedProtocols = ["zoommtg"],
        UiaEngine = UiaEngine.Uia3,
        UiaProviderContains = false,
        DeniedProcesses = () => ["KeePass", "mspaint.exe"],
        AllowedProcesses = ["mspaint", "calc"],
    };

    /// <summary>The engine of <paramref name="options"/>, with <paramref name="environment"/> as its environment.</summary>
    private static ServiceProvider Engine(
        HelmsmanEngineOptions options, Func<string, string?>? environment, Action<IServiceCollection>? after = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHelmsmanEngine(options, environment);
        after?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static Func<string, string?> Reader(IReadOnlyDictionary<string, string> variables, List<string>? asked = null) => name =>
    {
        if (asked != null)
        {
            lock (asked)
            {
                asked.Add(name);
            }
        }

        return variables.GetValueOrDefault(name);
    };

    public static TheoryData<bool> WithAndWithoutOptions => new() { false, true };

    [Theory]
    [MemberData(nameof(WithAndWithoutOptions))]
    public void AddHelmsmanEngine_ByDefault_NeverCallsTheReaderItIsGiven(bool allOptions)
    {
        // Arrange - a reader that records every name asked for. With ReadEnvironment false the engine puts a reader that finds
        // no variable in its place, so this proves the reader is ignored while every service, tool class and setting is
        // created. That no service reads the process environment instead (a null reader, a parameterless FromEnvironment) is
        // ProcessEnvironmentReadsArchitectureTests'; that every setting is then its built-in default is the next test's
        var asked = new List<string>();
        var options = allOptions ? AllOptions() : new HelmsmanEngineOptions(AuditFolder);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHelmsmanEngine(options, Reader(Variables, asked));
        using var provider = services.BuildServiceProvider();

        // Act - every service, tool class and hosted service is created (none started), and the policy checks twice
        foreach (var registration in services.Where(r => r.ServiceType.Assembly == typeof(ServiceRegistration).Assembly))
        {
            provider.GetService(registration.ServiceType).Should().NotBeNull();
        }

        provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().Should().NotBeEmpty();
        var policy = provider.GetRequiredService<ITargetPolicy>();
        policy.Evaluate(["KeePass"]).Allowed.Should().BeFalse();
        policy.EvaluateFailClosed(["notepad"]);

        // Assert
        asked.Should().BeEmpty("an engine with ReadEnvironment false ignores the reader it is given");
    }

    [Fact]
    public void AddHelmsmanEngine_ByDefault_EverySettingIsTheBuiltInDefault_WithSourceDefault()
    {
        // Every variable is set, to no avail: each option is what helmsman.exe has with no variable set
        Func<string, string?> unset = _ => null;
        using var provider = Engine(new HelmsmanEngineOptions(AuditFolder), Reader(Variables));

        provider.GetRequiredService<TakeoverOptions>().Should().BeEquivalentTo(TakeoverOptions.FromEnvironment(unset));
        provider.GetRequiredService<TakeoverOptions>().Source.Should().Be("default");
        provider.GetRequiredService<PauseHotkeyOptions>().Should().BeEquivalentTo(PauseHotkeyOptions.Default);
        provider.GetRequiredService<PauseHotkeyOptions>().Source.Should().Be("default");
        provider.GetRequiredService<InputGuardOptions>().Should().BeEquivalentTo(InputGuardOptions.Default);
        provider.GetRequiredService<InputGuardOptions>().DestructiveChordSource.Should().Be("default");
        provider.GetRequiredService<ClipboardOptions>().Should().BeEquivalentTo(ClipboardOptions.FromEnvironment(unset));
        provider.GetRequiredService<ProtocolAllowlist>().AllowedSchemes.Should().Equal(ProtocolAllowlist.BuiltInSchemes);
        provider.GetRequiredService<UiaEngineOptions>().Should().Be(UiaEngineOptions.Default);
        provider.GetRequiredService<UiaEngineOptions>().Source.Should().Be("default");
        provider.GetRequiredService<ProviderContainsOptions>().Enabled.Should().BeFalse();
        provider.GetRequiredService<ITargetPolicy>().Settings.Should().BeEquivalentTo(TargetPolicySettings.Default);
        provider.GetRequiredService<ITargetPolicy>().Settings.DenyListSource.Should().Be("default");
        provider.GetRequiredService<OldSettingNames>().Should().BeEquivalentTo(OldSettingNames.None);
        provider.GetRequiredService<IAuditLog>().Folder.Should().Be(AuditFolder);
        provider.GetRequiredService<ILayoutService>().LayoutsPath.Should().Be(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LayoutStorageOptions.AppDataFolderName, "layouts"));
    }

    [Fact]
    public void AddHelmsmanEngine_ReadEnvironment_ReadsTheVariables()
    {
        // Arrange - as helmsman.exe reads them: the new names, and an old name whose new one is not set (with a warning)
        var variables = Variables;
        variables.Remove(SettingNames.UiaEngine);
        variables[SettingNames.OldNameOf(SettingNames.UiaEngine)] = "uia2";
        using var provider = Engine(new HelmsmanEngineOptions(AuditFolder) { ReadEnvironment = true }, Reader(variables));

        // Assert
        provider.GetRequiredService<TakeoverOptions>().Mode.Should().Be(TakeoverMode.Stop);
        provider.GetRequiredService<TakeoverOptions>().Source.Should().Be(SettingNames.TakeoverDetection);
        provider.GetRequiredService<PauseHotkeyOptions>().Chord!.Text.Should().Be("Ctrl+Alt+F12");
        provider.GetRequiredService<PauseHotkeyOptions>().Source.Should().Be(SettingNames.PauseHotkey);
        provider.GetRequiredService<InputGuardOptions>().DestructiveChords.Select(c => c.Spec).Should().Equal("^{F5}");
        provider.GetRequiredService<ClipboardOptions>().AllowUserClipboard.Should().BeTrue();
        provider.GetRequiredService<ProtocolAllowlist>().ExtraSchemes.Should().Equal("vscode");
        provider.GetRequiredService<UiaEngineOptions>().Engine.Should().Be(UiaEngine.Uia2);
        provider.GetRequiredService<ProviderContainsOptions>().Enabled.Should().BeTrue();
        var policy = provider.GetRequiredService<ITargetPolicy>();
        policy.Should().BeOfType<TargetPolicy>("no list is given in code, so the policy is helmsman.exe's");
        policy.Settings.DeniedProcesses.Should().Equal("notepad");
        policy.Settings.AllowedProcesses.Should().Equal("notepad", "calc");
        policy.Settings.DenyListSource.Should().Be(SettingNames.DenyProcesses);
        provider.GetRequiredService<ILayoutService>().LayoutsPath.Should().Be(Path.Combine(_root, "variable-layouts"));
        provider.GetRequiredService<IAuditLog>().Folder.Should().Be(AuditFolder, "AuditFolder is required, so the variable never decides it");
        provider.GetRequiredService<OldSettingNames>().ReadInstead.Should().Equal(SettingNames.OldNameOf(SettingNames.UiaEngine));
    }

    [Theory]
    [InlineData(nameof(HelmsmanEngineOptions.TakeoverDetection))]
    [InlineData(nameof(HelmsmanEngineOptions.PauseHotkey))]
    [InlineData(nameof(HelmsmanEngineOptions.DestructiveChords))]
    [InlineData(nameof(HelmsmanEngineOptions.AllowUserClipboard))]
    [InlineData(nameof(HelmsmanEngineOptions.AllowedProtocols))]
    [InlineData(nameof(HelmsmanEngineOptions.UiaEngine))]
    [InlineData(nameof(HelmsmanEngineOptions.UiaProviderContains))]
    [InlineData(nameof(HelmsmanEngineOptions.DeniedProcesses))]
    [InlineData(nameof(HelmsmanEngineOptions.AllowedProcesses))]
    [InlineData(nameof(HelmsmanEngineOptions.LayoutsFolder))]
    public void AddHelmsmanEngine_ReadEnvironment_AnExplicitOptionWinsOverTheVariable(string option)
    {
        // Arrange - every setting given under its old name, so get_server_info would warn about each the engine reads, and
        // one option given in code
        var all = AllOptions();
        var options = new HelmsmanEngineOptions(AuditFolder) { ReadEnvironment = true, SettingsSource = Source };
        options = option switch
        {
            nameof(HelmsmanEngineOptions.TakeoverDetection) => options with { TakeoverDetection = all.TakeoverDetection },
            nameof(HelmsmanEngineOptions.PauseHotkey) => options with { PauseHotkey = all.PauseHotkey },
            nameof(HelmsmanEngineOptions.DestructiveChords) => options with { DestructiveChords = all.DestructiveChords },
            nameof(HelmsmanEngineOptions.AllowUserClipboard) => options with { AllowUserClipboard = all.AllowUserClipboard },
            nameof(HelmsmanEngineOptions.AllowedProtocols) => options with { AllowedProtocols = all.AllowedProtocols },
            nameof(HelmsmanEngineOptions.UiaEngine) => options with { UiaEngine = all.UiaEngine },
            nameof(HelmsmanEngineOptions.UiaProviderContains) => options with { UiaProviderContains = all.UiaProviderContains },
            nameof(HelmsmanEngineOptions.DeniedProcesses) => options with { DeniedProcesses = all.DeniedProcesses },
            nameof(HelmsmanEngineOptions.AllowedProcesses) => options with { AllowedProcesses = all.AllowedProcesses },
            _ => options with { LayoutsFolder = all.LayoutsFolder },
        };
        var setting = option switch
        {
            nameof(HelmsmanEngineOptions.TakeoverDetection) => SettingNames.TakeoverDetection,
            nameof(HelmsmanEngineOptions.PauseHotkey) => SettingNames.PauseHotkey,
            nameof(HelmsmanEngineOptions.DestructiveChords) => SettingNames.DestructiveChords,
            nameof(HelmsmanEngineOptions.AllowUserClipboard) => SettingNames.AllowUserClipboard,
            nameof(HelmsmanEngineOptions.AllowedProtocols) => SettingNames.AllowedProtocols,
            nameof(HelmsmanEngineOptions.UiaEngine) => SettingNames.UiaEngine,
            nameof(HelmsmanEngineOptions.UiaProviderContains) => SettingNames.UiaProviderContains,
            nameof(HelmsmanEngineOptions.DeniedProcesses) => SettingNames.DenyProcesses,
            nameof(HelmsmanEngineOptions.AllowedProcesses) => SettingNames.AllowProcesses,
            _ => SettingNames.LayoutsPath,
        };

        // Act
        using var provider = Engine(options, Reader(OldVariables));

        // Assert - the option is in force, another setting is still the variable's, and only the old names read are warned
        // about: not the option's, not the audit folder's (always given), and not the toolsets' (no selection read them)
        AssertInForce(provider, option);
        provider.GetRequiredService<ClipboardOptions>().AllowUserClipboard.Should().Be(option != nameof(HelmsmanEngineOptions.AllowUserClipboard));
        var notRead = new[] { setting, SettingNames.AuditPath, SettingNames.Toolsets, SettingNames.ExcludeTools, SettingNames.ReadOnly };
        provider.GetRequiredService<OldSettingNames>().ReadInstead.Should().BeEquivalentTo(
            SettingNames.All.Except(notRead).Select(SettingNames.OldNameOf));
    }

    [Theory]
    [InlineData("the same reader", true)]
    [InlineData("another reader", false)]
    [InlineData("For", false)]
    [InlineData("none", false)]
    public void AddHelmsmanEngine_ReadEnvironment_WarnsAboutTheOldToolsetNames_OnlyWhenTheSelectionReadThem(string selection, bool warns)
    {
        // The engine never reads the toolset variables; ToolsetSelection.FromEnvironment does, through the reader it is given.
        // Only a selection read through the engine's own environment makes WAM_TOOLSETS a name that was read
        var environment = Reader(OldVariables);
        using var provider = Engine(new HelmsmanEngineOptions(AuditFolder) { ReadEnvironment = true }, environment, services =>
        {
            ToolsetSelection? served = selection switch
            {
                "the same reader" => ToolsetSelection.FromEnvironment(environment, Toolsets.Server),
                "another reader" => ToolsetSelection.FromEnvironment(Reader(OldVariables), Toolsets.Server),
                "For" => ToolsetSelection.For(),
                _ => null,
            };
            if (served != null)
            {
                services.AddMcpServer().AddHelmsmanTools(served);
            }
        });

        var old = provider.GetRequiredService<OldSettingNames>();

        var toolsetNames = new[] { SettingNames.Toolsets, SettingNames.ExcludeTools, SettingNames.ReadOnly }.Select(SettingNames.OldNameOf);
        if (warns)
        {
            old.ReadInstead.Should().Contain(toolsetNames);
        }
        else
        {
            old.ReadInstead.Should().NotContain(toolsetNames).And.Contain(SettingNames.OldNameOf(SettingNames.DenyProcesses));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddHelmsmanEngine_EachOption_IsInForce_WithTheSettingsSource(bool readEnvironment)
    {
        using var provider = Engine(AllOptions(readEnvironment), Reader(Variables));

        foreach (var option in new[]
                 {
                     nameof(HelmsmanEngineOptions.TakeoverDetection), nameof(HelmsmanEngineOptions.PauseHotkey),
                     nameof(HelmsmanEngineOptions.DestructiveChords), nameof(HelmsmanEngineOptions.AllowUserClipboard),
                     nameof(HelmsmanEngineOptions.AllowedProtocols), nameof(HelmsmanEngineOptions.UiaEngine),
                     nameof(HelmsmanEngineOptions.UiaProviderContains), nameof(HelmsmanEngineOptions.DeniedProcesses),
                     nameof(HelmsmanEngineOptions.AllowedProcesses), nameof(HelmsmanEngineOptions.LayoutsFolder),
                 })
        {
            AssertInForce(provider, option);
        }

        // Every setting is given, so no variable decides one and no old name is warned about
        provider.GetRequiredService<OldSettingNames>().Should().BeEquivalentTo(OldSettingNames.None);
        provider.GetRequiredService<IAuditLog>().Folder.Should().Be(AuditFolder);
    }

    /// <summary>The value <see cref="AllOptions"/> gives <paramref name="option"/> is in force, with <see cref="Source"/>.</summary>
    private void AssertInForce(ServiceProvider provider, string option)
    {
        switch (option)
        {
            case nameof(HelmsmanEngineOptions.TakeoverDetection):
                provider.GetRequiredService<TakeoverOptions>().Should().BeEquivalentTo(TakeoverOptions.For(TakeoverMode.Warn, Source));
                provider.GetRequiredService<ITakeoverMonitor>().Status.Source.Should().Be(Source);
                break;
            case nameof(HelmsmanEngineOptions.PauseHotkey):
                provider.GetRequiredService<PauseHotkeyOptions>().Chord!.Text.Should().Be("Ctrl+Alt+F11");
                provider.GetRequiredService<PauseHotkeyOptions>().Source.Should().Be(Source);
                provider.GetRequiredService<IPauseHotkey>().Status.Source.Should().Be(Source, "get_control_status reports it");
                break;
            case nameof(HelmsmanEngineOptions.DestructiveChords):
                provider.GetRequiredService<InputGuardOptions>().DestructiveChords.Select(c => c.Spec).Should().Equal("^q", "%{F4}");
                provider.GetRequiredService<InputGuardOptions>().DestructiveChordSource.Should().Be(Source);
                provider.GetRequiredService<IInputSafetyInfo>().Read().DestructiveChordSource.Should().Be(Source);
                break;
            case nameof(HelmsmanEngineOptions.AllowUserClipboard):
                provider.GetRequiredService<ClipboardOptions>().AllowUserClipboard.Should().BeFalse();
                break;
            case nameof(HelmsmanEngineOptions.AllowedProtocols):
                provider.GetRequiredService<ProtocolAllowlist>().ExtraSchemes.Should().Equal("zoommtg");
                provider.GetRequiredService<IInputValidationService>().ValidateExecutable("zoommtg://join").IsValid.Should().BeTrue();
                provider.GetRequiredService<IInputValidationService>().ValidateExecutable("vscode://file/x").IsValid.Should().BeFalse();
                break;
            case nameof(HelmsmanEngineOptions.UiaEngine):
                provider.GetRequiredService<UiaEngineOptions>().Should().Be(new UiaEngineOptions(UiaEngine.Uia3, Source));
                break;
            case nameof(HelmsmanEngineOptions.UiaProviderContains):
                provider.GetRequiredService<ProviderContainsOptions>().Enabled.Should().BeFalse();
                break;
            case nameof(HelmsmanEngineOptions.DeniedProcesses):
                var denying = provider.GetRequiredService<ITargetPolicy>();
                denying.Settings.DeniedProcesses.Should().Equal("KeePass", "mspaint.exe");
                denying.Settings.DenyListSource.Should().Be(Source);
                denying.Evaluate(["mspaint"]).Reason.Should().Be($"'mspaint' is on the deny list ({Source})");
                provider.GetRequiredService<IInputSafetyInfo>().Read().Policy.DenyListSource.Should().Be(Source);
                break;
            case nameof(HelmsmanEngineOptions.AllowedProcesses):
                var allowing = provider.GetRequiredService<ITargetPolicy>();
                allowing.Settings.AllowedProcesses.Should().Equal("mspaint", "calc");
                allowing.Evaluate(["calc"]).Allowed.Should().BeTrue();
                allowing.Evaluate(["wordpad"]).Allowed.Should().BeFalse();
                break;
            case nameof(HelmsmanEngineOptions.LayoutsFolder):
                provider.GetRequiredService<ILayoutService>().LayoutsPath.Should().Be(LayoutsFolder);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(option), option, null);
        }
    }

    [Fact]
    public void AddHelmsmanEngine_DeniedProcesses_AreReadAtEveryCheck()
    {
        // Arrange - the app's list, which its user edits while the engine runs
        IReadOnlyList<string> denied = ["KeePass"];
        var calls = 0;
        using var provider = Engine(new HelmsmanEngineOptions(AuditFolder)
        {
            SettingsSource = Source,
            DeniedProcesses = () =>
            {
                Interlocked.Increment(ref calls);
                return denied;
            },
        }, null);
        var policy = provider.GetRequiredService<ITargetPolicy>();
        calls.Should().Be(0, "the list is read at a check, not when the engine is registered or the policy created");

        // Act & Assert
        policy.Evaluate(["notepad"]).Allowed.Should().BeTrue();
        denied = ["KeePass", "notepad"];
        policy.Evaluate(["notepad"]).Allowed.Should().BeFalse();
        policy.Settings.DenyListSource.Should().Be(Source);
        denied = [];
        policy.Evaluate(["KeePass"]).Allowed.Should().BeTrue("an empty list taken as given is no deny list");
        policy.DeniesAnything().Should().BeFalse();
        denied = ["notepad", " "];
        policy.Evaluate(["notepad"]).Allowed.Should().BeTrue("a list with a blank name is not used: the last one stays");
        calls.Should().BeGreaterThanOrEqualTo(5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddHelmsmanEngine_DeniedProcessesThatFail_KeepTheAllowList_AndTheDefaultDenyList(bool allowListFromTheVariable)
    {
        // Arrange - the app's deny list is not loaded yet at start (its settings object is still null), and the allow list is
        // the app's or, with ReadEnvironment, HELMSMAN_ALLOW_PROCESSES
        IReadOnlyList<string>? blocked = null;
        var options = new HelmsmanEngineOptions(AuditFolder)
        {
            SettingsSource = Source,
            DeniedProcesses = () => blocked ?? throw new InvalidOperationException("The app's settings are not loaded yet"),
        };
        options = allowListFromTheVariable
            ? options with { ReadEnvironment = true }
            : options with { AllowedProcesses = ["notepad", "KeePass"] };
        var variables = new Dictionary<string, string> { [SettingNames.AllowProcesses] = "notepad, KeePass" };
        using var provider = Engine(options, Reader(variables));
        var policy = provider.GetRequiredService<ITargetPolicy>();

        // Act & Assert - before the first list: the allow list holds, and so does the default deny list
        policy.Evaluate(["cmd"]).Allowed.Should().BeFalse("cmd is not on the allow list, whatever the deny list does");
        policy.Evaluate(["notepad"]).Allowed.Should().BeTrue();
        policy.Evaluate(["KeePass"]).Allowed.Should().BeFalse("the default deny list holds until the app's list can be read");
        policy.Settings.AllowedProcesses.Should().Equal("notepad", "KeePass");

        // The app's list once it loads, then a failure: the last list and the allow list stay
        blocked = ["notepad"];
        policy.Evaluate(["notepad"]).Allowed.Should().BeFalse();
        policy.Evaluate(["KeePass"]).Allowed.Should().BeTrue("the app's list replaced the default one");
        blocked = null;
        policy.Evaluate(["cmd"]).Allowed.Should().BeFalse("a later failure keeps the allow list too");
        policy.Evaluate(["notepad"]).Allowed.Should().BeFalse("and the last deny list read");
        policy.Settings.DenyListSource.Should().Be(Source);
    }

    [Fact]
    public void AddHelmsmanEngine_ARegistrationAddedAfterwards_StillWins()
    {
        // The embedder of 4.3.0 registers its own policy and takeover options after the call; the engine's options must not
        // put theirs back in front
        var policy = new TargetPolicy(new TargetPolicySettings(["calc"], null, "embedder"), Permissive.Windows);
        var takeover = TakeoverOptions.For(TakeoverMode.Stop, "embedder");
        using var provider = Engine(AllOptions(), null, services =>
        {
            services.AddSingleton<ITargetPolicy>(policy);
            services.AddSingleton(takeover);
        });

        provider.GetRequiredService<ITargetPolicy>().Should().BeSameAs(policy);
        provider.GetRequiredService<IInputSafetyInfo>().Read().Policy.DenyListSource.Should().Be("embedder");
        provider.GetRequiredService<TakeoverOptions>().Should().BeSameAs(takeover);
        provider.GetRequiredService<ITakeoverMonitor>().Status.Source.Should().Be("embedder");
    }

    public static TheoryData<string, Func<HelmsmanEngineOptions, HelmsmanEngineOptions>> InvalidOptions => new()
    {
        { "'^a{DELETE}'", options => options with { DestructiveChords = ["^w", "^a{DELETE}"] } },
        { "'javascript'", options => options with { AllowedProtocols = ["vscode", "javascript"] } },
        { "'not a scheme'", options => options with { AllowedProtocols = ["not a scheme"] } },
        { "AllowedProcesses", options => options with { AllowedProcesses = ["notepad", " "] } },
        { "SettingsSource", options => options with { SettingsSource = " " } },
        { "SettingsSource 'default'", options => options with { SettingsSource = "default" } },
        { "SettingsSource 'Default'", options => options with { SettingsSource = "Default" } },
        { "SettingsSource 'HELMSMAN_DENY_PROCESSES'", options => options with { SettingsSource = "HELMSMAN_DENY_PROCESSES" } },
        { "SettingsSource 'WAM_DENY_PROCESSES'", options => options with { SettingsSource = "WAM_DENY_PROCESSES" } },
        { "42", options => options with { TakeoverDetection = (TakeoverMode)42 } },
        { "42", options => options with { UiaEngine = (UiaEngine)42 } },
    };

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public void AddHelmsmanEngine_AnInvalidChordOrScheme_Throws(string named, Func<HelmsmanEngineOptions, HelmsmanEngineOptions> invalid)
    {
        // Code that configures the engine fails at once, before anything is registered
        var services = new ServiceCollection();

        var act = () => services.AddHelmsmanEngine(invalid(new HelmsmanEngineOptions(AuditFolder)));

        act.Should().Throw<ArgumentException>().WithMessage($"*{named}*");
        services.Should().BeEmpty();
        FluentActions.Invoking(() => PauseHotkeyOptions.ForChord("F12")).Should().Throw<ArgumentException>("the pause hotkey is checked where it is built");
    }

    [Theory]
    [MemberData(nameof(WithAndWithoutOptions))]
    public void AddHelmsmanEngine_RegistersEachOptionTypeOnce(bool allOptions)
    {
        var engine = new ServiceCollection().AddHelmsmanEngine(allOptions ? AllOptions(readEnvironment: true) : new HelmsmanEngineOptions(AuditFolder));
        var server = new ServiceCollection().AddHelmsmanServices();

        foreach (var type in SettingServices)
        {
            engine.Count(d => d.ServiceType == type).Should().Be(1, "{0} is registered once", type.Name);
        }

        // Every other service as often as helmsman.exe registers it
        engine.GroupBy(d => d.ServiceType).Select(g => (g.Key, g.Count())).Should()
            .BeEquivalentTo(server.GroupBy(d => d.ServiceType).Select(g => (g.Key, g.Count())));
    }

    [Fact]
    public void AddHelmsmanEngine_OldSettingNames_AreNoneWithoutTheEnvironment()
    {
        // Every setting under its old name, and the new names too: an engine that reads no variable warns about none
        var variables = new Dictionary<string, string>(Variables.Concat(OldVariables));
        using var provider = Engine(new HelmsmanEngineOptions(AuditFolder), Reader(variables));

        provider.GetRequiredService<OldSettingNames>().ReadInstead.Should().BeEmpty();
        provider.GetRequiredService<OldSettingNames>().Ignored.Should().BeEmpty();
        provider.GetRequiredService<OldSettingNames>().Warnings.Should().BeEmpty();
    }

    #endregion
}
