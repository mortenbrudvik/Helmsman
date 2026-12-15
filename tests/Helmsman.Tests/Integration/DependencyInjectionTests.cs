using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Helmsman.Infrastructure;
using Helmsman.Tools;

namespace Helmsman.Tests.Integration;

/// <summary>
/// Integration tests for DI container configuration.
/// Tests T7.3 of the backlog.
///
/// The container is built with the same registration methods Program.cs uses
/// (<see cref="ServiceRegistration"/>), so these tests cover what the server really registers.
/// Only the layout storage differs: a temp folder instead of %LOCALAPPDATA%. Resolving services
/// only constructs them; no test here sends input, starts processes or changes windows.
/// </summary>
/// <remarks>
/// In the <see cref="RealUiAutomationCollection"/>: the container hands out the production UI Automation adapters (IUiaTree,
/// IUIAutomationWrapper, and every read service built over them), which start the real client on their first read. These tests
/// only construct them, but a class that holds them runs where a first call cannot race another class's first call.
/// </remarks>
[Collection(RealUiAutomationCollection.Name)]
public class DependencyInjectionTests : IDisposable
{
    private readonly ServiceProvider _serviceProvider;
    private readonly string _testLayoutPath;

    public DependencyInjectionTests()
    {
        _testLayoutPath = Path.Combine(
            Path.GetTempPath(),
            $"DITests_{Guid.NewGuid()}");

        _serviceProvider = BuildServerServices().BuildServiceProvider();
    }

    /// <summary>
    /// The registrations of Program.cs, without the stdio transport and with layouts and the audit log in a temp folder.
    /// </summary>
    private ServiceCollection BuildServerServices()
    {
        var services = new ServiceCollection();
        // The host (Host.CreateApplicationBuilder in Program.cs) registers logging, so the tools' optional loggers resolve
        services.AddLogging();
        services.AddHelmsmanServices(
            () => LayoutStorageOptions.ForPath(_testLayoutPath),
            () => AuditLogOptions.ForFolder(Path.Combine(_testLayoutPath, "audit")));
        services.AddMcpServer().AddHelmsmanTools();
        return services;
    }

    public void Dispose()
    {
        _serviceProvider.Dispose();
        if (Directory.Exists(_testLayoutPath))
        {
            Directory.Delete(_testLayoutPath, recursive: true);
        }
    }

    #region T7.3.1: All Services Resolve Successfully

    [Fact]
    public void ServiceProvider_AllServicesResolve_Successfully()
    {
        // Act & Assert - All services should resolve without exception
        var nativeWrapper = _serviceProvider.GetService<INativeWindowWrapper>();
        var uiAutomationWrapper = _serviceProvider.GetService<IUIAutomationWrapper>();
        var windowService = _serviceProvider.GetService<IWindowService>();
        var monitorService = _serviceProvider.GetService<IMonitorService>();
        var processService = _serviceProvider.GetService<IProcessService>();
        var layoutService = _serviceProvider.GetService<ILayoutService>();
        var inputValidationService = _serviceProvider.GetService<IInputValidationService>();
        var browserReadingService = _serviceProvider.GetService<IBrowserReadingService>();

        nativeWrapper.Should().NotBeNull();
        uiAutomationWrapper.Should().NotBeNull();
        windowService.Should().NotBeNull();
        monitorService.Should().NotBeNull();
        processService.Should().NotBeNull();
        layoutService.Should().NotBeNull();
        inputValidationService.Should().NotBeNull();
        browserReadingService.Should().NotBeNull();
    }

    [Fact]
    public void ThePopupService_IsASingleton_AndTheElementSearchUsesIt()
    {
        // Resolving constructs them only: nothing is enumerated and no UI Automation client starts (roadmap M3.5)
        var popups = _serviceProvider.GetRequiredService<IPopupService>();
        var search = _serviceProvider.GetRequiredService<IElementSearchService>();

        popups.Should().BeOfType<PopupService>().And.BeSameAs(_serviceProvider.GetRequiredService<IPopupService>());
        typeof(ElementSearchService).GetField("_popups", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(search)
            .Should().BeSameAs(popups, "find_ui_elements' popup and desktop scopes need it");
    }

    [Fact]
    public void TheWindowListingsFocusAndCapture_GetTheVirtualDesktopManager()
    {
        // isOnOtherDesktop and the Cloaked messages that name another virtual desktop (roadmap M7.3). Built without it,
        // the field would silently be left out and the messages would name every cause
        var desktops = _serviceProvider.GetRequiredService<INativeVirtualDesktopWrapper>();
        static object? Field(object service, string name) =>
            service.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service);

        Field(_serviceProvider.GetRequiredService<WindowFinderTools>(), "_virtualDesktops").Should().BeSameAs(desktops);
        Field(_serviceProvider.GetRequiredService<IForegroundService>(), "_virtualDesktops").Should().BeSameAs(desktops);
        Field(_serviceProvider.GetRequiredService<IScreenshotService>(), "_virtualDesktops").Should().BeSameAs(desktops);
    }

    [Fact]
    public void TheCaptures_AndTheInputAndElementActionServices_ShareOneCaptureFreshnessStore()
    {
        // CaptureUnchangedAfterInput: built without it, a service would silently leave the warning out or never tell it of input
        var freshness = _serviceProvider.GetRequiredService<ICaptureFreshness>();
        static object? Field(object service, string name) =>
            service.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service);

        freshness.Should().BeOfType<CaptureFreshness>();
        Field(_serviceProvider.GetRequiredService<IScreenshotService>(), "_freshness").Should().BeSameAs(freshness);
        Field(_serviceProvider.GetRequiredService<IInputSimulationService>(), "_captureFreshness").Should().BeSameAs(freshness);
        Field(_serviceProvider.GetRequiredService<IElementActionService>(), "_captureFreshness").Should().BeSameAs(freshness);
    }

    [Fact]
    public void TheTakeoverMonitor_UsesTheModeTheServerReads()
    {
        // Takeover detection (roadmap M7.4): type_text, drag, run_steps and get_control_status take the monitor as a required
        // collaborator, so it is enough that the one the container holds runs in the mode the server reads
        var monitor = _serviceProvider.GetRequiredService<ITakeoverMonitor>();

        // The mode the user set (HELMSMAN_TAKEOVER_DETECTION), whatever it is on the machine that runs the tests; off when unset
        // is TakeoverOptions' own rule (UserTakeoverMonitorTests.Options_ReadTheMode_FromTheEnvironment)
        monitor.Mode.Should().Be(TakeoverOptions.FromEnvironment().Mode, "the monitor uses the mode the server reads from its environment");
        _serviceProvider.GetRequiredService<TakeoverOptions>().Mode.Should().Be(monitor.Mode);
    }

    [Fact]
    public void RunSteps_GetsTheKeyboardLayoutQueries()
    {
        // A step's keys are read on the layout of the window they go to (the backlog, RF.F11): built without the queries, the
        // runner would read them on the invariant layout only, where ctrl+ц is no Ctrl+W
        static object? Field(object service, string name) =>
            service.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service);

        var runner = Field(_serviceProvider.GetRequiredService<StepSequenceTools>(), "_runner")!;
        Field(runner, "_keyboardLayout").Should().BeSameAs(_serviceProvider.GetRequiredService<INativeKeyboardLayoutWrapper>());
    }

    [Fact]
    public void TheDialogAndMenuPathServices_ActOnlyThroughTheOneElementActionService_AndTheirToolsResolve()
    {
        // respond_to_dialog, file_dialog and menu_path (roadmap M3.5, M3.14) press, set and expand through element_action's
        // service, so its guards apply; resolving starts no UI Automation client
        var actions = _serviceProvider.GetRequiredService<IElementActionService>();
        var dialogs = _serviceProvider.GetRequiredService<IDialogService>();
        var fileDialogs = _serviceProvider.GetRequiredService<IFileDialogService>();
        var menuPaths = _serviceProvider.GetRequiredService<IMenuPathService>();

        foreach (var service in new object[] { dialogs, fileDialogs, menuPaths })
        {
            service.GetType().GetField("_actions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)
                .Should().BeSameAs(actions, "{0} acts only through element_action's service", service.GetType().Name);
        }

        typeof(FileDialogService).GetField("_dialogs", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(fileDialogs)
            .Should().BeSameAs(dialogs, "the replace prompt is answered as respond_to_dialog answers it");
        _serviceProvider.GetRequiredService<Helmsman.Tools.DialogTools>().Should().NotBeNull();
        var tools = _serviceProvider.GetRequiredService<Helmsman.Tools.ElementActionTools>();
        typeof(Helmsman.Tools.ElementActionTools).GetField("_menuPaths", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(tools).Should().BeSameAs(menuPaths, "element_action's menu_path needs it");
    }

    [Fact]
    public void TheElementReads_AreASingleton_AndTheirToolsResolve()
    {
        // read_element_text and read_table (roadmap M3.9); resolving starts no UI Automation client
        var reads = _serviceProvider.GetRequiredService<IElementReadService>();

        reads.Should().BeOfType<ElementReadService>().And.BeSameAs(_serviceProvider.GetRequiredService<IElementReadService>());
        _serviceProvider.GetRequiredService<Helmsman.Tools.ElementReadTools>().Should().NotBeNull();
    }

    [Fact]
    public void TheElementRegistryAndSearch_AreSingletons_BuiltWithTheProductionConstructor()
    {
        // Resolving constructs them only: neither UI Automation engine starts a client before its first read
        var registry = _serviceProvider.GetRequiredService<IElementRegistry>();
        var search = _serviceProvider.GetRequiredService<IElementSearchService>();

        registry.Should().BeOfType<ElementRegistry>().And.BeSameAs(_serviceProvider.GetRequiredService<IElementRegistry>());
        search.Should().BeOfType<ElementSearchService>().And.BeSameAs(_serviceProvider.GetRequiredService<IElementSearchService>());
        registry.Count.Should().Be(0);

        // The production constructor numbers windows from a random start in eight million (the test-only one takes it); both
        // take HELMSMAN_UIA_PROVIDER_CONTAINS (roadmap M3.F12), which the container holds as read from the environment
        var production = typeof(ElementRegistry).GetConstructors()
            .Single(c => c.GetParameters().Length == 4);
        production.GetParameters().Select(p => p.ParameterType).Should()
            .Equal(typeof(IUiaTree), typeof(IUiaWorker), typeof(INativeWindowWrapper), typeof(ProviderContainsOptions));
        _serviceProvider.GetRequiredService<ProviderContainsOptions>().Should().Be(ProviderContainsOptions.FromEnvironment());
    }

    [Fact]
    public void TheElementWait_IsASingleton()
    {
        // wait_for_element (roadmap M3.8); resolving it starts no UI Automation client
        var wait = _serviceProvider.GetRequiredService<IElementWaitService>();

        wait.Should().BeOfType<ElementWaitService>().And.BeSameAs(_serviceProvider.GetRequiredService<IElementWaitService>());
    }

    [Fact]
    public void TheElementWait_WakesOnTheServersUiAutomationEvents()
    {
        // Roadmap M3.F22: one element event source, over the server's UI Automation tree; resolving it registers nothing
        var wait = _serviceProvider.GetRequiredService<IElementWaitService>();
        var events = _serviceProvider.GetRequiredService<IElementEventSource>();

        events.Should().BeOfType<ElementEventSource>();
        typeof(ElementEventSource).GetField("_tree", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(events)
            .Should().BeSameAs(_serviceProvider.GetRequiredService<IUiaTree>());
        typeof(ElementWaitService).GetField("_events", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(wait)
            .Should().BeSameAs(events);
    }

    [Fact]
    public void TheWindowEventJournal_ListensToTheServersWindowEvents_AndGetWindowEventsReadsIt()
    {
        // Roadmap M7.2: one journal over the same window events the waits use; resolving it records nothing yet
        var journal = _serviceProvider.GetRequiredService<IWindowEventJournal>();
        static object? Field(object service, string name) =>
            service.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service);

        journal.Should().BeOfType<WindowEventJournal>().Which.IsRecording.Should().BeFalse();
        Field(journal, "_source").Should().BeSameAs(_serviceProvider.GetRequiredService<IWindowEventSource>());
        Field(_serviceProvider.GetRequiredService<WindowFinderTools>(), "_journal").Should().BeSameAs(journal);
    }

    [Fact]
    public void WindowCaptures_GetWindowsGraphicsCapture()
    {
        // Roadmap M7.1: built without it, a window that prints black or does not answer would silently fall back to the screen
        var graphics = _serviceProvider.GetRequiredService<IGraphicsCaptureWrapper>();
        graphics.Should().BeOfType<NativeGraphicsCaptureWrapper>();
        typeof(ScreenshotService).GetField("_graphicsCapture", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(_serviceProvider.GetRequiredService<IScreenshotService>()).Should().BeSameAs(graphics);
    }

    [Fact]
    public void TheWindowWait_WakesOnTheServersWindowEvents()
    {
        // Roadmap M3.F22: one window event source, over the native hooks; resolving it installs no hook (the first wait
        // that sleeps does)
        var wait = _serviceProvider.GetRequiredService<IWindowWaitService>();
        var events = _serviceProvider.GetRequiredService<IWindowEventSource>();

        events.Should().BeOfType<WindowEventSource>();
        _serviceProvider.GetRequiredService<INativeWinEventWrapper>().Should().BeOfType<NativeWinEventWrapper>();
        typeof(WindowWaitService).GetField("_events", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(wait)
            .Should().BeSameAs(events);
    }

    #endregion

    #region T7.3.2: INativeWindowWrapper Singleton

    [Fact]
    public void INativeWindowWrapper_Singleton_SameInstance()
    {
        // Act
        var instance1 = _serviceProvider.GetRequiredService<INativeWindowWrapper>();
        var instance2 = _serviceProvider.GetRequiredService<INativeWindowWrapper>();

        // Assert
        instance1.Should().BeSameAs(instance2);
    }

    #endregion

    #region T7.3.3: IWindowService Singleton

    [Fact]
    public void IWindowService_Singleton_SameInstance()
    {
        // Act
        var instance1 = _serviceProvider.GetRequiredService<IWindowService>();
        var instance2 = _serviceProvider.GetRequiredService<IWindowService>();

        // Assert
        instance1.Should().BeSameAs(instance2);
    }

    #endregion

    #region T7.3.3: IMonitorService Singleton

    [Fact]
    public void IMonitorService_Singleton_SameInstance()
    {
        // Act
        var instance1 = _serviceProvider.GetRequiredService<IMonitorService>();
        var instance2 = _serviceProvider.GetRequiredService<IMonitorService>();

        // Assert
        instance1.Should().BeSameAs(instance2);
    }

    #endregion

    #region T7.3.4: IProcessService Singleton

    [Fact]
    public void IProcessService_Singleton_SameInstance()
    {
        // Act
        var instance1 = _serviceProvider.GetRequiredService<IProcessService>();
        var instance2 = _serviceProvider.GetRequiredService<IProcessService>();

        // Assert
        instance1.Should().BeSameAs(instance2);
    }

    #endregion

    #region T7.3.5: ILayoutService Singleton

    [Fact]
    public void ILayoutService_Singleton_SameInstance()
    {
        // Act
        var instance1 = _serviceProvider.GetRequiredService<ILayoutService>();
        var instance2 = _serviceProvider.GetRequiredService<ILayoutService>();

        // Assert
        instance1.Should().BeSameAs(instance2);
    }

    #endregion

    #region T7.3.6: IInputValidationService Singleton

    [Fact]
    public void IInputValidationService_Singleton_SameInstance()
    {
        // Act
        var instance1 = _serviceProvider.GetRequiredService<IInputValidationService>();
        var instance2 = _serviceProvider.GetRequiredService<IInputValidationService>();

        // Assert
        instance1.Should().BeSameAs(instance2);
    }

    #endregion

    #region T7.3.7: LayoutService Factory Receives Correct Dependencies

    [Fact]
    public void LayoutService_Factory_ReceivesCorrectDependencies()
    {
        // Act
        var layoutService = _serviceProvider.GetRequiredService<ILayoutService>();

        // Assert - LayoutService should be properly constructed
        // We verify it works by testing that it can perform operations
        layoutService.Should().BeOfType<LayoutService>();
        layoutService.GetAllPresets().Should().NotBeNull();
    }

    #endregion

    #region T7.3.8: Service Provider Build No Circular Dependencies

    [Fact]
    public void ServiceProvider_Build_NoCircularDependencies()
    {
        // Act & Assert - Building the service provider should not throw
        // The constructor already built it, so this verifies no exceptions were thrown
        // Additionally, resolve all services to verify complete graph is valid

        Action act = () =>
        {
            // Resolve all services to build complete dependency graph
            _serviceProvider.GetRequiredService<IWindowService>();
            _serviceProvider.GetRequiredService<IMonitorService>();
            _serviceProvider.GetRequiredService<IProcessService>();
            _serviceProvider.GetRequiredService<ILayoutService>();
            _serviceProvider.GetRequiredService<IInputValidationService>();
            _serviceProvider.GetRequiredService<IUIAutomationWrapper>();
            _serviceProvider.GetRequiredService<IBrowserReadingService>();

            // Also resolve tools (which depend on services)
            _serviceProvider.GetRequiredService<WindowFinderTools>();
            _serviceProvider.GetRequiredService<WindowManagerTools>();
            _serviceProvider.GetRequiredService<MonitorInfoTools>();
            _serviceProvider.GetRequiredService<AppLauncherTools>();
            _serviceProvider.GetRequiredService<LayoutPresetTools>();
            _serviceProvider.GetRequiredService<BrowserReadingTools>();
        };

        act.Should().NotThrow();
    }

    #endregion

    #region Additional: Tools Resolve with Correct Service Dependencies

    public static TheoryData<Type> ToolClasses()
    {
        var data = new TheoryData<Type>();
        foreach (var type in typeof(ServiceRegistration).Assembly.GetTypes()
                     .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() != null)
                     .OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            data.Add(type);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ToolClasses))]
    public void EveryToolClass_AsTheSdkCreatesItForACall_GetsEveryServiceItsConstructorTakes(Type toolType)
    {
        // The SDK creates a tool class for every call from the request's services (ToolJson.CreateTarget, through
        // ActivatorUtilities), and leaves an optional parameter at its default when the container has no such service. So a
        // tool that takes an optional service the server never registers (its input session, and with it the pause; its
        // target policy; its audit) would silently run without it. Every service parameter of the widest constructor must
        // therefore resolve from the server's container; only values such as timeouts are left to their defaults
        var widest = toolType.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        var missing = widest.GetParameters()
            .Where(p => IsService(p.ParameterType) && _serviceProvider.GetService(p.ParameterType) == null)
            .Select(p => $"{p.ParameterType.Name} {p.Name}")
            .ToList();

        missing.Should().BeEmpty("{0} is created for every call with the server's services", toolType.Name);
        ActivatorUtilities.CreateInstance(_serviceProvider, toolType).Should().BeOfType(toolType);
    }

    /// <summary>A parameter the container is expected to fill: an interface or a class, not a value, a string or a delegate.</summary>
    private static bool IsService(Type type) =>
        !type.IsValueType && type != typeof(string) && !typeof(Delegate).IsAssignableFrom(type);

    #endregion

    #region Program.cs Wiring

    [Fact]
    public void AddHelmsmanServices_EveryRegistrationIsASingletonThatResolves()
    {
        // Arrange - only the server's own registrations, not the MCP SDK's
        var registrations = new ServiceCollection()
            .AddHelmsmanServices(() => LayoutStorageOptions.ForPath(_testLayoutPath))
            .ToList();

        // Act & Assert
        registrations.Should().NotBeEmpty();
        foreach (var registration in registrations)
        {
            registration.Lifetime.Should().Be(ServiceLifetime.Singleton, "{0} is registered as a singleton", registration.ServiceType.Name);
            _serviceProvider.GetService(registration.ServiceType).Should().NotBeNull(
                "{0} must resolve from the server's container", registration.ServiceType.Name);
        }
    }

    [Theory]
    [InlineData(typeof(INativeInputWrapper))]
    [InlineData(typeof(IScreenCaptureWrapper))]
    [InlineData(typeof(IScreenshotService))]
    [InlineData(typeof(IUIElementService))]
    [InlineData(typeof(IInputSimulationService))]
    [InlineData(typeof(ICdpService))]
    [InlineData(typeof(ICdpTransport))]
    [InlineData(typeof(ITcpPortOwnerResolver))]
    [InlineData(typeof(IDebugBrowserReadiness))]
    public void AddHelmsmanServices_RegistersService(Type serviceType)
    {
        _serviceProvider.GetService(serviceType).Should().NotBeNull();
    }

    [Fact]
    public async Task CdpService_ReachesTheBrowserThroughTheRegisteredTransport()
    {
        // Arrange - the server's registrations with the transport replaced, so nothing reaches the network
        var transport = new RecordingCdpTransport();
        var services = BuildServerServices();
        services.AddSingleton<ICdpTransport>(transport);
        using var provider = services.BuildServiceProvider();

        // Act
        var result = await provider.GetRequiredService<ICdpService>().GetPageTargetsAsync(9222, TimeSpan.FromSeconds(1));

        // Assert
        result.ErrorCode.Should().Be(BrowserErrorCode.CdpUnavailable);
        transport.Paths.Should().Equal("/json/list");
    }

    [Fact]
    public async Task LaunchBrowserWithDebug_ChecksReadiness_ThroughTheRegisteredCdpService()
    {
        // Arrange - the server's registrations with the transport and the port owner replaced, so nothing reaches the
        // network or reads the real TCP table
        var transport = new RecordingCdpTransport();
        var services = BuildServerServices();
        services.AddSingleton<ICdpTransport>(transport);
        services.AddSingleton<ITcpPortOwnerResolver>(new FakePortOwnerResolver(null));
        using var provider = services.BuildServiceProvider();
        var debugBrowsers = provider.GetRequiredService<IDebugBrowserLauncher>();
        var readiness = typeof(DebugBrowserLauncher).GetField("_debugBrowserReadiness", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(debugBrowsers);

        // Act
        var answer = await ((IDebugBrowserReadiness)readiness!).WaitUntilReadyAsync(
            new DebugBrowserEndpoint("chrome", 4321, 13538, Path.GetTempPath()), TimeSpan.FromMilliseconds(100), CancellationToken.None);

        // Assert
        readiness.Should().BeSameAs(provider.GetRequiredService<IDebugBrowserReadiness>()).And.BeOfType<DebugBrowserReadinessProbe>();
        answer.Ready.Should().BeFalse();
        transport.Paths.Should().NotBeEmpty().And.OnlyContain(path => path == "/json/version");
    }

    [Fact]
    public async Task DisposingTheServer_DisposesTheCdpTransport()
    {
        // Arrange - a port this test listens on, so a transport that was not disposed reaches only the test, never a browser
        var provider = BuildServerServices().BuildServiceProvider();
        var transport = provider.GetRequiredService<ICdpTransport>();
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

            // Act
            provider.Dispose();
            var result = await transport.GetJsonAsync(port, "/json/list", TimeSpan.FromSeconds(1), CancellationToken.None);

            // Assert - its HttpClient is gone, so nothing was sent
            result.Error.Should().Contain(nameof(ObjectDisposedException));
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>Answers every /json request with CdpUnavailable and records its path.</summary>
    private sealed class RecordingCdpTransport : ICdpTransport
    {
        public List<string> Paths { get; } = new();

        public Task<CdpResult<System.Text.Json.JsonDocument>> GetJsonAsync(
            int port, string path, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Paths.Add(path);
            return Task.FromResult(CdpResult<System.Text.Json.JsonDocument>.Fail(BrowserErrorCode.CdpUnavailable, "recorded"));
        }

        public Task<CdpResult<ICdpConnection>> ConnectAsync(
            Uri webSocketUrl, int expectedPort, int expectedOwner, string label, TimeSpan timeout, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No connection is expected.");
    }

    /// <summary>
    /// Captures keep visual signatures only while wait_for_visual is served (roadmap M6.4, owner decision D9), so a server
    /// without the visual toolset computes and holds none; without a selection (ToolsetSelection.All) every tool is served.
    /// </summary>
    [Theory]
    [InlineData(null, null, null, false)]
    [InlineData("+visual", null, null, true)]
    [InlineData("all", null, null, true)]
    [InlineData("+visual", "wait_for_visual", null, false)]
    [InlineData("+visual", null, "1", true)]
    [InlineData(null, null, "1", false)]
    public void TheCaptureRegistry_KeepsSignatures_OnlyWhileWaitForVisualIsServed(string? toolsets, string? excluded, string? readOnly, bool keeps)
    {
        // Arrange
        var selection = ToolsetSelection.FromEnvironment(name => name switch
        {
            ToolsetSelection.ToolsetsVariable => toolsets,
            ToolsetSelection.ExcludeToolsVariable => excluded,
            ToolsetSelection.ReadOnlyVariable => readOnly,
            _ => null
        }, Toolsets.Server);
        var services = new ServiceCollection();
        services.AddHelmsmanServices(() => LayoutStorageOptions.ForPath(_testLayoutPath),
            () => AuditLogOptions.ForFolder(Path.Combine(_testLayoutPath, "audit")));
        services.AddMcpServer().AddHelmsmanTools(selection);
        using var provider = services.BuildServiceProvider();

        // Act & Assert
        provider.GetRequiredService<ICaptureRegistry>().KeepsSignatures.Should().Be(keeps);
    }

    [Fact]
    public void TheCaptureRegistry_KeepsSignatures_WithoutASelection_AsEveryToolIsServed()
    {
        _serviceProvider.GetRequiredService<ICaptureRegistry>().KeepsSignatures.Should().BeTrue();
        _serviceProvider.GetRequiredService<IVisualChangeService>().Should().BeOfType<VisualChangeService>();
    }

    [Fact]
    public void AddHelmsmanServices_RegistersEveryToolClass()
    {
        // Arrange
        var toolTypes = typeof(ServiceRegistration).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() != null)
            .ToList();

        // Assert
        toolTypes.Should().NotBeEmpty();
        foreach (var toolType in toolTypes)
        {
            _serviceProvider.GetService(toolType).Should().NotBeNull("{0} must be registered", toolType.Name);
        }
    }

    [Fact]
    public void AddHelmsmanTools_RegistersEveryTool()
    {
        // Act
        var options = _serviceProvider.GetRequiredService<IOptions<McpServerOptions>>().Value;

        // Assert
        options.ToolCollection.Should().NotBeNull();
        options.ToolCollection!.Select(t => t.ProtocolTool.Name)
            .Should().BeEquivalentTo(ServerToolCatalog.Tools.Keys);
    }

    [Fact]
    public void AddHelmsmanTools_RegistersTheToolErrorFilter()
    {
        // The errorCode contract in docs/TOOLS.md (InvalidArguments, ToolError, PresetNotFound, ...)
        // depends on this filter being in the server's pipeline.
        var filter = typeof(ToolErrorReporting).GetMethod(nameof(ToolErrorReporting.Filter));

        // Act
        var options = _serviceProvider.GetRequiredService<IOptions<McpServerOptions>>().Value;

        // Assert - added right after the audit log's: the SDK runs the first filter added as the outermost
        // (ServerFilterPipelineTests), so it also logs the input gate filter's wait and the calls that filter refuses
        // while input is paused
        options.Filters.Request.CallToolFilters.Should().HaveCount(5);
        options.Filters.Request.CallToolFilters[1].Method.Should().BeSameAs(filter);
    }

    [Fact]
    public void AddHelmsmanTools_RegistersTheRemovedToolRefusal_InsideTheErrorFilter()
    {
        // 3.0.0 (owner decision D1): inside the error filter, so a call to a removed tool gets ToolRemoved as a tool error;
        // outside the argument check and the gate, so it is refused before either looks at the call
        var filters = _serviceProvider.GetRequiredService<IOptions<McpServerOptions>>().Value.Filters.Request.CallToolFilters;

        filters[2].Method.Should().BeSameAs(typeof(RemovedTools).GetMethod(nameof(RemovedTools.Filter)));
    }

    [Fact]
    public void AddHelmsmanTools_RegistersTheUndeclaredArgumentFilter_InsideTheErrorFilter_OutsideTheGate()
    {
        // M3 review: inside the audit log and the error filter, so the refusal is audited and reported as a tool error;
        // outside the input gate filter, so it never waits for the gate or a pause
        var filters = _serviceProvider.GetRequiredService<IOptions<McpServerOptions>>().Value.Filters.Request.CallToolFilters;

        filters[3].Method.Should().BeSameAs(typeof(UndeclaredArgumentToolFilter).GetMethod(nameof(UndeclaredArgumentToolFilter.Filter)));
        filters[4].Method.Should().BeSameAs(typeof(InputGateToolFilter).GetMethod(nameof(InputGateToolFilter.Filter)));
    }

    [Fact]
    public void AddHelmsmanTools_RegistersTheAuditLogFilter_AsTheOutermost()
    {
        // Outermost (roadmap M2.17): it records the result the agent gets, after the error filter turned an exception
        // into an error result, and a call the input gate filter refused while input was paused
        var filter = typeof(AuditLogToolFilter).GetMethod(nameof(AuditLogToolFilter.Filter));

        var options = _serviceProvider.GetRequiredService<IOptions<McpServerOptions>>().Value;

        options.Filters.Request.CallToolFilters[0].Method.Should().BeSameAs(filter);
    }

    [Fact]
    public void AddHelmsmanServices_ByDefault_WritesTheAuditLogWhereFromEnvironmentSays()
    {
        // Arrange - Program.cs's default. Creating the audit log touches no file, and only its folder is read here, so
        // nothing is created under %LOCALAPPDATA%.
        using var provider = new ServiceCollection().AddHelmsmanServices().BuildServiceProvider();

        // Act
        var folder = provider.GetRequiredService<IAuditLog>().Folder;

        // Assert
        folder.Should().Be(AuditLogOptions.FromEnvironment().Folder);
        if (string.IsNullOrWhiteSpace(SettingNames.Read(null, AuditLogOptions.FolderEnvironmentVariable)))
        {
            folder.Should().Be(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LayoutStorageOptions.AppDataFolderName, "audit"));
        }
    }

    [Fact]
    public void AddHelmsmanServices_WithAuditLog_UsesIt()
    {
        _serviceProvider.GetRequiredService<IAuditLog>().Folder.Should().Be(Path.Combine(_testLayoutPath, "audit"));
        _serviceProvider.GetRequiredService<IServerInfoService>().Should().NotBeNull();
    }

    [Fact]
    public void TheOldSettingNames_AreReadFromTheEnvironment_ForGetServerInfoAndTheStartupLog()
    {
        // Whatever WAM_ names the machine that runs the tests has: the container holds what SettingNames finds in the environment
        _serviceProvider.GetRequiredService<OldSettingNames>().Should().BeEquivalentTo(SettingNames.FindOld());
        _serviceProvider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().Should().ContainSingle(s => s is ServerStartupLog);
    }

    [Fact]
    public void TheCaptureFileSweep_SweepsOnlyTheDefaultCapturesFolder_FromAHostedServiceThatStartsWithTheServer()
    {
        // Resolving them touches no file and starts no timer; only the folders are read here
        var sweep = _serviceProvider.GetRequiredService<CaptureFileSweep>();

        sweep.Folder.Should().Be(CaptureFileWriter.DefaultCaptureFolder);
        sweep.ServerTempRoot.Should().Be(Path.Combine(Path.GetTempPath(), LayoutStorageOptions.AppDataFolderName));
        _serviceProvider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().Should().ContainSingle(s => s is CaptureFileSweepStartup);
    }

    [Fact]
    public void AddHelmsmanTools_RegistersTheInputGateFilter()
    {
        // Window-changing tools must not run between an input call's guard check and its input
        var filter = typeof(InputGateToolFilter).GetMethod(nameof(InputGateToolFilter.Filter))!;

        var options = _serviceProvider.GetRequiredService<IOptions<McpServerOptions>>().Value;

        options.Filters.Request.CallToolFilters.Select(f => f.Method).Should().Contain(filter);
    }

    [Fact]
    public void AddHelmsmanServices_ByDefault_StoresLayoutsWhereFromEnvironmentSays()
    {
        // Arrange - Program.cs's default storage. Constructing LayoutService does not touch the file
        // system, and only the path is read here, so nothing is created under %LOCALAPPDATA%.
        using var provider = new ServiceCollection().AddHelmsmanServices().BuildServiceProvider();
        var expected = LayoutStorageOptions.FromEnvironment().LayoutsPath;

        // Act
        var layoutsPath = provider.GetRequiredService<ILayoutService>().LayoutsPath;

        // Assert
        layoutsPath.Should().Be(expected);
        if (string.IsNullOrWhiteSpace(SettingNames.Read(null, LayoutStorageOptions.LayoutsPathEnvironmentVariable)))
        {
            layoutsPath.Should().Be(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                LayoutStorageOptions.AppDataFolderName,
                "layouts"));
        }
    }

    [Fact]
    public void AddHelmsmanServices_WithLayoutStorage_UsesIt()
    {
        // Act
        var layoutsPath = _serviceProvider.GetRequiredService<ILayoutService>().LayoutsPath;

        // Assert
        layoutsPath.Should().Be(_testLayoutPath);
    }

    /// <summary>Each service that reads a setting when it is created, and the settings it reads.</summary>
    private static readonly (Type Service, string[] Names)[] SettingReaders =
    [
        (typeof(ILayoutService), [SettingNames.LayoutsPath]),
        (typeof(IAuditLog), [SettingNames.AuditPath]),
        (typeof(ProtocolAllowlist), [SettingNames.AllowedProtocols]),
        (typeof(UiaEngineOptions), [SettingNames.UiaEngine]),
        (typeof(ProviderContainsOptions), [SettingNames.UiaProviderContains]),
        (typeof(ITargetPolicy), [SettingNames.DenyProcesses, SettingNames.AllowProcesses]),
        (typeof(InputGuardOptions), [SettingNames.DestructiveChords]),
        (typeof(PauseHotkeyOptions), [SettingNames.PauseHotkey]),
        (typeof(TakeoverOptions), [SettingNames.TakeoverDetection]),
        (typeof(ClipboardOptions), [SettingNames.AllowUserClipboard]),
    ];

    /// <summary>The services of <see cref="SettingReaders"/> that depend on others of them; the rest read only their own.</summary>
    private static readonly Type[] ComposedSettingReaders = [typeof(ILayoutService)];

    [Fact]
    public void AddHelmsmanServices_WithAReader_ReadsEverySettingThroughIt()
    {
        // Arrange - a reader that records each name asked for and gives every setting a value that is not its default. The
        // toolset settings are Program.cs's (ToolsetSelection.FromEnvironment), not AddHelmsmanServices'.
        var layouts = Path.Combine(_testLayoutPath, "read-layouts");
        var audit = Path.Combine(_testLayoutPath, "read-audit");
        var values = new Dictionary<string, string>
        {
            [SettingNames.LayoutsPath] = layouts,
            [SettingNames.AuditPath] = audit,
            [SettingNames.AllowedProtocols] = "vscode",
            [SettingNames.UiaEngine] = "uia2",
            [SettingNames.UiaProviderContains] = "1",
            [SettingNames.DenyProcesses] = "notepad",
            [SettingNames.AllowProcesses] = "calc",
            [SettingNames.DestructiveChords] = "^{F5}",
            [SettingNames.PauseHotkey] = "Ctrl+Alt+F12",
            [SettingNames.TakeoverDetection] = "warn",
            [SettingNames.AllowUserClipboard] = "1",
            [SettingNames.OldNameOf(SettingNames.ReadOnly)] = "1",
        };
        var asked = new HashSet<string>();

        // Act - each service in a container of its own, after the other services of the list were created there (the layout
        // service's applier uses the target policy, the protocols and the pause hotkey), so the names asked for while it is
        // created are its own
        var held = new Dictionary<Type, object>();
        foreach (var (service, names) in SettingReaders)
        {
            var askedNow = new List<string>();
            using var provider = new ServiceCollection().AddLogging()
                .AddHelmsmanServices(null, null, name =>
                {
                    lock (asked)
                    {
                        asked.Add(name);
                        askedNow.Add(name);
                    }

                    return values.GetValueOrDefault(name);
                })
                .BuildServiceProvider();
            foreach (var (option, _) in SettingReaders.Where(r => r.Service != service && !ComposedSettingReaders.Contains(r.Service)))
            {
                provider.GetRequiredService(option);
            }

            askedNow.Clear();
            held[service] = provider.GetRequiredService(service);
            askedNow.Distinct().Should().BeEquivalentTo(names,
                "{0} reads its settings, and no other, through the reader (each HELMSMAN_ name holds a value, so no WAM_ name is " +
                "asked for); a read of the process environment instead is ProcessEnvironmentReadsArchitectureTests'", service.Name);
        }

        // Assert - every setting but the toolsets' was asked for, and each value is in force
        asked.Where(name => name.StartsWith(SettingNames.Prefix, StringComparison.Ordinal)).Should().BeEquivalentTo(
            SettingNames.All.Except([SettingNames.Toolsets, SettingNames.ExcludeTools, SettingNames.ReadOnly]));
        ((ILayoutService)held[typeof(ILayoutService)]).LayoutsPath.Should().Be(layouts);
        ((IAuditLog)held[typeof(IAuditLog)]).Folder.Should().Be(audit);
        ((ProtocolAllowlist)held[typeof(ProtocolAllowlist)]).ExtraSchemes.Should().Equal("vscode");
        ((UiaEngineOptions)held[typeof(UiaEngineOptions)]).Engine.Should().Be(UiaEngine.Uia2);
        ((ProviderContainsOptions)held[typeof(ProviderContainsOptions)]).Enabled.Should().BeTrue();
        var policy = ((ITargetPolicy)held[typeof(ITargetPolicy)]).Settings;
        policy.DeniedProcesses.Should().Equal("notepad");
        policy.AllowedProcesses.Should().Equal("calc");
        ((InputGuardOptions)held[typeof(InputGuardOptions)]).DestructiveChords.Select(c => c.Spec).Should().Equal("^{F5}");
        ((PauseHotkeyOptions)held[typeof(PauseHotkeyOptions)]).Chord!.Text.Should().Be("Ctrl+Alt+F12");
        ((TakeoverOptions)held[typeof(TakeoverOptions)]).Mode.Should().Be(TakeoverMode.Warn);
        ((ClipboardOptions)held[typeof(ClipboardOptions)]).AllowUserClipboard.Should().BeTrue();

        // The old names get_server_info warns about are found through the reader too, the toolsets' included
        var oldNames = new List<string>();
        using var oldNamesProvider = new ServiceCollection()
            .AddHelmsmanServices(null, null, name =>
            {
                oldNames.Add(name);
                return values.GetValueOrDefault(name);
            })
            .BuildServiceProvider();
        oldNamesProvider.GetRequiredService<OldSettingNames>().ReadInstead.Should().Equal(SettingNames.OldNameOf(SettingNames.ReadOnly));
        // Every old name, and the new name of the one old name that holds a value (to tell read instead from ignored)
        oldNames.Distinct().Should().BeEquivalentTo(SettingNames.All.Select(SettingNames.OldNameOf).Append(SettingNames.ReadOnly));
    }

    [Fact]
    public void AddHelmsmanServices_WithoutAReader_IsTheSameRegistrationList()
    {
        // Program.cs's call binds to the overload without a reader, which passes null: the process environment, as before
        static IEnumerable<string> Shape(IServiceCollection services) => services.Select(d =>
            $"{d.ServiceType.FullName} {d.Lifetime} {d.ImplementationType?.FullName} {d.ImplementationInstance?.GetType().FullName} " +
            $"{(d.ImplementationFactory == null ? "" : "factory")} {d.ServiceKey}");

        var withoutReader = new ServiceCollection().AddHelmsmanServices();
        var withNull = new ServiceCollection().AddHelmsmanServices(null, null, environment: null);
        var withReader = new ServiceCollection().AddHelmsmanServices(null, null, _ => null);

        Shape(withNull).Should().Equal(Shape(withoutReader));
        Shape(withReader).Should().Equal(Shape(withoutReader));

        // And the default overload's options are what FromEnvironment reads from the process, whatever it holds
        using var provider = withoutReader.BuildServiceProvider();
        provider.GetRequiredService<PauseHotkeyOptions>().Should().BeEquivalentTo(PauseHotkeyOptions.FromEnvironment());
        provider.GetRequiredService<TakeoverOptions>().Should().BeEquivalentTo(TakeoverOptions.FromEnvironment());
        provider.GetRequiredService<ITargetPolicy>().Settings.Should().BeEquivalentTo(TargetPolicySettings.FromEnvironment());
        provider.GetRequiredService<OldSettingNames>().Should().BeEquivalentTo(SettingNames.FindOld());
    }

    #endregion

    #region Browser Reading Services Singleton Tests

    [Fact]
    public void IUIAutomationWrapper_Singleton_SameInstance()
    {
        // Act
        var instance1 = _serviceProvider.GetRequiredService<IUIAutomationWrapper>();
        var instance2 = _serviceProvider.GetRequiredService<IUIAutomationWrapper>();

        // Assert
        instance1.Should().BeSameAs(instance2);
    }

    [Fact]
    public void IBrowserReadingService_Singleton_SameInstance()
    {
        // Act
        var instance1 = _serviceProvider.GetRequiredService<IBrowserReadingService>();
        var instance2 = _serviceProvider.GetRequiredService<IBrowserReadingService>();

        // Assert
        instance1.Should().BeSameAs(instance2);
    }

    #endregion
}
