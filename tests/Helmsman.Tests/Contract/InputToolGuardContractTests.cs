using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Helmsman.Infrastructure;
using Helmsman.Tools;

namespace Helmsman.Tests.Contract;

/// <summary>
/// Contract: what an MCP client sends to and gets back from the input tools now that they are guarded
/// (roadmap M1.1, M1.5, M1.12): the windowHandle and allowHostTarget parameters, the refusals and the
/// receivingWindow, foregroundAfter and actualX/actualY fields. Runs the real InputSimulationTools,
/// InputSimulationService and InputTargetGuard through an in-process MCP server, with every native wrapper,
/// probe and the foreground service mocked, so the input that is or is not sent is a mock call.
/// </summary>
public class InputToolGuardContractTests
{
    /// <summary>The input tools, as the gate filter lists them: a new input tool is checked here without being added by hand.</summary>
    private static readonly string[] InputTools = InputGateToolFilter.InputTools.Order(StringComparer.Ordinal).ToArray();

    private static readonly nint Terminal = 0x100;
    private static readonly nint Notepad = 0x200;
    private const int TerminalPid = 1001;
    private const int NotepadPid = 2001;

    private readonly Mock<INativeWindowWrapper> _windows = new();
    private readonly Mock<INativeHitTestWrapper> _hitTest = new();
    private readonly Mock<INativeInputWrapper> _input = new();
    private readonly Mock<IWindowService> _windowService = new();
    private readonly Mock<IForegroundService> _foreground = new();
    private readonly Mock<IProcessSecurityProbe> _security = new();
    private readonly Mock<IHostGuard> _hostGuard = new();
    private readonly Mock<INativeThreadInputWrapper> _threads = new();
    private readonly Mock<INativeSystemInfoWrapper> _systemInfo = new();
    private readonly ManualClock _clock = new();
    private nint _inFront;

    /// <summary>Run by the input service's waits, which only move <see cref="_clock"/>: what the application does meanwhile.</summary>
    private Action<TimeSpan>? _whileWaiting;

    public InputToolGuardContractTests()
    {
        // Each window has a thread of its own, and no thread has captured the mouse or opened a menu
        _threads.Setup(t => t.GetWindowThreadId(It.IsAny<nint>())).Returns((nint window) => (uint)window + 1);
        _threads.Setup(t => t.GetGuiThreadInfo(It.IsAny<uint>())).Returns(new GuiThreadInfo(0, 0, 0, 0, 0));

        Window(Terminal, TerminalPid, "WindowsTerminal", "pwsh");
        Window(Notepad, NotepadPid, "notepad", "Untitled - Notepad");
        _hostGuard.Setup(g => g.IsHostWindow(Terminal)).Returns(true);

        var medium = new ProcessIntegrity(0, IntegrityLevel.Medium, ProcessIntegrity.MediumRid, false, null);
        _security.Setup(s => s.ServerIntegrity).Returns(medium);
        _security.Setup(s => s.GetIntegrity(It.IsAny<int>())).Returns(medium);
        _security.Setup(s => s.IsInputDesktopAvailable()).Returns(true);

        _windows.Setup(w => w.GetForegroundWindow()).Returns(() => _inFront);
        _foreground.Setup(f => f.EnsureForeground(It.IsAny<nint>(), It.IsAny<int>()))
            .Returns((nint handle, int _) =>
            {
                _inFront = handle;
                return new FocusOutcome { Target = handle, IsForeground = true, Method = FocusMethod.SetForeground, ForegroundHandle = handle };
            });
        _foreground.Setup(f => f.IsInFront(It.IsAny<nint>())).Returns((nint handle) => handle == _inFront);

        _input.Setup(i => i.SetCursorPos(It.IsAny<int>(), It.IsAny<int>())).Returns(true);
        _input.Setup(i => i.GetCursorPos()).Returns((400, 300));
        _input.Setup(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()))
            .Returns((IReadOnlyList<InputEvent> events) => (uint)events.Count);

        // "Scroll inactive windows when I hover over them" is on, as by default
        _systemInfo.Setup(s => s.GetMouseWheelRouting()).Returns(MouseWheelRouting.MousePosition);
    }

    private void Window(nint handle, int processId, string processName, string title)
    {
        _windows.Setup(w => w.IsWindow(handle)).Returns(true);
        _windows.Setup(w => w.GetAncestor(handle, It.IsAny<WindowAncestor>())).Returns(handle);
        _windows.Setup(w => w.GetWindowThreadProcessId(handle)).Returns((uint)processId);
        _windows.Setup(w => w.GetWindowLongPtr(handle, -16)).Returns(new nint(0x10CF0000)); // visible overlapped window
        _windowService.Setup(s => s.GetWindowInfo(handle))
            .Returns(TestDataFactory.CreateWindowInfo((int)handle, title, processName, processId));
    }

    private void At(nint window)
    {
        _hitTest.Setup(h => h.WindowFromPoint(400, 300)).Returns(window);
        _hitTest.Setup(h => h.GetRootWindow(window)).Returns(window);
    }

    private void VerifyNothingSent()
    {
        _input.Verify(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()), Times.Never);
        _input.Verify(i => i.SetCursorPos(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    /// <param name="runSteps">True to serve run_steps beside the input tools, over the same session and windows.</param>
    /// <param name="pasteClipboard">The clipboard type_text pastes through; null for a server that only types.</param>
    /// <param name="desktopState">What observe reads; null for tools without observations.</param>
    private Task<InProcessMcpServer> StartServerAsync(bool runSteps = false, IPasteClipboard? pasteClipboard = null,
        IDesktopStateService? desktopState = null)
    {
        var monitors = TestDataFactory.CreateMockMonitorService(
            [TestDataFactory.CreateMonitorInfo(boundsX: 0, boundsY: 0, boundsWidth: 1920, boundsHeight: 1080)]);
        var guard = new InputTargetGuard(
            _windows.Object, _hitTest.Object, _threads.Object, new Mock<INativeProcessWrapper>().Object,
            _windowService.Object, _foreground.Object, _security.Object, _hostGuard.Object,
            new TargetPolicy(TargetPolicySettings.Default, Permissive.Windows), InputGuardOptions.Default);
        var session = new InputSession(_input.Object);
        var service = new InputSimulationService(monitors.Object, _input.Object, guard, session, Permissive.PasteGuard,
            Permissive.Takeover, hitTest: _hitTest.Object, systemInfo: _systemInfo.Object, pasteClipboard: pasteClipboard,
            pasteSettleTime: TimeSpan.Zero)
        {
            // No test sleeps: the service's waits (delayMs, and the wait after a key that can close a dialog) move this clock
            Clock = _clock,
            Delay = (wait, _) =>
            {
                _clock.Advance(wait);
                _whileWaiting?.Invoke(wait);
                return Task.CompletedTask;
            }
        };
        return InProcessMcpServer.StartAsync(
            [],
            builder =>
            {
                builder.AddToolErrorReporting().WithServerTools(new InputSimulationTools(service, Mock.Of<ICoordinateSpaceResolver>(),
                    new HostTargetConfirmation(guard, session), desktopState: desktopState));
                if (runSteps)
                {
                    // run_steps' own observe needs the desktop state read, which 4.4.0's constructor does not take
                    builder.WithServerTools(desktopState == null
                        ? new StepSequenceTools(session, _windowService.Object, Mock.Of<IElementRegistry>(),
                            InputGuardOptions.Default, Permissive.Takeover)
                        : new StepSequenceTools(session, _windowService.Object, Mock.Of<IElementRegistry>(),
                            InputGuardOptions.Default, Permissive.Takeover, keyboardLayout: null, desktopState));
                }
            });
    }

    private static JsonElement ParsePayload(CallToolResult result)
    {
        // A guard refusal is a result with success false and its errorCode, sent with isError (roadmap M2.1)
        var payload = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text).RootElement;
        if (payload.TryGetProperty("success", out var success))
        {
            (result.IsError == true).Should().Be(!success.GetBoolean(), "a result goes out with isError = !success (roadmap M2.1)");
        }

        return payload;
    }

    [Fact]
    public async Task ToolsList_EveryInputTool_HasOptionalWindowHandleAndAllowHostTarget()
    {
        // Arrange
        await using var server = await StartServerAsync();

        // Act
        var tools = await server.Client.ListToolsAsync();

        // Assert
        foreach (var name in InputTools)
        {
            var schema = tools.Single(t => t.Name == name).JsonSchema;
            var properties = schema.GetProperty("properties");
            properties.TryGetProperty("windowHandle", out _).Should().BeTrue("{0} takes windowHandle", name);
            properties.GetProperty("allowHostTarget").GetProperty("default").GetBoolean().Should().BeFalse();
            var required = schema.TryGetProperty("required", out var list)
                ? list.EnumerateArray().Select(e => e.GetString()).ToList()
                : [];
            required.Should().NotContain(["windowHandle", "allowHostTarget"], "{0} works without a target", name);
        }
    }

    [Fact]
    public async Task TypeText_WithoutWindowHandle_TerminalInFront_IsRefusedAsTheAgentHost()
    {
        // Arrange - nothing named, and the agent's own terminal has focus
        _inFront = Terminal;
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("type_text", new Dictionary<string, object?> { ["text"] = "exit" }));

        // Assert
        payload.GetProperty("success").GetBoolean().Should().BeFalse();
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.TargetIsAgentHost));
        payload.GetProperty("charactersTyped").GetInt32().Should().Be(0);
        var receiving = payload.GetProperty("receivingWindow");
        receiving.GetProperty("handle").GetInt64().Should().Be(Terminal);
        receiving.GetProperty("processName").GetString().Should().Be("WindowsTerminal");
        receiving.GetProperty("processId").GetInt32().Should().Be(TerminalPid);
        payload.GetProperty("foregroundAfter").GetProperty("title").GetString().Should().Be("pwsh");
        VerifyNothingSent();
        _foreground.Verify(f => f.EnsureForeground(It.IsAny<nint>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task TypeText_WithWindowHandle_BringsTheWindowToTheFrontAndReportsIt()
    {
        // Arrange
        _inFront = Terminal;
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("type_text", new Dictionary<string, object?>
        {
            ["text"] = "hello",
            ["windowHandle"] = (long)Notepad
        }));

        // Assert
        payload.GetProperty("success").GetBoolean().Should().BeTrue();
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.None));
        payload.GetProperty("charactersTyped").GetInt32().Should().Be(5);
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(Notepad);
        payload.GetProperty("foregroundAfter").GetProperty("processName").GetString().Should().Be("notepad");
        payload.TryGetProperty("blockingWindow", out _).Should().BeFalse("null fields are left out");
        _foreground.Verify(f => f.EnsureForeground(Notepad, It.IsAny<int>()), Times.Once);
        _input.Verify(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()), Times.Once);
    }

    [Fact]
    public async Task SendKeys_DestructiveChord_NeedsWindowHandle()
    {
        // Arrange
        _inFront = Notepad;
        await using var server = await StartServerAsync();

        // Act
        var refused = ParsePayload(await server.CallToolAsync("send_keys", new Dictionary<string, object?> { ["keys"] = "^w" }));

        // Assert
        refused.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.DestructiveChordNeedsTarget));
        refused.GetProperty("error").GetString().Should().Contain("windowHandle");
        VerifyNothingSent();

        // ... and is sent with it
        var sent = ParsePayload(await server.CallToolAsync("send_keys", new Dictionary<string, object?>
        {
            ["keys"] = "^w",
            ["windowHandle"] = (long)Notepad
        }));
        sent.GetProperty("success").GetBoolean().Should().BeTrue();
        _input.Verify(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()), Times.Once);
    }

    [Fact]
    public async Task PressKeys_TheSameChordReading_CtrlWNeedsWindowHandle_AndKeysAfterAltTabAreRefused()
    {
        // press_keys' chords become the same input events as send_keys', which the guard reads the same way (roadmap M4.3)
        _inFront = Notepad;
        await using var server = await StartServerAsync();

        var closing = ParsePayload(await server.CallToolAsync("press_keys", new Dictionary<string, object?> { ["keys"] = "ctrl+w" }));
        var asArray = ParsePayload(await server.CallToolAsync("press_keys", new Dictionary<string, object?> { ["keys"] = new[] { "ctrl", "w" } }));
        var afterAltTab = ParsePayload(await server.CallToolAsync("press_keys", new Dictionary<string, object?>
        {
            ["keys"] = "alt+tab enter",
            ["windowHandle"] = (long)Notepad
        }));

        closing.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.DestructiveChordNeedsTarget));
        asArray.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.DestructiveChordNeedsTarget));
        asArray.GetProperty("keys").GetString().Should().Be("ctrl+w");
        afterAltTab.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.KeysAfterFocusChange));
        VerifyNothingSent();

        // ... and ctrl+w is sent with windowHandle
        var sent = ParsePayload(await server.CallToolAsync("press_keys", new Dictionary<string, object?>
        {
            ["keys"] = "ctrl+w",
            ["windowHandle"] = (long)Notepad
        }));
        sent.GetProperty("success").GetBoolean().Should().BeTrue();
        sent.GetProperty("keysSent").GetInt32().Should().Be(1);
        _input.Verify(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()), Times.Once);
    }

    /// <summary>
    /// Win+R (Run) and Win+X (the power-user menu) in every key tool and spelling, with and without windowHandle, and held
    /// across batches (delayMs and holdMs send each key in a batch of its own).
    /// </summary>
    public static TheoryData<string, object, string> RunAndPowerUserChords()
    {
        var data = new TheoryData<string, object, string>();
        foreach (var (keys, chord) in new[] { ("#r", "#r"), ("#R", "#r"), ("+#r", "#r"), ("{RWIN down}r{RWIN up}", "#r"), ("#x", "#x"),
                     ("^#X", "#x"), ("{LWIN down}{DOWN}x{LWIN up}", "#x") })
        {
            data.Add("send_keys", keys, chord);
        }

        foreach (var (keys, chord) in new[] { ("win+r", "#r"), ("rwin+r", "#r"), ("win+shift+r", "#r"), ("win+x", "#x"), ("tab win+x", "#x") })
        {
            data.Add("press_keys", keys, chord);
        }

        data.Add("press_keys", new[] { "win", "r" }, "#r");
        data.Add("press_keys", new[] { "win", "x" }, "#x");
        return data;
    }

    [Theory]
    [MemberData(nameof(RunAndPowerUserChords))]
    public async Task KeyTools_WinROrWinX_AreRefusedWithAndWithoutWindowHandle_InOneBatchOrMany(string tool, object keys, string chord)
    {
        // Arrange
        _inFront = Notepad;
        await using var server = await StartServerAsync();
        var calls = new List<Dictionary<string, object?>>
        {
            new() { ["keys"] = keys },
            new() { ["keys"] = keys, ["windowHandle"] = (long)Notepad },
            new() { ["keys"] = keys, ["windowHandle"] = (long)Notepad, [tool == "send_keys" ? "delayMs" : "delayBetweenMs"] = 5 }
        };
        if (tool == "press_keys")
        {
            calls.Add(new() { ["keys"] = keys, ["windowHandle"] = (long)Notepad, ["holdMs"] = 20 });
        }

        foreach (var arguments in calls)
        {
            // Act
            var payload = ParsePayload(await server.CallToolAsync(tool, arguments));

            // Assert
            payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.DestructiveChordNeedsTarget), payload.ToString());
            payload.GetProperty("error").GetString().Should().Contain(chord).And.Contain("launch_application");
        }

        VerifyNothingSent();
    }

    [Theory]
    [InlineData("send_keys", "#d")]
    [InlineData("send_keys", "#e")]
    [InlineData("send_keys", "#{UP}")]
    [InlineData("press_keys", "win+d")]
    [InlineData("press_keys", "win+up")]
    public async Task KeyTools_OtherWindowsKeyChordsAsTheLastKey_AreSentAsBefore(string tool, string keys)
    {
        _inFront = Notepad;
        await using var server = await StartServerAsync();

        var payload = ParsePayload(await server.CallToolAsync(tool, new Dictionary<string, object?> { ["keys"] = keys, ["windowHandle"] = (long)Notepad }));

        payload.GetProperty("success").GetBoolean().Should().BeTrue(payload.ToString());
    }

    [Fact]
    public async Task SendKeys_TheWindowsKeyLeftDownByOneCall_IsReleasedBeforeTheNext_SoItsRIsNoWinR()
    {
        // Arrange - one call presses Win and leaves it down; the next sends r
        _inFront = Notepad;
        var batches = new List<IReadOnlyList<InputEvent>>();
        _input.Setup(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()))
            .Callback((IReadOnlyList<InputEvent> events) => batches.Add(events.ToList()))
            .Returns((IReadOnlyList<InputEvent> events) => (uint)events.Count);
        await using var server = await StartServerAsync();

        // Act
        await server.CallToolAsync("send_keys", new Dictionary<string, object?> { ["keys"] = "{LWIN down}", ["windowHandle"] = (long)Notepad });
        var afterFirst = batches.Count;
        await server.CallToolAsync("send_keys", new Dictionary<string, object?> { ["keys"] = "r", ["windowHandle"] = (long)Notepad });

        // Assert - the first call's end let go of Win before the second call's r went out
        var first = batches.Take(afterFirst).SelectMany(b => b).ToList();
        first.Should().Contain(e => e.Kind == InputEventKind.VirtualKey && e.Code == 0x5B && (e.Flags & 0x0002) != 0,
            "every input call releases what it pressed");
        SendKeysParser.Chords(batches.SelectMany(b => b).ToList()).Should().NotContain(c => c.Modifiers.HasFlag(KeyModifiers.Windows) && c.Code == 0x52);
    }

    [Fact]
    public async Task SendKeys_R_WhileTheUserHoldsTheWindowsKey_IsModifiersHeld_AndNothingIsSent()
    {
        // The Windows key is down (the user holds it, or it is stuck): an r now would be Win+R
        _inFront = Notepad;
        _input.Setup(i => i.IsKeyDown(0x5B)).Returns(true);
        await using var server = await StartServerAsync();

        var payload = ParsePayload(await server.CallToolAsync("send_keys", new Dictionary<string, object?> { ["keys"] = "r", ["windowHandle"] = (long)Notepad }));

        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.ModifiersHeld));
        VerifyNothingSent();
    }

    [Fact]
    public async Task PressKeys_KeysThatAreNeitherAStringNorAnArrayOfStrings_AreAToolError()
    {
        await using var server = await StartServerAsync();

        var result = await server.CallToolAsync("press_keys", new Dictionary<string, object?> { ["keys"] = 5 });

        result.IsError.Should().BeTrue();
        VerifyNothingSent();
    }

    [Fact]
    public async Task SendKeys_KeysAfterAltTab_AreRefusedEvenWithWindowHandle()
    {
        // Arrange - Alt+Tab goes to the previous window (often the agent's terminal) before the command and Enter
        _inFront = Notepad;
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("send_keys", new Dictionary<string, object?>
        {
            ["keys"] = "%{TAB}exit{ENTER}",
            ["windowHandle"] = (long)Notepad
        }));

        // Assert
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.KeysAfterFocusChange));
        payload.GetProperty("error").GetString().Should().Contain("%{TAB}");
        VerifyNothingSent();
    }

    [Fact]
    public async Task Click_WithWindowHandle_PointOnAnotherWindow_IsTargetOccluded_WithTheCursorPosition()
    {
        // Arrange
        At(Terminal);
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("mouse_click", new Dictionary<string, object?>
        {
            ["x"] = 400,
            ["y"] = 300,
            ["windowHandle"] = (long)Notepad
        }));

        // Assert
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.TargetOccluded));
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(Terminal);
        payload.GetProperty("actualX").GetInt32().Should().Be(400);
        payload.GetProperty("actualY").GetInt32().Should().Be(300);
        VerifyNothingSent();
    }

    [Fact]
    public async Task Click_AllowHostTargetWithoutWindowHandle_StillCannotReachTheHost()
    {
        // Arrange
        At(Terminal);
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("mouse_click", new Dictionary<string, object?>
        {
            ["x"] = 400,
            ["y"] = 300,
            ["allowHostTarget"] = true
        }));

        // Assert
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.TargetIsAgentHost));
        payload.GetProperty("error").GetString().Should().Contain("no effect without windowHandle");
        VerifyNothingSent();
    }

    [Fact]
    public async Task Click_WithTheHostAsWindowHandleAndAllowHostTarget_OnAClientThatCannotAsk_IsConfirmationRequired()
    {
        // Arrange - this client has no elicitation: the user cannot be asked, and allowHostTarget alone lifts nothing
        // (HostTargetConfirmationContractTests has the client that asks)
        At(Terminal);
        await using var server = await StartServerAsync();

        // Act
        var result = await server.CallToolAsync("mouse_click", new Dictionary<string, object?>
        {
            ["x"] = 400,
            ["y"] = 300,
            ["windowHandle"] = (long)Terminal,
            ["allowHostTarget"] = true
        });

        // Assert
        result.IsError.Should().BeTrue();
        ParsePayload(result).GetProperty("errorCode").GetString().Should().Be(nameof(WindowErrorCode.ConfirmationRequired));
        VerifyNothingSent();
    }

    [Fact]
    public async Task MouseClick_ACtrlClickOnTheTarget_SendsCtrlAroundTheClick_InOneBatch()
    {
        // Arrange
        At(Notepad);
        await using var server = await StartServerAsync();
        var batches = new List<IReadOnlyList<InputEvent>>();
        _input.Setup(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()))
            .Callback((IReadOnlyList<InputEvent> events) => batches.Add(events.ToList()))
            .Returns((IReadOnlyList<InputEvent> events) => (uint)events.Count);

        // Act
        var payload = ParsePayload(await server.CallToolAsync("mouse_click", new Dictionary<string, object?>
        {
            ["x"] = 400,
            ["y"] = 300,
            ["modifiers"] = new[] { "ctrl" },
            ["windowHandle"] = (long)Notepad
        }));

        // Assert
        payload.GetProperty("success").GetBoolean().Should().BeTrue();
        payload.GetProperty("clickType").GetString().Should().Be("primary");
        payload.GetProperty("modifiers").EnumerateArray().Select(m => m.GetString()).Should().Equal("ctrl");
        var batch = batches.Should().ContainSingle().Subject;
        batch[0].Should().Be(InputEvent.Key(0xA2, 0));
        batch[^1].Should().Be(InputEvent.Key(0xA2, 0x0002));
    }

    [Fact]
    public async Task Drag_ADropOnTheAgentsTerminal_IsRefused_EvenNamedAsToWindowHandle_AndNothingIsSent()
    {
        // Arrange - from Notepad onto the terminal: a drop is input to the window there
        At(Notepad);
        _hitTest.Setup(h => h.WindowFromPoint(900, 300)).Returns(Terminal);
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("drag", new Dictionary<string, object?>
        {
            ["fromX"] = 400,
            ["fromY"] = 300,
            ["toX"] = 900,
            ["toY"] = 300,
            ["windowHandle"] = (long)Notepad,
            ["toWindowHandle"] = (long)Terminal
        }));

        // Assert
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.TargetIsAgentHost));
        payload.GetProperty("pressed").GetBoolean().Should().BeFalse();
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(Notepad);
        VerifyNothingSent();
    }

    [Fact]
    public async Task Drag_ADropOnAnotherWindow_WithoutToWindowHandle_IsTargetOccluded_AndNothingIsSent()
    {
        // Arrange - to must be on windowHandle's window unless toWindowHandle names the drop's window
        At(Notepad);
        var other = (nint)0x300;
        Window(other, 3001, "explorer", "Downloads");
        _hitTest.Setup(h => h.WindowFromPoint(900, 300)).Returns(other);
        _hitTest.Setup(h => h.GetRootWindow(other)).Returns(other);
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("drag", new Dictionary<string, object?>
        {
            ["fromX"] = 400,
            ["fromY"] = 300,
            ["toX"] = 900,
            ["toY"] = 300,
            ["windowHandle"] = (long)Notepad
        }));

        // Assert
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.TargetOccluded));
        payload.GetProperty("error").GetString().Should().StartWith("The to point:");
        payload.GetProperty("dropWindow").GetProperty("handle").GetInt64().Should().Be(0x300);
        VerifyNothingSent();
    }

    [Fact]
    public async Task MouseMove_WithoutWindowHandle_OnAnOrdinaryWindow_ReportsItAndTheCursor()
    {
        // Arrange
        At(Notepad);
        _inFront = Terminal;
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("mouse_move", new Dictionary<string, object?> { ["x"] = 400, ["y"] = 300 }));

        // Assert
        payload.GetProperty("success").GetBoolean().Should().BeTrue();
        payload.GetProperty("receivingWindow").GetProperty("title").GetString().Should().Be("Untitled - Notepad");
        payload.GetProperty("foregroundAfter").GetProperty("handle").GetInt64().Should().Be(Terminal);
        payload.GetProperty("actualX").GetInt32().Should().Be(400);
    }

    [Fact]
    public async Task Scroll_WithWindowHandleOnly_TurnsTheWheelAtItsClientCentre_AndReportsTheWindowUnderThePointer()
    {
        // Arrange - Notepad's client area is centred on (400, 300); the terminal is in front
        At(Notepad);
        _inFront = Terminal;
        _hitTest.Setup(h => h.GetClientAreaOnScreen(Notepad)).Returns(new WindowRect(200, 150, 400, 300));
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("scroll", new Dictionary<string, object?>
        {
            ["windowHandle"] = (long)Notepad,
            ["deltaY"] = 3
        }));

        // Assert - one batch: the move to the point and three notches down
        payload.GetProperty("success").GetBoolean().Should().BeTrue(payload.ToString());
        payload.GetProperty("x").GetInt32().Should().Be(400);
        payload.GetProperty("y").GetInt32().Should().Be(300);
        payload.GetProperty("deltaY").GetInt32().Should().Be(3);
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(Notepad);
        payload.GetProperty("foregroundAfter").GetProperty("handle").GetInt64().Should().Be(Terminal);
        _input.Verify(i => i.SendInput(It.Is<IReadOnlyList<InputEvent>>(batch =>
            batch.Count == 4 && batch.Skip(1).All(e => e == InputEvent.Wheel(-120)))), Times.Once);
    }

    [Fact]
    public async Task Scroll_WithoutWindowHandle_OverTheTerminal_IsRefusedAsTheAgentHost()
    {
        At(Terminal);
        await using var server = await StartServerAsync();

        var payload = ParsePayload(await server.CallToolAsync("scroll", new Dictionary<string, object?>
        {
            ["x"] = 400,
            ["y"] = 300,
            ["deltaY"] = -5
        }));

        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.TargetIsAgentHost));
        VerifyNothingSent();
    }

    [Fact]
    public async Task Scroll_WhenTheWheelFollowsTheFocus_AndTheTerminalIsInFront_IsWheelFollowsFocus()
    {
        // Arrange - the user turned "scroll inactive windows" off: the wheel would scroll the agent's terminal
        At(Notepad);
        _inFront = Terminal;
        _systemInfo.Setup(s => s.GetMouseWheelRouting()).Returns(MouseWheelRouting.Focus);
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("scroll", new Dictionary<string, object?>
        {
            ["x"] = 400,
            ["y"] = 300,
            ["deltaY"] = 2,
            ["windowHandle"] = (long)Notepad
        }));

        // Assert
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.WheelFollowsFocus));
        payload.GetProperty("error").GetString().Should().Contain("focus_window");
        VerifyNothingSent();
    }

    [Theory]
    [InlineData("""{ "deltaY": 3 }""", "windowHandle")]
    [InlineData("""{ "window": { "foreground": true }, "deltaY": 3 }""", "names no window")] // review MCP-S-3
    [InlineData("""{ "x": 400, "deltaY": 3, "windowHandle": 512 }""", "both x and y")]
    [InlineData("""{ "windowHandle": 512 }""", "not both 0")]
    [InlineData("""{ "windowHandle": 512, "deltaY": 101 }""", "between -100 and 100")]
    [InlineData("""{ "windowHandle": 512, "deltaY": -2147483648 }""", "between -100 and 100")] // no overflow
    [InlineData("""{ "windowHandle": 512, "deltaX": -2147483648 }""", "between -100 and 100")]
    public async Task Scroll_InvalidArguments_AreAToolError_AndNothingIsSent(string arguments, string message)
    {
        await using var server = await StartServerAsync();

        var result = await server.CallToolAsync("scroll",
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments)!);

        result.IsError.Should().BeTrue();
        var payload = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text).RootElement;
        payload.GetProperty("errorCode").GetString().Should().Be(ToolErrorReporting.InvalidArgumentsErrorCode);
        payload.GetProperty("error").GetString().Should().Contain(message).And.Contain("Nothing was scrolled");
        VerifyNothingSent();
    }

    private static readonly nint HiddenOwner = 0x280;
    private static readonly nint FindBox = 0x290;

    /// <summary>
    /// Word's Find and Replace over a document (backlog M7.11): a dialog of Notepad's process and UI thread that a hidden
    /// window of the process owns, not the Notepad window. It is in front.
    /// </summary>
    private void ApplicationDialogInFront()
    {
        Window(HiddenOwner, NotepadPid, "notepad", "");
        Window(FindBox, NotepadPid, "notepad", "Find and Replace");
        _windows.Setup(w => w.GetWindow(FindBox, 4)).Returns(HiddenOwner); // GW_OWNER
        _windows.Setup(w => w.IsWindowVisible(It.IsAny<nint>())).Returns((nint window) => window != HiddenOwner);
        _windows.Setup(w => w.GetWindowThreadId(It.Is<nint>(h => h == Notepad || h == FindBox || h == HiddenOwner))).Returns(2002u);
        _inFront = FindBox;
    }

    private static string SentToDialog(string what) =>
        $"'Find and Replace' (notepad, handle {FindBox}), a dialog of the same application, was in front of window {Notepad}, so the " +
        $"{what} went to that dialog and window {Notepad} was not brought to the front. To send {what} to window {Notepad} itself, " +
        "bring it to the front with focus_window first.";

    [Fact]
    public async Task TypeText_WithWindowHandle_ADialogOfItsApplicationInFront_TypesIntoTheDialog_AndSaysSo()
    {
        // Arrange - the document is named, and the dialog the caller opened from it is in front
        ApplicationDialogInFront();
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("type_text", new Dictionary<string, object?>
        {
            ["text"] = "needle",
            ["method"] = "unicode",
            ["windowHandle"] = (long)Notepad
        }));

        // Assert - the dialog stays in front and gets the text; the result names it and says why
        payload.GetProperty("success").GetBoolean().Should().BeTrue();
        payload.GetProperty("charactersTyped").GetInt32().Should().Be(6);
        var receiving = payload.GetProperty("receivingWindow");
        receiving.GetProperty("handle").GetInt64().Should().Be(FindBox);
        receiving.GetProperty("title").GetString().Should().Be("Find and Replace");
        payload.GetProperty("foregroundAfter").GetProperty("handle").GetInt64().Should().Be(FindBox);
        payload.GetProperty("warning").GetString().Should().Be(SentToDialog("text"));
        _foreground.Verify(f => f.EnsureForeground(It.IsAny<nint>(), It.IsAny<int>()), Times.Never);
        _input.Verify(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()), Times.Once);
    }

    [Theory]
    [InlineData("press_keys", "alt+f esc")]
    [InlineData("send_keys", "%f{ESC}")]
    public async Task KeyTools_WithWindowHandle_ADialogOfItsApplicationInFront_SendTheKeysToTheDialog_AndSaySo(string tool, string keys)
    {
        // Arrange
        ApplicationDialogInFront();
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync(tool, new Dictionary<string, object?>
        {
            ["keys"] = keys,
            ["windowHandle"] = (long)Notepad
        }));

        // Assert
        payload.GetProperty("success").GetBoolean().Should().BeTrue();
        payload.GetProperty("keysSent").GetInt32().Should().Be(2);
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(FindBox);
        payload.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should()
            .Contain($"{KeyWarnings.SentToDialogInFront}: {SentToDialog("keys")}");
        _foreground.Verify(f => f.EnsureForeground(It.IsAny<nint>(), It.IsAny<int>()), Times.Never);
    }

    /// <summary>
    /// Find and Replace closes 30 ms after SendInput took an Esc, as an application does: some time after the call that
    /// sent the key returned. The document behind it comes to the front.
    /// </summary>
    private void TheDialogClosesOnEsc()
    {
        TimeSpan? closesIn = null;
        _input.Setup(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()))
            .Returns((IReadOnlyList<InputEvent> events) =>
            {
                if (_inFront == FindBox && events.Any(e => e.Code == 0x1B && (e.Flags & 0x0002) == 0))
                {
                    closesIn = TimeSpan.FromMilliseconds(30);
                }

                return (uint)events.Count;
            });
        _whileWaiting = waited =>
        {
            closesIn -= waited;
            if (closesIn <= TimeSpan.Zero)
            {
                _inFront = Notepad;
                closesIn = null;
            }
        };
    }

    private int KeysPressed(ushort virtualKey) => _input.Invocations
        .Where(i => i.Method.Name == nameof(INativeInputWrapper.SendInput))
        .SelectMany(i => (IReadOnlyList<InputEvent>)i.Arguments[0])
        .Count(e => e.Kind == InputEventKind.VirtualKey && e.Code == virtualKey && (e.Flags & 0x0002) == 0);

    [Theory]
    [InlineData("press_keys", "esc a")]
    [InlineData("send_keys", "{ESC}a")]
    public async Task KeyTools_WithWindowHandle_TheDialogOfItsApplicationClosesOnEsc_TheKeysAfterEscAreNotSentToTheWindowBehindIt(
        string tool, string keys)
    {
        // Arrange - roadmap M7.14, seen on Word: Esc closed Find and Replace, "a" was typed into the document, and the
        // result reported success with the dialog as receivingWindow
        ApplicationDialogInFront();
        TheDialogClosesOnEsc();
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync(tool, new Dictionary<string, object?>
        {
            ["keys"] = keys,
            ["windowHandle"] = (long)Notepad
        }));

        // Assert - not a success: one key went out, to the dialog; the document is in front now, and "a" was not sent
        payload.GetProperty("success").GetBoolean().Should().BeFalse();
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.TargetLostFocus));
        payload.GetProperty("keysSent").GetInt32().Should().Be(1);
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(FindBox);
        payload.GetProperty("foregroundAfter").GetProperty("handle").GetInt64().Should().Be(Notepad);
        payload.GetProperty("error").GetString().Should().Be(
            "Sending stopped after 1 of 2 keys, which went to 'Find and Replace' (notepad). The foreground " +
            $"window changed: 'Untitled - Notepad' (notepad, handle {Notepad}) is in front now, not 'Find and Replace' (notepad, " +
            $"handle {FindBox}) or a window it owns. Nothing more was sent. Check which window you mean, then send what is left " +
            "in a new call with its windowHandle.");
        payload.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should()
            .Contain($"{KeyWarnings.SentToDialogInFront}: {SentToDialog("keys")}");
        KeysPressed(0x1B).Should().Be(1);
        KeysPressed('A').Should().Be(0);
        _clock.GetTimestamp().Should().Be(TimeSpan.FromMilliseconds(30).Ticks, "the wait ends when the dialog is gone");
        _foreground.Verify(f => f.EnsureForeground(It.IsAny<nint>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task PressKeys_WithWindowHandle_TheDialogOfItsApplicationStaysOpenOnEsc_SendsEveryKeyToIt()
    {
        // Arrange - this dialog does not close on Esc
        ApplicationDialogInFront();
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("press_keys", new Dictionary<string, object?>
        {
            ["keys"] = "esc a",
            ["windowHandle"] = (long)Notepad
        }));

        // Assert - as before, after one bounded wait
        payload.GetProperty("success").GetBoolean().Should().BeTrue();
        payload.GetProperty("keysSent").GetInt32().Should().Be(2);
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(FindBox);
        KeysPressed('A').Should().Be(1);
        _clock.GetTimestamp().Should().Be(InputSimulationService.ReceiverCloseWait.Ticks);
    }

    [Fact]
    public async Task PressKeys_WithWindowHandle_IntoTheWindowItself_EscAndEnterAmongTheKeys_WaitsForNothing()
    {
        // Arrange - the ordinary case: the named window gets the keys, and nothing owns it
        _inFront = Terminal;
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("press_keys", new Dictionary<string, object?>
        {
            ["keys"] = "esc a enter b",
            ["windowHandle"] = (long)Notepad
        }));

        // Assert
        payload.GetProperty("success").GetBoolean().Should().BeTrue();
        payload.GetProperty("keysSent").GetInt32().Should().Be(4);
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(Notepad);
        _clock.GetTimestamp().Should().Be(0);
    }

    [Fact]
    public async Task RunSteps_AStepWhoseKeysStopWhenTheDialogCloses_FailsTheRunThere_AndTheStepsAfterItAreNotRun()
    {
        // Arrange - the run is on the document, Find and Replace is in front and closes on the first step's Esc
        ApplicationDialogInFront();
        TheDialogClosesOnEsc();
        _windowService.Setup(s => s.GetForegroundWindow()).Returns(() => _windowService.Object.GetWindowInfo(_inFront));
        await using var server = await StartServerAsync(runSteps: true);

        // Act
        var result = await server.CallToolAsync("run_steps", new Dictionary<string, object?>
        {
            ["window"] = new Dictionary<string, object?> { ["handle"] = (long)Notepad },
            ["steps"] = JsonSerializer.Deserialize<JsonElement>("""
                [
                  { "tool": "press_keys", "args": { "keys": "esc a" } },
                  { "tool": "type_text", "args": { "text": "needle", "method": "unicode" } }
                ]
                """)
        });

        // Assert - reported as any failed step: the run stops there with the step's own result
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().BeTrue(text);
        var run = JsonDocument.Parse(text).RootElement;
        run.GetProperty("stoppedBy").GetString().Should().Be("stepFailed");
        run.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.TargetLostFocus));
        var steps = run.GetProperty("steps");
        steps.EnumerateArray().Select(s => s.GetProperty("status").GetString()).Should().Equal("failed", "skipped");
        var stopped = steps[0].GetProperty("result");
        stopped.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.TargetLostFocus));
        stopped.GetProperty("keysSent").GetInt32().Should().Be(1);
        stopped.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(FindBox);
        KeysPressed('A').Should().Be(0);
        _input.Invocations.Where(i => i.Method.Name == nameof(INativeInputWrapper.SendInput))
            .SelectMany(i => (IReadOnlyList<InputEvent>)i.Arguments[0]).Should().NotContain(e => e.Kind == InputEventKind.Unicode);
    }

    [Theory]
    [InlineData("press_keys", "ctrl+w")]
    [InlineData("press_keys", "alt+f4")]
    [InlineData("send_keys", "^q")]
    [InlineData("press_keys", "a ctrl+w")] // later in the sequence: the keys before it are not sent either
    [InlineData("send_keys", "a^w")]
    public async Task KeyTools_WithWindowHandle_ADialogOfItsApplicationInFront_RefuseAChordThatClosesOrQuits(string tool, string keys)
    {
        // Arrange - windowHandle names the document; the chord would reach the dialog, which the caller did not name
        ApplicationDialogInFront();
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync(tool, new Dictionary<string, object?>
        {
            ["keys"] = keys,
            ["windowHandle"] = (long)Notepad
        }));

        // Assert - nothing is sent and nothing comes to the front
        payload.GetProperty("success").GetBoolean().Should().BeFalse();
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.DestructiveChordNeedsTarget));
        payload.GetProperty("error").GetString().Should().Contain("'Find and Replace'").And.Contain("Nothing was sent");
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(FindBox);
        payload.TryGetProperty("warnings", out _).Should().BeFalse("nothing went to the dialog");
        VerifyNothingSent();
        _foreground.Verify(f => f.EnsureForeground(It.IsAny<nint>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task TypeText_WithWindowHandle_TheDialogOfItsApplicationCloses_StopsAndStillSaysWhereTheTextWent()
    {
        // Arrange - the dialog goes away after the first batch, and the document comes to the front
        ApplicationDialogInFront();
        var batches = 0;
        _input.Setup(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()))
            .Returns((IReadOnlyList<InputEvent> events) =>
            {
                batches++;
                _inFront = Notepad;
                return (uint)events.Count;
            });
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("type_text", new Dictionary<string, object?>
        {
            ["text"] = "ab",
            ["method"] = "unicode",
            ["delayMs"] = 1,
            ["windowHandle"] = (long)Notepad
        }));

        // Assert - one receiving window for what was typed: the rest is not typed into the document
        payload.GetProperty("success").GetBoolean().Should().BeFalse();
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.TargetLostFocus));
        payload.GetProperty("charactersTyped").GetInt32().Should().Be(1);
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(FindBox);
        payload.GetProperty("warning").GetString().Should().Be(SentToDialog("text"));
        batches.Should().Be(1);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task TypeText_WithWindowHandle_ADialogOfItsApplicationInFront_APartlySentFirstBatch_StillSaysWhereItWent(
        uint inserted, bool warned)
    {
        // Arrange - SendInput takes only part of the first batch, so no character is counted as typed
        ApplicationDialogInFront();
        var batches = 0;
        _input.Setup(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()))
            .Returns((IReadOnlyList<InputEvent> events) => batches++ == 0 ? inserted : (uint)events.Count);
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync("type_text", new Dictionary<string, object?>
        {
            ["text"] = "needle",
            ["method"] = "unicode",
            ["windowHandle"] = (long)Notepad
        }));

        // Assert - one event in the dialog is input in the dialog; none is not
        payload.GetProperty("success").GetBoolean().Should().BeFalse();
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.SendInputFailed));
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(FindBox);
        if (warned)
        {
            payload.GetProperty("warning").GetString().Should().Be(SentToDialog("text"));
        }
        else
        {
            payload.TryGetProperty("warning", out _).Should().BeFalse("nothing went to the dialog");
        }
    }

    [Theory]
    [InlineData("press_keys", "alt+f esc", 1, true)]
    [InlineData("send_keys", "%f{ESC}", 1, true)]
    [InlineData("press_keys", "alt+f esc", 0, false)]
    [InlineData("send_keys", "%f{ESC}", 0, false)]
    public async Task KeyTools_WithWindowHandle_ADialogOfItsApplicationInFront_APartlySentFirstBatch_StillSaysWhereItWent(
        string tool, string keys, uint inserted, bool warned)
    {
        // Arrange
        ApplicationDialogInFront();
        var batches = 0;
        _input.Setup(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()))
            .Returns((IReadOnlyList<InputEvent> events) => batches++ == 0 ? inserted : (uint)events.Count);
        await using var server = await StartServerAsync();

        // Act
        var payload = ParsePayload(await server.CallToolAsync(tool, new Dictionary<string, object?>
        {
            ["keys"] = keys,
            ["windowHandle"] = (long)Notepad
        }));

        // Assert
        payload.GetProperty("success").GetBoolean().Should().BeFalse();
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(InputErrorCode.SendInputFailed));
        payload.GetProperty("keysSent").GetInt32().Should().Be(0);
        var warnings = payload.TryGetProperty("warnings", out var list) ? list.EnumerateArray().Select(w => w.GetString()).ToList() : [];
        warnings.Count(w => w == $"{KeyWarnings.SentToDialogInFront}: {SentToDialog("keys")}").Should().Be(warned ? 1 : 0);
    }

    /// <summary>A paste clipboard over a fake clipboard, for a server whose type_text can paste.</summary>
    private PasteClipboard PasteClipboardOver(FakeClipboardWrapper clipboard) =>
        new(clipboard, new ClipboardOrigin(clipboard, Permissive.Windows, new ManualClock(), Timeout.InfiniteTimeSpan), _windows.Object);

    [Theory]
    [InlineData("paste", 6)]
    [InlineData("auto", 250)]
    public async Task TypeText_WithWindowHandle_ADialogOfItsApplicationInFront_PastesIntoTheDialog_AndSaysSoOnce(string method, int length)
    {
        // Arrange - an empty clipboard, which is lent
        ApplicationDialogInFront();
        var clipboard = new FakeClipboardWrapper();
        await using var server = await StartServerAsync(pasteClipboard: PasteClipboardOver(clipboard));

        // Act
        var payload = ParsePayload(await server.CallToolAsync("type_text", new Dictionary<string, object?>
        {
            ["text"] = new string('x', length),
            ["method"] = method,
            ["windowHandle"] = (long)Notepad
        }));

        // Assert - Ctrl+V went to the dialog, and the warning is there once and alone
        payload.GetProperty("success").GetBoolean().Should().BeTrue(payload.ToString());
        payload.GetProperty("method").GetString().Should().Be("paste");
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(FindBox);
        payload.GetProperty("warning").GetString().Should().Be(SentToDialog("text"));
        clipboard.Replacements.Should().HaveCount(2, "the text was lent to the clipboard and what it held was put back");
        _input.Verify(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()), Times.Once);
        _foreground.Verify(f => f.EnsureForeground(It.IsAny<nint>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task TypeText_Auto_WithWindowHandle_ADialogOfItsApplicationInFront_TypedInsteadOfPasted_SaysBothOnce()
    {
        // Arrange - the clipboard holds an image, which is never replaced: auto types the text
        ApplicationDialogInFront();
        var clipboard = new FakeClipboardWrapper();
        clipboard.UserCopies("caption");
        clipboard.OtherFormats = true;
        await using var server = await StartServerAsync(pasteClipboard: PasteClipboardOver(clipboard));

        // Act
        var payload = ParsePayload(await server.CallToolAsync("type_text", new Dictionary<string, object?>
        {
            ["text"] = new string('x', 250),
            ["method"] = "auto",
            ["windowHandle"] = (long)Notepad
        }));

        // Assert - why it was typed, then where it went
        payload.GetProperty("success").GetBoolean().Should().BeTrue(payload.ToString());
        payload.GetProperty("method").GetString().Should().Be("unicode");
        payload.GetProperty("charactersTyped").GetInt32().Should().Be(250);
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(FindBox);
        var warning = payload.GetProperty("warning").GetString()!;
        warning.Should().StartWith("Typed instead of pasted:").And.EndWith(SentToDialog("text"));
        warning.Split("a dialog of the same application").Should().HaveCount(2, "the dialog is named once");
        clipboard.Replacements.Should().BeEmpty();
    }

    /// <summary>A read of <paramref name="window"/> that observe 'changes' can compare: one button, its states read.</summary>
    /// <param name="button">The button's name.</param>
    private DesktopState StateOf(nint window, string button = "Find Next") =>
        new(true, window, _windowService.Object.GetWindowInfo(window)!.Title, new DesktopWindow(_inFront, "in front", "notepad", NotepadPid),
            SessionLockState.Unlocked, null, null, new DesktopInputState(false), null, null, null,
            new DesktopElements($"w1e1 Button '{button}' @10,40 80x24", 1, false, null, ElementSearchScope.Window)
            {
                Stamps = [new ElementStamp()]
            }, null, [new DesktopStateError("focus", "ElementNotFound", "No element has keyboard focus.")], 9);

    /// <summary>A desktop state service whose reads are of the window asked for (the window in front without one), listed in <paramref name="read"/>.</summary>
    /// <param name="button">The name of a window's button at the time of the read; null for one that never changes.</param>
    private IDesktopStateService DesktopStateReads(List<nint?> read, Func<nint, string>? button = null)
    {
        var desktopState = new Mock<IDesktopStateService>();
        desktopState.Setup(s => s.GetStateAsync(It.IsAny<DesktopStateRequest>(), It.IsAny<CancellationToken>()))
            .Callback((DesktopStateRequest request, CancellationToken _) => read.Add(request.Window))
            .ReturnsAsync((DesktopStateRequest request, CancellationToken _) =>
            {
                var window = request.Window ?? _inFront;
                return new DesktopStateSnapshot(button == null ? StateOf(window) : StateOf(window, button(window)), null);
            });
        return desktopState.Object;
    }

    [Theory]
    [InlineData("type_text", "text", "needle")]
    [InlineData("press_keys", "keys", "alt+f esc")]
    [InlineData("send_keys", "keys", "%f{ESC}")]
    public async Task KeyboardTools_ObserveChanges_ADialogOfTheTargetsApplicationInFront_ReadTheDialog_AndNeverSayUnchanged(
        string tool, string parameter, string value)
    {
        // Arrange - nothing the reads return ever differs: compared, the target window would be "changed: false"
        ApplicationDialogInFront();
        var read = new List<nint?>();
        await using var server = await StartServerAsync(desktopState: DesktopStateReads(read));

        // Act
        var payload = ParsePayload(await server.CallToolAsync(tool, new Dictionary<string, object?>
        {
            [parameter] = value,
            ["windowHandle"] = (long)Notepad,
            ["observe"] = "changes"
        }));

        // Assert - the read before was of the target, so nothing is compared: the dialog is read after the keys instead
        payload.GetProperty("success").GetBoolean().Should().BeTrue(payload.ToString());
        payload.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(FindBox);
        var changes = payload.GetProperty("changes");
        (changes.TryGetProperty("changed", out var changed) && changed.ValueKind != JsonValueKind.Null).Should().BeFalse("changed is null, not false");
        changes.GetProperty("windowHandle").GetInt64().Should().Be(FindBox);
        changes.GetProperty("warning").GetString().Should().Contain("went to a dialog of the same application")
            .And.EndWith("Observed is the read after it.");
        payload.GetProperty("observed").GetProperty("windowHandle").GetInt64().Should().Be(FindBox);
        read.Should().Equal(Notepad, FindBox);
    }

    [Fact]
    public async Task TypeText_ObserveState_ADialogOfTheTargetsApplicationInFront_ObservesTheDialog()
    {
        // Arrange
        ApplicationDialogInFront();
        var read = new List<nint?>();
        await using var server = await StartServerAsync(desktopState: DesktopStateReads(read));

        // Act
        var payload = ParsePayload(await server.CallToolAsync("type_text", new Dictionary<string, object?>
        {
            ["text"] = "needle",
            ["method"] = "unicode",
            ["windowHandle"] = (long)Notepad,
            ["observe"] = "state"
        }));

        // Assert
        payload.GetProperty("observed").GetProperty("windowHandle").GetInt64().Should().Be(FindBox);
        read.Should().Equal(FindBox);
    }

    [Fact]
    public async Task TypeText_ObserveChanges_TargetInFront_StillComparesTheTarget()
    {
        // Arrange - no dialog: the named window gets the text and is compared, as always
        _inFront = Notepad;
        var read = new List<nint?>();
        await using var server = await StartServerAsync(desktopState: DesktopStateReads(read));

        // Act
        var payload = ParsePayload(await server.CallToolAsync("type_text", new Dictionary<string, object?>
        {
            ["text"] = "needle",
            ["method"] = "unicode",
            ["windowHandle"] = (long)Notepad,
            ["observe"] = "changes"
        }));

        // Assert
        var changes = payload.GetProperty("changes");
        changes.GetProperty("changed").GetBoolean().Should().BeFalse();
        changes.GetProperty("windowHandle").GetInt64().Should().Be(Notepad);
        read.Should().OnlyContain(window => window == Notepad);
    }

    [Fact]
    public async Task RunSteps_StepsThatNameNoWindow_ADialogOfTheRunsWindowsApplicationInFront_GoToTheDialog_AndSaySo()
    {
        // Arrange - the run is on the document; its steps name no window, so each gets the document as windowHandle
        ApplicationDialogInFront();
        _windowService.Setup(s => s.GetForegroundWindow()).Returns(() => _windowService.Object.GetWindowInfo(_inFront));
        await using var server = await StartServerAsync(runSteps: true);

        // Act
        var result = await server.CallToolAsync("run_steps", new Dictionary<string, object?>
        {
            ["window"] = new Dictionary<string, object?> { ["handle"] = (long)Notepad },
            ["steps"] = JsonSerializer.Deserialize<JsonElement>("""
                [
                  { "tool": "type_text", "args": { "text": "needle", "method": "unicode" } },
                  { "tool": "press_keys", "args": { "keys": "alt+f esc" } }
                ]
                """)
        });

        // Assert - both steps reach the dialog, each says so (the last step in its result, which the run returns), and the
        // document is never brought to the front
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        var steps = JsonDocument.Parse(text).RootElement.GetProperty("steps");
        steps.GetArrayLength().Should().Be(2);
        steps[0].GetProperty("status").GetString().Should().Be("ok");
        steps[0].GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should().Equal(SentToDialog("text"));
        steps[1].GetProperty("status").GetString().Should().Be("ok");
        var last = steps[1].GetProperty("result");
        last.GetProperty("keysSent").GetInt32().Should().Be(2);
        last.GetProperty("receivingWindow").GetProperty("handle").GetInt64().Should().Be(FindBox);
        last.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should()
            .Contain($"{KeyWarnings.SentToDialogInFront}: {SentToDialog("keys")}");
        _foreground.Verify(f => f.EnsureForeground(It.IsAny<nint>(), It.IsAny<int>()), Times.Never);
        _inFront.Should().Be(FindBox);
    }

    /// <summary>
    /// What run_steps reads of the windows for its own observe: the window in front, and whether a window is still one.
    /// </summary>
    private void RunStepsReadsTheWindows()
    {
        _windowService.Setup(s => s.GetForegroundWindow()).Returns(() => _windowService.Object.GetWindowInfo(_inFront));
        _windowService.Setup(s => s.IsValidWindow(It.IsAny<nint>())).Returns((nint window) => _windows.Object.IsWindow(window));
    }

    /// <summary>The dialog closes, and the document it was over comes to the front.</summary>
    private void FindBoxCloses()
    {
        _windows.Setup(w => w.IsWindow(FindBox)).Returns(false);
        _windowService.Setup(s => s.GetWindowInfo(FindBox)).Returns((WindowInfo?)null);
        _inFront = Notepad;
    }

    /// <summary>What happens when the nth batch of input (counted from 1) has been sent.</summary>
    private void AfterBatch(int nth, Action then)
    {
        var batches = 0;
        _input.Setup(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()))
            .Returns((IReadOnlyList<InputEvent> events) =>
            {
                if (++batches == nth)
                {
                    then();
                }

                return (uint)events.Count;
            });
    }

    private const string TextThenKeys = """
        [
          { "tool": "type_text", "args": { "text": "needle", "method": "unicode" } },
          { "tool": "press_keys", "args": { "keys": "tab" } }
        ]
        """;

    /// <summary>A run of <paramref name="steps"/> on the document with <paramref name="observe"/>, which must not be an error.</summary>
    private static async Task<JsonElement> RunOnNotepadAsync(InProcessMcpServer server, string observe, string steps)
    {
        var result = await server.CallToolAsync("run_steps", new Dictionary<string, object?>
        {
            ["window"] = new Dictionary<string, object?> { ["handle"] = (long)Notepad },
            ["steps"] = JsonSerializer.Deserialize<JsonElement>(steps),
            ["observe"] = observe
        });
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        return JsonDocument.Parse(text).RootElement;
    }

    private static bool IsNullOrAbsent(JsonElement of, string property) =>
        !of.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null;

    private static readonly string FindBoxName = $"'Find and Replace' (notepad, handle {FindBox})";

    [Fact]
    public async Task RunSteps_ObserveChanges_ADialogInFrontBeforeTheRun_NeverSaysUnchanged_AndObservesTheDialog()
    {
        // Arrange (backlog M7.13) - every step's input goes to the dialog, and nothing the reads return ever differs:
        // compared alone, the run's window would be "changed: false"
        ApplicationDialogInFront();
        RunStepsReadsTheWindows();
        var read = new List<nint?>();
        await using var server = await StartServerAsync(runSteps: true, desktopState: DesktopStateReads(read));

        // Act
        var payload = await RunOnNotepadAsync(server, "changes", TextThenKeys);

        // Assert - the run's window is compared as always, but changed is null, the note names the dialog, and the dialog
        // is what the run observed
        payload.GetProperty("ran").GetInt32().Should().Be(2, payload.ToString());
        var changes = payload.GetProperty("changes");
        IsNullOrAbsent(changes, "changed").Should().BeTrue("changed is null, not false");
        changes.GetProperty("windowHandle").GetInt64().Should().Be(Notepad);
        changes.GetProperty("warning").GetString().Should().StartWith("changed is null: input of the run went to " + FindBoxName)
            .And.Contain("a dialog of the same application").And.EndWith("Observed is that dialog after the run.");
        payload.GetProperty("observed").GetProperty("windowHandle").GetInt64().Should().Be(FindBox);
        read.Should().Equal(Notepad, Notepad, Notepad, FindBox);
    }

    [Fact]
    public async Task RunSteps_ObserveChanges_ADialogThatOpensDuringTheRun_ComparesWithTheDialog_AsAnyWindowThatCameToTheFront()
    {
        // Arrange - the document is in front; the first step's keys open the dialog, which gets the second step's text
        ApplicationDialogInFront();
        _inFront = Notepad;
        RunStepsReadsTheWindows();
        AfterBatch(1, () => _inFront = FindBox);
        var read = new List<nint?>();
        await using var server = await StartServerAsync(runSteps: true, desktopState: DesktopStateReads(read));

        // Act
        var payload = await RunOnNotepadAsync(server, "changes", """
            [
              { "tool": "press_keys", "args": { "keys": "ctrl+h" } },
              { "tool": "type_text", "args": { "text": "needle", "method": "unicode" } }
            ]
            """);

        // Assert - the comparison read the dialog itself, so it needs no note and no second read of the dialog
        payload.GetProperty("ran").GetInt32().Should().Be(2, payload.ToString());
        payload.GetProperty("steps")[1].GetProperty("result").GetProperty("warning").GetString().Should().Be(SentToDialog("text"));
        var changes = payload.GetProperty("changes");
        changes.GetProperty("changed").GetBoolean().Should().BeTrue();
        changes.GetProperty("windowHandle").GetInt64().Should().Be(FindBox);
        changes.GetProperty("windowWas").GetInt64().Should().Be(Notepad);
        changes.GetProperty("added").GetString().Should().Contain("Find Next");
        IsNullOrAbsent(changes, "warning").Should().BeTrue();
        read.Should().Equal(Notepad, Notepad, null);
    }

    [Fact]
    public async Task RunSteps_ObserveChanges_ADialogThatOpensAndClosesDuringTheRun_NeverSaysUnchanged()
    {
        // Arrange - the keys open the dialog, the text goes to it and the last key closes it: the run's window reads the
        // same before and after
        ApplicationDialogInFront();
        _inFront = Notepad;
        RunStepsReadsTheWindows();
        var batches = 0;
        _input.Setup(i => i.SendInput(It.IsAny<IReadOnlyList<InputEvent>>()))
            .Returns((IReadOnlyList<InputEvent> events) =>
            {
                batches++;
                if (batches == 1)
                {
                    _inFront = FindBox;
                }
                else if (batches == 3)
                {
                    FindBoxCloses();
                }

                return (uint)events.Count;
            });
        var read = new List<nint?>();
        await using var server = await StartServerAsync(runSteps: true, desktopState: DesktopStateReads(read));

        // Act
        var payload = await RunOnNotepadAsync(server, "changes", """
            [
              { "tool": "press_keys", "args": { "keys": "ctrl+h" } },
              { "tool": "type_text", "args": { "text": "needle", "method": "unicode" } },
              { "tool": "press_keys", "args": { "keys": "enter" } }
            ]
            """);

        // Assert - nothing is left to read of the dialog, and the run's window is not said to be unchanged
        payload.GetProperty("ran").GetInt32().Should().Be(3, payload.ToString());
        batches.Should().Be(3);
        var changes = payload.GetProperty("changes");
        IsNullOrAbsent(changes, "changed").Should().BeTrue("changed is null, not false");
        changes.GetProperty("windowHandle").GetInt64().Should().Be(Notepad);
        changes.GetProperty("warning").GetString().Should().StartWith("changed is null: input of the run went to " + FindBoxName)
            .And.EndWith("That dialog is closed now.");
        payload.TryGetProperty("observed", out _).Should().BeFalse("the dialog has closed");
        read.Should().OnlyContain(window => window == Notepad);
    }

    [Fact]
    public async Task RunSteps_ObserveChanges_TheRunsWindowChangedAndAStepWentToADialog_KeepsTheChanges_AndNamesTheDialog()
    {
        // Arrange - the dialog gets the input, and the document behind it shows a change too (a search hit, say)
        ApplicationDialogInFront();
        RunStepsReadsTheWindows();
        var sent = false;
        AfterBatch(1, () => sent = true);
        var read = new List<nint?>();
        await using var server = await StartServerAsync(runSteps: true,
            desktopState: DesktopStateReads(read, window => window == Notepad && sent ? "Replace" : "Find Next"));

        // Act
        var payload = await RunOnNotepadAsync(server, "changes", TextThenKeys);

        // Assert - the window's own changes stand, with a note that they are not the dialog's; the dialog is observed
        var changes = payload.GetProperty("changes");
        changes.GetProperty("changed").GetBoolean().Should().BeTrue(payload.ToString());
        changes.GetProperty("windowHandle").GetInt64().Should().Be(Notepad);
        changes.GetProperty("updated").GetString().Should().Contain("'Replace'").And.Contain("was 'Find Next'");
        changes.GetProperty("warning").GetString().Should().StartWith($"The changes are of window {Notepad} only: input of the run went to " + FindBoxName)
            .And.EndWith("Observed is that dialog after the run.");
        payload.GetProperty("observed").GetProperty("windowHandle").GetInt64().Should().Be(FindBox);
        read.Should().Equal(Notepad, Notepad, FindBox);
    }

    [Fact]
    public async Task RunSteps_ObserveChanges_TheDialogClosedBeforeTheEnd_ComparesTheRunsWindow_AndSaysTheDialogIsClosed()
    {
        // Arrange - the dialog is in front before the run and gets both steps; the second step's key closes it
        ApplicationDialogInFront();
        RunStepsReadsTheWindows();
        AfterBatch(2, FindBoxCloses);
        var read = new List<nint?>();
        await using var server = await StartServerAsync(runSteps: true, desktopState: DesktopStateReads(read));

        // Act
        var payload = await RunOnNotepadAsync(server, "changes", """
            [
              { "tool": "type_text", "args": { "text": "needle", "method": "unicode" } },
              { "tool": "press_keys", "args": { "keys": "enter" } }
            ]
            """);

        // Assert - the run's window is read as today (it came to the front, which is a change), the note names the dialog
        // that got the input, and nothing is read of a dialog that is gone
        payload.GetProperty("ran").GetInt32().Should().Be(2, payload.ToString());
        var changes = payload.GetProperty("changes");
        changes.GetProperty("changed").GetBoolean().Should().BeTrue();
        changes.GetProperty("windowHandle").GetInt64().Should().Be(Notepad);
        changes.GetProperty("foreground").GetProperty("handle").GetInt64().Should().Be(Notepad);
        changes.GetProperty("warning").GetString().Should().StartWith($"The changes are of window {Notepad} only: input of the run went to " + FindBoxName)
            .And.EndWith("That dialog is closed now.");
        payload.TryGetProperty("observed", out _).Should().BeFalse("the dialog has closed");
        read.Should().Equal(Notepad, Notepad);
    }

    [Fact]
    public async Task RunSteps_ObserveChanges_NoDialog_ComparesTheRunsWindow_AsBefore()
    {
        // Arrange - the run's window is in front and gets every step
        _inFront = Notepad;
        RunStepsReadsTheWindows();
        var read = new List<nint?>();
        await using var server = await StartServerAsync(runSteps: true, desktopState: DesktopStateReads(read));

        // Act
        var payload = await RunOnNotepadAsync(server, "changes", TextThenKeys);

        // Assert - changed false after a second look, no note and no observed
        payload.GetProperty("ran").GetInt32().Should().Be(2, payload.ToString());
        var changes = payload.GetProperty("changes");
        changes.GetProperty("changed").GetBoolean().Should().BeFalse();
        changes.GetProperty("windowHandle").GetInt64().Should().Be(Notepad);
        IsNullOrAbsent(changes, "warning").Should().BeTrue();
        payload.TryGetProperty("observed", out _).Should().BeFalse();
        IsNullOrAbsent(payload, "warning").Should().BeTrue();
        read.Should().Equal(Notepad, Notepad, Notepad);
    }

    [Fact]
    public async Task RunSteps_ObserveState_ADialogThatGotTheInputAndIsStillOpen_ObservesTheDialog_AndSaysSo()
    {
        // Arrange
        ApplicationDialogInFront();
        RunStepsReadsTheWindows();
        var read = new List<nint?>();
        await using var server = await StartServerAsync(runSteps: true, desktopState: DesktopStateReads(read));

        // Act
        var payload = await RunOnNotepadAsync(server, "state", TextThenKeys);

        // Assert - one read, of the dialog, as a single call's observe reads it
        payload.GetProperty("observed").GetProperty("windowHandle").GetInt64().Should().Be(FindBox);
        payload.GetProperty("warning").GetString().Should().Be(
            $"observed is {FindBoxName}, the dialog of the same application that input of the run went to, not window {Notepad}.");
        read.Should().Equal(FindBox);
    }

    [Fact]
    public async Task RunSteps_ObserveState_TheDialogClosedBeforeTheEnd_ObservesTheRunsWindow()
    {
        // Arrange
        ApplicationDialogInFront();
        RunStepsReadsTheWindows();
        AfterBatch(2, FindBoxCloses);
        var read = new List<nint?>();
        await using var server = await StartServerAsync(runSteps: true, desktopState: DesktopStateReads(read));

        // Act
        var payload = await RunOnNotepadAsync(server, "state", """
            [
              { "tool": "type_text", "args": { "text": "needle", "method": "unicode" } },
              { "tool": "press_keys", "args": { "keys": "enter" } }
            ]
            """);

        // Assert
        payload.GetProperty("ran").GetInt32().Should().Be(2, payload.ToString());
        payload.GetProperty("observed").GetProperty("windowHandle").GetInt64().Should().Be(Notepad);
        IsNullOrAbsent(payload, "warning").Should().BeTrue();
        read.Should().Equal(Notepad);
    }

    [Fact]
    public async Task RunSteps_ObserveState_NoDialog_ObservesTheRunsWindow_AsBefore()
    {
        // Arrange
        _inFront = Notepad;
        RunStepsReadsTheWindows();
        var read = new List<nint?>();
        await using var server = await StartServerAsync(runSteps: true, desktopState: DesktopStateReads(read));

        // Act
        var payload = await RunOnNotepadAsync(server, "state", TextThenKeys);

        // Assert
        payload.GetProperty("observed").GetProperty("windowHandle").GetInt64().Should().Be(Notepad);
        IsNullOrAbsent(payload, "warning").Should().BeTrue();
        read.Should().Equal(Notepad);
    }
}
