using System.Text.Json;
using Helmsman.Infrastructure;
using Helmsman.Tools;

namespace Helmsman.Tests.Unit.Services;

/// <summary>
/// element_action's service (roadmap M3.6) over an in-memory UI Automation tree, the real element registry, an inline action
/// runner and mocked guard, input, activation and window probe: the checks before an action, the pattern each action uses,
/// the state before and after, the mouse and keyboard paths through the guarded input service only, a pending modal, and that a
/// password value is never read or returned. Nothing acts on a real element or sends input.
/// </summary>
public sealed class ElementActionServiceTests : IDisposable
{
    private static readonly nint Handle = 0x5100;
    private const int Pid = 4242;
    private static readonly WindowSummary Main = new(Handle, "Main", "app", Pid);

    private readonly FakeUiaTree _tree = new();
    private readonly InlineUiaWorker _worker = new();
    private readonly Mock<INativeWindowWrapper> _windows = new();
    private readonly ElementRegistry _registry;
    private readonly Mock<IInputTargetGuard> _guard = new();
    private readonly InputSession _session = new(new FakeInputWrapper());
    private readonly InlineActionRunner _runner = new();
    private readonly Mock<IAppWindowProbe> _probe = new();
    private readonly Mock<IInputSimulationService> _input = new(MockBehavior.Strict);
    private readonly Mock<IForegroundService> _foreground = new();
    private readonly Mock<IClipboardService> _clipboard = new();
    private readonly FakeUiaNode _window;

    public ElementActionServiceTests()
    {
        _windows.Setup(w => w.IsWindow(Handle)).Returns(true);
        _windows.Setup(w => w.GetWindowThreadProcessId(Handle)).Returns((uint)Pid);
        _windows.Setup(w => w.RespondsWithin(It.IsAny<nint>(), It.IsAny<uint>())).Returns(true);
        _windows.Setup(w => w.GetClassName(Handle)).Returns("AppWindow");
        _windows.Setup(w => w.GetAncestor(It.IsAny<nint>(), WindowAncestor.Root)).Returns(Handle);
        _registry = new ElementRegistry(_tree, _worker, _windows.Object, 1000, firstWindowNumber: 1, TimeProvider.System);
        _window = new FakeUiaNode("Window", "Main") { ProcessId = Pid, NativeWindowHandle = Handle, OtherPatterns = UiaPatterns.Window };
        _tree.WithWindow(Handle, _window);

        _guard.Setup(g => g.CheckTarget(It.IsAny<InputTarget>()))
            .Returns((InputTarget target) => InputGuardResult.Allow(target, Handle, Main, Handle));
        _guard.Setup(g => g.CheckElementWindow(It.IsAny<InputTarget>(), It.IsAny<nint>()))
            .Returns((InputTarget target, nint window) => InputGuardResult.Allow(target, window, Main, Handle));
        _probe.Setup(p => p.Snapshot(It.IsAny<IReadOnlyCollection<int>>()))
            .Returns((IReadOnlyCollection<int> ids) => new AppWindowSnapshot(ids.ToHashSet(), new HashSet<nint> { Handle }));
        _probe.Setup(p => p.OpenedSince(It.IsAny<AppWindowSnapshot>())).Returns(AppWindowsOpened.None);
        _foreground.Setup(f => f.EnsureForeground(Handle, It.IsAny<int>())).Returns(new FocusOutcome { Target = Handle, IsForeground = true });
    }

    public void Dispose() => _session.Dispose();

    /// <summary>
    /// The toggle wait's clock: its sleeps move it by exactly the poll interval, so how many reads a toggle waits for never
    /// depends on the system timer or on the load of the test run.
    /// </summary>
    private readonly ManualClock _clock = new();

    /// <param name="toggleStatePoll">How often a toggle reads the state while it waits for it to change (1 ms by default);
    /// it waits 30 ms of <see cref="_clock"/> at most, so a box that never changes fails fast.</param>
    private ElementActionService CreateSut(ToolsetSelection? toolsets = null, TimeSpan? toggleStatePoll = null, IUiaWorker? worker = null,
        ICaptureFreshness? captureFreshness = null) => new(
        _tree, worker ?? _worker, _registry, _guard.Object, _session, _runner, _probe.Object, _input.Object, _foreground.Object,
        _windows.Object, _clipboard.Object, toolsets, captureFreshness)
    {
        SettleDelay = TimeSpan.Zero,
        GateTimeout = TimeSpan.FromSeconds(10),
        ToggleStateWait = TimeSpan.FromMilliseconds(30),
        ToggleStatePoll = toggleStatePoll ?? TimeSpan.FromMilliseconds(1),
        Clock = _clock,
        Sleep = _clock.Advance
    };

    /// <summary>Puts <paramref name="node"/> in the window and gives it a ref, as a read tool would.</summary>
    private string RefOf(FakeUiaNode node, FakeUiaNode? parent = null)
    {
        // An element names its process, as UI Automation reports it: the application's unless the test says otherwise
        if (node.ProcessId == 0)
        {
            node.ProcessId = Pid;
        }

        (parent ?? _window).With(node);
        return _registry.Register(Handle, _tree.ReadElement(node), new ElementOrigin(_registry.NextGeneration()))!;
    }

    /// <summary>Makes <paramref name="handle"/> another top-level window of the application, as a popup it opened is.</summary>
    private void AppWindow(nint handle)
    {
        _windows.Setup(w => w.IsWindow(handle)).Returns(true);
        _windows.Setup(w => w.GetWindowThreadProcessId(handle)).Returns((uint)Pid);
    }

    private Task<ElementActionResult> ActAsync(
        string elementRef, ElementActionKind action, string? value = null, ElementValueMode mode = ElementValueMode.Value,
        ElementScrollDirection? direction = null, ElementActionFallback fallback = ElementActionFallback.None) =>
        CreateSut().ActAsync(new ElementActionRequest(elementRef, action, value, mode, direction, Fallback: fallback));

    private static FakeUiaNode Button(string name, FakeInvokePattern? invoke = null)
    {
        var button = new FakeUiaNode("Button", name) { ActionPatterns = ["Invoke"], ProcessId = Pid, Bounds = new UiaRect(100, 200, 80, 24) };
        return button.WithPattern<IUiaInvokePattern>(invoke ?? new FakeInvokePattern());
    }

    private static FakeUiaNode CheckBox(FakeCyclingTogglePattern toggle) =>
        new FakeUiaNode("CheckBox", "Wrap lines") { ActionPatterns = ["Toggle"], ProcessId = Pid }.WithPattern<IUiaTogglePattern>(toggle);

    private static FakeUiaNode Edit(IUiaValuePattern value, bool password = false) =>
        new FakeUiaNode("Edit", "Name") { ActionPatterns = ["Value"], ProcessId = Pid, IsPassword = password, IsKeyboardFocusable = true }
            .WithPattern(value);

    #region The checks before an action

    [Fact]
    public async Task AnAction_WhoseTimeRanOutBeforeTheElementWasRead_SaysTheApplicationWasNotAsked_AndDoesNothing()
    {
        // Arrange - the call's deadline passed before the read of the element was asked for: the worker starts none
        var invoke = new FakeInvokePattern();
        var save = RefOf(Button("Save", invoke));
        var worker = new ExpiringUiaWorker { Expired = true };

        // Act
        var result = await CreateSut(worker: worker).ActAsync(new ElementActionRequest(save, ElementActionKind.Invoke));

        // Assert - nothing blames the application, which was never asked, and the call says what to do
        worker.ExpiredCalls.Should().Be(1);
        result.ErrorCode.Should().Be("OperationTimedOut");
        result.Error.Should().Contain("was not asked").And.Contain("larger timeoutMs").And.Contain("Nothing more was done")
            .And.NotContain("did not answer");
        invoke.Invokes.Should().Be(0);
    }

    [Fact]
    public async Task Invoke_ThroughTheInvokePattern_ReportsTheMethodAndTheStateBeforeAndAfter()
    {
        // Arrange
        var invoke = new FakeInvokePattern();
        var save = RefOf(Button("Save", invoke));

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Action.Should().Be("invoke");
        result.Ref.Should().Be(save);
        result.WindowHandle.Should().Be(Handle);
        result.Status.Should().Be(ElementActionStatus.Done);
        result.Method.Should().Be(ElementActionMethod.Invoke);
        result.Before!.Name.Should().Be("Save");
        result.After!.IsEnabled.Should().BeTrue();
        result.OutcomeVerified.Should().BeNull("an invoke has no state to read back");
        invoke.Invokes.Should().Be(1);
        _runner.Runs.Should().Be(1, "every pattern action runs on the action runner, never on the read worker");
    }

    [Fact]
    public async Task AWindowTheTargetChecksRefuse_IsNotRead_AndNothingIsDone()
    {
        // Arrange - the user's policy denies the app (a password manager)
        var invoke = new FakeInvokePattern();
        var save = RefOf(Button("Save", invoke));
        _guard.Setup(g => g.CheckTarget(It.IsAny<InputTarget>())).Returns((InputTarget target) =>
            InputGuardResult.Refuse(InputErrorCode.TargetDeniedByPolicy, "Denied by the policy.", target));
        var readsBefore = _tree.Reads.Count;

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("TargetDeniedByPolicy");
        invoke.Invokes.Should().Be(0);
        _tree.Reads.Count.Should().Be(readsBefore, "the element is not even read");
    }

    [Fact]
    public async Task TheTargetChecks_GetTheElementsWindow_WithAllowHostTarget()
    {
        // Arrange
        var save = RefOf(Button("Save"));

        // Act
        await CreateSut().ActAsync(new ElementActionRequest(save, ElementActionKind.Invoke, AllowHostTarget: true));

        // Assert - before the read, and again right before the pattern call
        _guard.Verify(g => g.CheckTarget(InputTarget.Window(Handle, true)), Times.Exactly(2));
        _guard.Verify(g => g.CheckTarget(InputTarget.Window(Handle, false)), Times.Never);
    }

    [Fact]
    public async Task AModalDialogThatOpensWhileTheElementIsRead_StopsThePatternCall_BlockedByModal()
    {
        // Arrange - the window passes its checks before the read; a slow read later, a modal dialog has disabled it (BM_CLICK on
        // a child button of a disabled window would still click it)
        var invoke = new FakeInvokePattern();
        var save = RefOf(Button("Save", invoke));
        _guard.SetupSequence(g => g.CheckTarget(It.IsAny<InputTarget>()))
            .Returns(InputGuardResult.Allow(InputTarget.Window(Handle, false), Handle, Main, Handle))
            .Returns(InputGuardResult.Refuse(InputErrorCode.BlockedByModal, "Window 20736 is disabled by its modal dialog.",
                InputTarget.Window(Handle, false)));

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("BlockedByModal");
        result.Error.Should().Contain("modal dialog");
        invoke.Invokes.Should().Be(0);
        _runner.Runs.Should().Be(0);
    }

    [Fact]
    public async Task AModalDialogThatOpensWhileTheElementIsRead_StopsTheFocusCall_BlockedByModal()
    {
        // Arrange
        var field = new FakeUiaNode("Edit", "Name") { ProcessId = Pid, IsKeyboardFocusable = true };
        var fieldRef = RefOf(field);
        _guard.SetupSequence(g => g.CheckTarget(It.IsAny<InputTarget>()))
            .Returns(InputGuardResult.Allow(InputTarget.Window(Handle, false), Handle, Main, Handle))
            .Returns(InputGuardResult.Refuse(InputErrorCode.BlockedByModal, "Window 20736 is disabled by its modal dialog.",
                InputTarget.Window(Handle, false)));

        // Act
        var result = await ActAsync(fieldRef, ElementActionKind.Focus);

        // Assert
        result.ErrorCode.Should().Be("BlockedByModal");
        _tree.Reads.Should().NotContain("SetFocus:Name");
        _runner.Runs.Should().Be(0);
    }

    [Fact]
    public async Task WhileInputIsPaused_NothingIsReadOrDone()
    {
        // Arrange
        var invoke = new FakeInvokePattern();
        var save = RefOf(Button("Save", invoke));
        _session.Pause(InputControlSources.Hotkey);
        var readsBefore = _tree.Reads.Count;

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.ErrorCode.Should().Be("PausedByUser");
        invoke.Invokes.Should().Be(0);
        _tree.Reads.Count.Should().Be(readsBefore);
        _guard.Verify(g => g.CheckTarget(It.IsAny<InputTarget>()), Times.Never);
    }

    [Fact]
    public async Task APauseWhileTheElementIsRead_StopsTheCall_BeforeItActs()
    {
        // Arrange - the user presses the pause hotkey while a slow provider answers the read
        var invoke = new FakeInvokePattern();
        var button = Button("Save", invoke);
        var save = RefOf(button);
        button.OnRead = () => _session.Pause(InputControlSources.Hotkey);

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.ErrorCode.Should().Be("PausedByUser");
        invoke.Invokes.Should().Be(0);
        _runner.Runs.Should().Be(0);
    }

    [Fact]
    public async Task AnElementOfAnotherProcess_HasItsOwnWindowChecked_AndIsRefusedWhenThePolicyDeniesIt()
    {
        // Arrange - a child window of a password manager inside the ref's window
        const nint vault = 0x5400;
        const int vaultPid = 7070;
        _windows.Setup(w => w.GetWindowThreadProcessId(vault)).Returns((uint)vaultPid);
        var host = new FakeUiaNode("Pane", "Vault") { NativeWindowHandle = vault, ProcessId = vaultPid };
        _window.With(host);
        var invoke = new FakeInvokePattern();
        var value = new FakeValuePattern("secret-otp");
        var reveal = new FakeUiaNode("Button", "Reveal 492-731") { ActionPatterns = ["Invoke", "Value"], ProcessId = vaultPid }
            .WithPattern<IUiaInvokePattern>(invoke)
            .WithPattern<IUiaValuePattern>(value);
        var revealRef = RefOf(reveal, host);
        _guard.Setup(g => g.CheckElementWindow(It.IsAny<InputTarget>(), vault)).Returns((InputTarget target, nint _) =>
            InputGuardResult.Refuse(InputErrorCode.TargetDeniedByPolicy, "Denied by the policy.", target));

        // Act
        var result = await ActAsync(revealRef, ElementActionKind.Invoke);

        // Assert - refused before its state is read: neither its name nor its value comes back
        result.ErrorCode.Should().Be("TargetDeniedByPolicy");
        invoke.Invokes.Should().Be(0);
        _guard.Verify(g => g.CheckElementWindow(InputTarget.Window(Handle, false), vault), Times.Once);
        result.Before.Should().BeNull();
        JsonSerializer.Serialize(result).Should().NotContain("secret-otp").And.NotContain("492-731");
        _tree.Reads.Should().NotContain(r => r.StartsWith("Interaction:Reveal") || r.StartsWith("Pattern:IUiaValuePattern"));
    }

    [Fact]
    public async Task AnElementOfTheWindowsOwnProcess_NeedsNoSecondCheck()
    {
        await ActAsync(RefOf(Button("Save")), ElementActionKind.Invoke);

        _guard.Verify(g => g.CheckElementWindow(It.IsAny<InputTarget>(), It.IsAny<nint>()), Times.Never);
    }

    [Fact]
    public async Task AnElementOfAnotherProcess_WithoutAWindowOfThatProcess_IsRefused()
    {
        // Arrange - the process cannot be checked, so nothing is done
        var invoke = new FakeInvokePattern();
        var stranger = RefOf(new FakeUiaNode("Button", "Go") { ActionPatterns = ["Invoke"], ProcessId = 9999 }.WithPattern<IUiaInvokePattern>(invoke));

        // Act
        var result = await ActAsync(stranger, ElementActionKind.Invoke);

        // Assert
        result.ErrorCode.Should().Be("ElementAccessFailed");
        result.Error.Should().Contain("process 9999");
        invoke.Invokes.Should().Be(0);
    }

    [Fact]
    public async Task AnElementOfAMinimizedWindow_IsOffscreen_WithAPointerToRestoreTheWindow()
    {
        _windows.Setup(w => w.IsIconic(Handle)).Returns(true);
        var save = RefOf(new FakeUiaNode("Button", "Save") { ActionPatterns = ["Invoke"], IsOffscreen = true, ProcessId = Pid }
            .WithPattern<IUiaInvokePattern>(new FakeInvokePattern()));

        var result = await ActAsync(save, ElementActionKind.Invoke);

        result.ErrorCode.Should().Be("ElementOffscreen");
        result.Error.Should().Contain("minimized").And.Contain("set_window_state");
    }

    [Fact]
    public async Task AStaleRef_IsElementStale()
    {
        // Arrange
        var button = Button("Save");
        var save = RefOf(button);
        button.Vanish();

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.ErrorCode.Should().Be("ElementStale");
    }

    [Fact]
    public async Task ARefTheServerNeverIssued_IsElementStale_WithoutTakingTheGate()
    {
        var result = await ActAsync("w99e1", ElementActionKind.Invoke);

        result.ErrorCode.Should().Be("ElementStale");
        _guard.Verify(g => g.CheckTarget(It.IsAny<InputTarget>()), Times.Never);
    }

    [Fact]
    public async Task ADisabledElement_IsRefused_WithElementNotEnabled()
    {
        // Arrange
        var invoke = new FakeInvokePattern();
        var save = RefOf(new FakeUiaNode("Button", "Save") { ActionPatterns = ["Invoke"], IsEnabled = false }.WithPattern<IUiaInvokePattern>(invoke));

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.ErrorCode.Should().Be("ElementNotEnabled");
        result.Before!.IsEnabled.Should().BeFalse("the state is read before the refusal, so the agent sees it");
        invoke.Invokes.Should().Be(0);
    }

    [Fact]
    public async Task AnOffscreenElement_IsRefused_WithAPointerToScrollIntoView()
    {
        // Arrange
        var invoke = new FakeInvokePattern();
        var save = RefOf(new FakeUiaNode("Button", "Save") { ActionPatterns = ["Invoke"], IsOffscreen = true }.WithPattern<IUiaInvokePattern>(invoke));

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.ErrorCode.Should().Be("ElementOffscreen");
        result.Error.Should().Contain("scroll_into_view");
        invoke.Invokes.Should().Be(0);
    }

    [Fact]
    public async Task ScrollIntoView_OfAnOffscreenElement_BringsItOnScreen_AndIsVerified()
    {
        // Arrange
        var item = new FakeUiaNode("ListItem", "Item 00042") { IsOffscreen = true, OtherPatterns = UiaPatterns.ScrollItem, ProcessId = Pid };
        item.WithPattern<IUiaScrollItemPattern>(new FakeScrollItemPattern { OnScrollIntoView = () => item.IsOffscreen = false });
        var itemRef = RefOf(item);

        // Act
        var result = await ActAsync(itemRef, ElementActionKind.ScrollIntoView);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.ScrollItem);
        result.Before!.IsOffscreen.Should().BeTrue();
        result.After!.IsOffscreen.Should().BeFalse();
        result.OutcomeVerified.Should().BeTrue();
    }

    [Fact]
    public async Task WithoutThePattern_AndFallbackNone_IsPatternNotSupported_ListingThePatternsItHas()
    {
        // Arrange - a label with no action pattern
        var text = RefOf(new FakeUiaNode("Text", "Status") { OtherPatterns = UiaPatterns.Text });

        // Act
        var result = await ActAsync(text, ElementActionKind.Invoke);

        // Assert
        result.ErrorCode.Should().Be("PatternNotSupported");
        result.Error.Should().Contain("Text").And.Contain("fallback mouse");
    }

    [Fact]
    public async Task TheApplicationRefusingTheAction_IsActionFailed()
    {
        // Arrange
        var save = RefOf(Button("Save", new FakeInvokePattern { OnInvoke = () => throw new InvalidOperationException("not now") }));

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.ErrorCode.Should().Be("ActionFailed");
        result.Error.Should().Contain("not now");
    }

    [Fact]
    public async Task APatternAction_RunsInsideTheInputGate()
    {
        // Arrange
        var tag = InputGate.TagFlow();
        var heldDuringInvoke = false;
        var save = RefOf(Button("Save", new FakeInvokePattern { OnInvoke = () => heldDuringInvoke = InputGate.IsHeldBy(tag) }));

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        heldDuringInvoke.Should().BeTrue("no input or window call may run between the target checks and the action");
        InputGate.IsHeldBy(tag).Should().BeFalse();
    }

    #endregion

    #region Patterns

    [Fact]
    public async Task Invoke_WithoutAnInvokePattern_UsesTheMsaaDefaultAction_AndSaysSo()
    {
        // Arrange
        var legacy = new FakeLegacyPattern("Press");
        var control = RefOf(new FakeUiaNode("Pane", "Legacy") { OtherPatterns = UiaPatterns.LegacyIAccessible }
            .WithPattern<IUiaLegacyIAccessiblePattern>(legacy));

        // Act
        var result = await ActAsync(control, ElementActionKind.Invoke);

        // Assert
        result.Method.Should().Be(ElementActionMethod.LegacyIAccessible);
        legacy.DefaultActions.Should().Be(1);
        result.Warnings.Should().Contain(w => w.Contains("'Press'"));
    }

    /// <summary>A XAML ToggleButton, as Windows 11 Paint's tool buttons: Toggle and ScrollItem, no Invoke, and an MSAA default action.</summary>
    private static FakeUiaNode ToggleButton(FakeCyclingTogglePattern toggle, FakeLegacyPattern? legacy = null) =>
        new FakeUiaNode("Button", "Pencil")
            {
                ActionPatterns = ["Toggle", "ScrollItem"], ProcessId = Pid, OtherPatterns = UiaPatterns.LegacyIAccessible
            }
            .WithPattern<IUiaTogglePattern>(toggle)
            .WithPattern<IUiaLegacyIAccessiblePattern>(legacy ?? new FakeLegacyPattern("Press"));

    [Fact]
    public async Task Invoke_OnAToggleButtonWithoutInvoke_TogglesIt_SaysSo_AndIsVerifiedByTheNewState()
    {
        // Arrange - the MSAA default action of such a button returns without doing anything (Paint's 'Pencil' and 'Fill')
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off);
        var legacy = new FakeLegacyPattern("Press");
        var pencil = RefOf(ToggleButton(toggle, legacy));

        // Act
        var result = await ActAsync(pencil, ElementActionKind.Invoke);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Action.Should().Be("invoke");
        result.Method.Should().Be(ElementActionMethod.Toggle);
        toggle.Toggles.Should().Be(1);
        legacy.DefaultActions.Should().Be(0, "the Toggle pattern comes before the MSAA default action");
        result.Before!.ToggleState.Should().Be(UiaToggleState.Off);
        result.After!.ToggleState.Should().Be(UiaToggleState.On);
        result.OutcomeVerified.Should().BeTrue();
        result.Warnings.Should().ContainSingle().Which.Should().Contain("no Invoke pattern").And.Contain("Toggle pattern");
    }

    [Fact]
    public async Task Invoke_ThroughTheTogglePattern_WhoseStateDoesNotChange_IsNotVerified()
    {
        // Arrange - an application that ignores the toggle
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off) { Stuck = true };
        var pencil = RefOf(ToggleButton(toggle));

        // Act
        var result = await ActAsync(pencil, ElementActionKind.Invoke);

        // Assert - one toggle, never a second one: its effect is reported, not hidden
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.Toggle);
        toggle.Toggles.Should().Be(1);
        result.After!.ToggleState.Should().Be(UiaToggleState.Off);
        result.OutcomeVerified.Should().BeFalse();
        result.Warnings.Should().Contain(w => w.Contains("does not show its effect"));
    }

    [Fact]
    public async Task Invoke_OnAnElementWithInvokeAndToggle_UsesInvoke_AsBefore()
    {
        // Arrange
        var invoke = new FakeInvokePattern();
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off);
        var button = RefOf(new FakeUiaNode("Button", "Bold") { ActionPatterns = ["Invoke", "Toggle"], ProcessId = Pid }
            .WithPattern<IUiaInvokePattern>(invoke)
            .WithPattern<IUiaTogglePattern>(toggle));

        // Act
        var result = await ActAsync(button, ElementActionKind.Invoke);

        // Assert - what Invoke did to the state is the application's business: it is not checked
        result.Method.Should().Be(ElementActionMethod.Invoke);
        invoke.Invokes.Should().Be(1);
        toggle.Toggles.Should().Be(0);
        result.OutcomeVerified.Should().BeNull();
        result.Warnings.Should().BeNull();
    }

    /// <summary>A list row with a check box and no Invoke: Toggle and SelectionItem, and the MSAA default action <paramref name="legacy"/> is.</summary>
    private static FakeUiaNode CheckBoxRow(FakeCyclingTogglePattern toggle, FakeSelectionItemPattern selection, FakeLegacyPattern legacy) =>
        new FakeUiaNode("ListItem", "report.docx")
            {
                ActionPatterns = ["Toggle", "SelectionItem"], ProcessId = Pid, OtherPatterns = UiaPatterns.LegacyIAccessible
            }
            .WithPattern<IUiaTogglePattern>(toggle)
            .WithPattern<IUiaSelectionItemPattern>(selection)
            .WithPattern<IUiaLegacyIAccessiblePattern>(legacy);

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Invoke_OnAnItemThatCanBeSelected_DoesNotTickItsCheckBox(bool hasDefaultAction, bool selected)
    {
        // Arrange - a list row with a check box: invoke opens the row (its default action, a double click), and its box
        // toggles only when the box itself is clicked, as for click. The fake's default action changes nothing and opens
        // no window.
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off);
        var legacy = new FakeLegacyPattern(hasDefaultAction ? "Double Click" : null);
        var row = RefOf(CheckBoxRow(toggle, new FakeSelectionItemPattern(selected), legacy));

        // Act
        var result = await ActAsync(row, ElementActionKind.Invoke);

        // Assert
        toggle.Toggles.Should().Be(0);
        if (!hasDefaultAction)
        {
            result.ErrorCode.Should().Be("PatternNotSupported");
            result.Error.Should().Contain("cannot be selected").And.Contain("action click");
            return;
        }

        result.Method.Should().Be(ElementActionMethod.LegacyIAccessible);
        legacy.DefaultActions.Should().Be(1);
        if (selected)
        {
            // Opening a selected row changes neither its selection nor its box: nothing on the row can show the action's
            // effect, so nothing says it did nothing
            result.OutcomeVerified.Should().BeNull();
            result.Warnings.Should().ContainSingle().Which.Should().Contain("'Double Click'");
        }
        else
        {
            // The row was not selected and is not selected afterwards, and no window opened: no change was seen
            result.OutcomeVerified.Should().BeFalse();
            result.Warnings.Should().Contain(w => w.Contains("may have done nothing") && w.Contains("no new window"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invoke_ThroughTheDefaultAction_ThatTicksTheBoxOfAnItem_IsVerifiedByItsToggleState(bool selected)
    {
        // Arrange - an item of a checked list box, whose default action is 'Check': its box changes, its selection stays
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off);
        var legacy = new FakeLegacyPattern("Check") { OnDefaultAction = () => toggle.ToggleState = UiaToggleState.On };
        var row = RefOf(CheckBoxRow(toggle, new FakeSelectionItemPattern(selected), legacy));

        // Act
        var result = await ActAsync(row, ElementActionKind.Invoke);

        // Assert
        result.Method.Should().Be(ElementActionMethod.LegacyIAccessible);
        toggle.Toggles.Should().Be(0);
        result.Before!.ToggleState.Should().Be(UiaToggleState.Off);
        result.After!.ToggleState.Should().Be(UiaToggleState.On);
        result.After.IsSelected.Should().Be(selected);
        result.OutcomeVerified.Should().BeTrue();
        result.Warnings.Should().ContainSingle().Which.Should().Contain("'Check'");
    }

    [Theory]
    [InlineData(ElementActionKind.Invoke)]
    [InlineData(ElementActionKind.Click)]
    public async Task TheMsaaDefaultAction_OfAnElementWithoutStateOfItsOwn_IsAPlainSuccess(ElementActionKind action)
    {
        // Arrange - nothing about the element can show whether the action took effect
        var legacy = new FakeLegacyPattern("Press");
        var control = RefOf(new FakeUiaNode("Pane", "Legacy") { OtherPatterns = UiaPatterns.LegacyIAccessible }
            .WithPattern<IUiaLegacyIAccessiblePattern>(legacy));

        // Act
        var result = await ActAsync(control, action);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.LegacyIAccessible);
        legacy.DefaultActions.Should().Be(1);
        result.OutcomeVerified.Should().BeNull();
        result.Warnings.Should().ContainSingle().Which.Should().Contain("'Press'");
    }

    /// <summary>A radio button without Invoke: SelectionItem, and an MSAA default action that <paramref name="legacy"/> is.</summary>
    private static FakeUiaNode RadioButton(FakeSelectionItemPattern selection, FakeLegacyPattern legacy) =>
        new FakeUiaNode("RadioButton", "Landscape") { ActionPatterns = ["SelectionItem"], ProcessId = Pid, OtherPatterns = UiaPatterns.LegacyIAccessible }
            .WithPattern<IUiaSelectionItemPattern>(selection)
            .WithPattern<IUiaLegacyIAccessiblePattern>(legacy);

    [Fact]
    public async Task Invoke_ThroughTheDefaultAction_ThatLeavesTheElementsStateAsItWas_IsNotVerified_AndSaysWhatToTry()
    {
        // Arrange - the default action returns without doing anything, as Paint's tool buttons' does
        var selection = new FakeSelectionItemPattern(false);
        var legacy = new FakeLegacyPattern("Check");
        var radio = RefOf(RadioButton(selection, legacy));

        // Act
        var result = await ActAsync(radio, ElementActionKind.Invoke);

        // Assert - the action was done once; that nothing shows for it is reported, not hidden
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.LegacyIAccessible);
        legacy.DefaultActions.Should().Be(1, "no second attempt through another pattern: it could act twice");
        selection.IsSelected.Should().BeFalse();
        result.Before!.IsSelected.Should().BeFalse();
        result.After!.IsSelected.Should().BeFalse();
        result.OutcomeVerified.Should().BeFalse();
        result.Warnings.Should().Contain(w => w.Contains("'Check'"))
            .And.Contain(w => w.Contains("No change was seen on the element") && w.Contains("no new window") &&
                              w.Contains("may have done nothing") && w.Contains("action click") && w.Contains("mouse_click"));
    }

    [Fact]
    public async Task Invoke_ThroughTheDefaultAction_ThatChangesTheElementsState_IsVerified()
    {
        // Arrange
        var selection = new FakeSelectionItemPattern(false);
        var legacy = new FakeLegacyPattern("Check") { OnDefaultAction = () => selection.IsSelected = true };
        var radio = RefOf(RadioButton(selection, legacy));

        // Act
        var result = await ActAsync(radio, ElementActionKind.Invoke);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.LegacyIAccessible);
        result.After!.IsSelected.Should().BeTrue();
        result.OutcomeVerified.Should().BeTrue();
        result.Warnings.Should().ContainSingle().Which.Should().Contain("'Check'");
    }

    [Fact]
    public async Task Invoke_ThroughTheDefaultAction_OfAnExpandableElement_IsVerifiedByItsExpandState()
    {
        // Arrange - a split button without Invoke: one default action does nothing, the next opens it
        var expand = new FakeExpandCollapsePattern(UiaExpandCollapseState.Collapsed);
        var legacy = new FakeLegacyPattern("Open");
        var split = RefOf(new FakeUiaNode("SplitButton", "Paste") { ActionPatterns = ["ExpandCollapse"], ProcessId = Pid, OtherPatterns = UiaPatterns.LegacyIAccessible }
            .WithPattern<IUiaExpandCollapsePattern>(expand)
            .WithPattern<IUiaLegacyIAccessiblePattern>(legacy));

        // Act
        var ignored = await ActAsync(split, ElementActionKind.Invoke);
        legacy.OnDefaultAction = expand.Expand;
        var opened = await ActAsync(split, ElementActionKind.Invoke);

        // Assert
        ignored.Success.Should().BeTrue(ignored.Error);
        ignored.OutcomeVerified.Should().BeFalse();
        ignored.Warnings.Should().Contain(w => w.Contains("may have done nothing"));
        opened.After!.ExpandCollapseState.Should().Be(UiaExpandCollapseState.Expanded);
        opened.OutcomeVerified.Should().BeTrue();
        opened.Warnings.Should().NotContain(w => w.Contains("may have done nothing"));
    }

    /// <summary>A list row without Invoke: SelectionItem, and the MSAA default action <paramref name="legacy"/> is.</summary>
    private static FakeUiaNode Row(bool selected, FakeLegacyPattern legacy) =>
        new FakeUiaNode("ListItem", "report.docx") { ActionPatterns = ["SelectionItem"], ProcessId = Pid, OtherPatterns = UiaPatterns.LegacyIAccessible }
            .WithPattern<IUiaSelectionItemPattern>(new FakeSelectionItemPattern(selected))
            .WithPattern<IUiaLegacyIAccessiblePattern>(legacy);

    [Fact]
    public async Task Invoke_ThroughTheDefaultAction_OfAnItemThatIsSelectedAlready_IsNotSaidToHaveDoneNothing()
    {
        // Arrange - the default action of a selected row opens it: its selection cannot change, and what it opens is often
        // no new window of the application (the same window shows it, another process does, or the window comes later)
        var legacy = new FakeLegacyPattern("Double Click");
        var row = RefOf(Row(selected: true, legacy));

        // Act
        var result = await ActAsync(row, ElementActionKind.Invoke);

        // Assert - nothing shows the effect, and nothing says there was none
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.LegacyIAccessible);
        legacy.DefaultActions.Should().Be(1);
        result.Before!.IsSelected.Should().BeTrue();
        result.After!.IsSelected.Should().BeTrue();
        result.OutcomeVerified.Should().BeNull();
        result.Warnings.Should().ContainSingle().Which.Should().Contain("'Double Click'");
    }

    [Fact]
    public async Task Invoke_ThroughTheDefaultAction_ThatOpensAWindow_IsNotSaidToHaveDoneNothing()
    {
        // Arrange - a row that is not selected, whose default action opens its properties and leaves it unselected: the
        // row's own state says nothing happened, the new window says something did
        var legacy = new FakeLegacyPattern("Double Click");
        var row = RefOf(Row(selected: false, legacy));
        var dialog = new OpenedWindow(0x7001, "Properties", "#32770", Pid, "app");
        _probe.Setup(p => p.OpenedSince(It.IsAny<AppWindowSnapshot>())).Returns(new AppWindowsOpened([dialog], []));

        // Act
        var result = await ActAsync(row, ElementActionKind.Invoke);

        // Assert - the new window shows that the action did something
        result.Success.Should().BeTrue(result.Error);
        result.OpenedPopup.Should().Be(dialog);
        result.After!.IsSelected.Should().BeFalse();
        result.OutcomeVerified.Should().BeNull();
        result.Warnings.Should().NotContain(w => w.Contains("may have done nothing"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Invoke_ThroughTheDefaultAction_IsNotReadAgain_OnceAWindowOpened(int windowThereAtRead)
    {
        // Arrange - the row's state never changes; the window the action opens is there at the first read, or at the second
        var legacy = new FakeLegacyPattern("Double Click");
        var node = Row(selected: false, legacy);
        var readsAfterTheAction = 0;
        var row = RefOf(node);
        node.OnRead = () => readsAfterTheAction += legacy.DefaultActions;
        var dialog = new OpenedWindow(0x7001, "Properties", "#32770", Pid, "app");
        _probe.Setup(p => p.OpenedSince(It.IsAny<AppWindowSnapshot>()))
            .Returns(() => readsAfterTheAction >= windowThereAtRead ? new AppWindowsOpened([dialog], []) : AppWindowsOpened.None);

        // Act
        var result = await ActAsync(row, ElementActionKind.Invoke);

        // Assert - a further read could only come out the same way: the result is null whatever the row's state is
        readsAfterTheAction.Should().Be(windowThereAtRead, "each further read waits for the settle delay first");
        result.OpenedPopup.Should().Be(dialog);
        result.OutcomeVerified.Should().BeNull();
        result.Warnings.Should().NotContain(w => w.Contains("may have done nothing"));
    }

    [Fact]
    public async Task Invoke_ThroughTheDefaultAction_ThatChangesNothing_IsReadAsOftenAsAnyOtherAction()
    {
        // Arrange
        var legacy = new FakeLegacyPattern("Double Click");
        var node = Row(selected: false, legacy);
        var readsAfterTheAction = 0;
        var row = RefOf(node);
        node.OnRead = () => readsAfterTheAction += legacy.DefaultActions;

        // Act
        var result = await ActAsync(row, ElementActionKind.Invoke);

        // Assert - the state may still change, so every attempt is made before the result says it did not
        readsAfterTheAction.Should().Be(ElementActionService.VerifyAttempts);
        result.OutcomeVerified.Should().BeFalse();
    }

    [Fact]
    public async Task Invoke_ThroughTheTogglePattern_WhoseStateDoesNotChange_IsNotVerified_EvenWhenAWindowOpened()
    {
        // Arrange - a toggle that did not toggle did not do what was asked, whatever opened: a window answers only for the
        // MSAA default action, which promises no state
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off) { Stuck = true };
        var pencil = RefOf(ToggleButton(toggle));
        var flyout = new OpenedWindow(0x7002, "", "Popup", Pid, "app");
        _probe.Setup(p => p.OpenedSince(It.IsAny<AppWindowSnapshot>())).Returns(new AppWindowsOpened([], [flyout]));

        // Act
        var result = await ActAsync(pencil, ElementActionKind.Invoke);

        // Assert
        result.Method.Should().Be(ElementActionMethod.Toggle);
        toggle.Toggles.Should().Be(1);
        result.OpenedPopup.Should().Be(flyout);
        result.OutcomeVerified.Should().BeFalse();
        result.Warnings.Should().Contain(w => w.Contains("does not show its effect"))
            .And.NotContain(w => w.Contains("may have done nothing"));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public async Task Invoke_ThroughTheTogglePattern_WhoseStateUpdatesLate_IsVerifiedOnALaterRead(int staleReads, bool verified)
    {
        // Arrange - Chromium and Electron toggle asynchronously: the old state is reported for a while
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off) { StaleReads = staleReads };
        var pencil = RefOf(ToggleButton(toggle));

        // Act
        var result = await ActAsync(pencil, ElementActionKind.Invoke);

        // Assert - one toggle; the state is read up to VerifyAttempts times
        ElementActionService.VerifyAttempts.Should().Be(3);
        result.Method.Should().Be(ElementActionMethod.Toggle);
        toggle.Toggles.Should().Be(1);
        result.After!.ToggleState.Should().Be(verified ? UiaToggleState.On : UiaToggleState.Off);
        result.OutcomeVerified.Should().Be(verified);
        result.Warnings!.Any(w => w.Contains("does not show its effect")).Should().Be(!verified);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Invoke_ThroughTheTogglePattern_WhoseStateCouldNotBeRead_IsNotVerifiedEitherWay(bool readBefore, bool readAfter)
    {
        // Arrange - the provider fails the read of the toggle state before the toggle, after it, or both times
        var failure = new InvalidOperationException("The provider failed the call.");
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off) { ReadFailure = readBefore ? null : failure };
        var node = ToggleButton(toggle);
        var pencil = RefOf(node);
        node.OnRead = () => toggle.ReadFailure = (toggle.Toggles == 0 ? readBefore : readAfter) ? null : failure;

        // Act
        var result = await ActAsync(pencil, ElementActionKind.Invoke);

        // Assert - a state that was not read is not a state that changed, nor one that stayed
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.Toggle);
        toggle.Toggles.Should().Be(1);
        result.Before!.ToggleState.Should().Be(readBefore ? UiaToggleState.Off : null);
        result.After!.ToggleState.Should().Be(readAfter ? UiaToggleState.On : null);
        result.OutcomeVerified.Should().BeNull();
        result.Warnings.Should().ContainSingle().Which.Should().Contain("Toggle pattern");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Click_OnACheckBox_WhoseStateCouldNotBeRead_IsNotVerifiedEitherWay(bool readBefore, bool readAfter)
    {
        // Arrange
        var failure = new InvalidOperationException("The provider failed the call.");
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off) { ReadFailure = readBefore ? null : failure };
        var node = CheckBox(toggle);
        var box = RefOf(node);
        node.OnRead = () => toggle.ReadFailure = (toggle.Toggles == 0 ? readBefore : readAfter) ? null : failure;

        // Act
        var result = await ActAsync(box, ElementActionKind.Click);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.Toggle);
        toggle.Toggles.Should().Be(1);
        result.Before!.ToggleState.Should().Be(readBefore ? UiaToggleState.Off : null);
        result.After!.ToggleState.Should().Be(readAfter ? UiaToggleState.On : null);
        result.OutcomeVerified.Should().BeNull();
        result.Warnings.Should().BeNull();
    }

    [Fact]
    public async Task Click_ThroughExpandCollapse_WhoseStateCouldNotBeReadAfterwards_IsNotVerifiedEitherWay()
    {
        // Arrange - the state is read before (click chooses expand or collapse by it), and the read after fails
        var expand = new FakeExpandCollapsePattern(UiaExpandCollapseState.Collapsed);
        var node = new FakeUiaNode("SplitButton", "Paste") { ActionPatterns = ["ExpandCollapse"], ProcessId = Pid }
            .WithPattern<IUiaExpandCollapsePattern>(expand);
        var split = RefOf(node);
        node.OnRead = () => expand.ReadFailure = _runner.Runs > 0 ? new InvalidOperationException("The provider failed the call.") : null;

        // Act
        var result = await ActAsync(split, ElementActionKind.Click);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.ExpandCollapse);
        result.Before!.ExpandCollapseState.Should().Be(UiaExpandCollapseState.Collapsed);
        result.After!.ExpandCollapseState.Should().BeNull();
        result.OutcomeVerified.Should().BeNull();
        result.Warnings.Should().BeNull();
    }

    /// <summary>A tree item without Invoke: SelectionItem and ExpandCollapse, and the MSAA default action <paramref name="legacy"/> is.</summary>
    private static FakeUiaNode TreeItem(FakeSelectionItemPattern selection, FakeExpandCollapsePattern expand, FakeLegacyPattern legacy) =>
        new FakeUiaNode("TreeItem", "Documents")
            {
                ActionPatterns = ["SelectionItem", "ExpandCollapse"], ProcessId = Pid, OtherPatterns = UiaPatterns.LegacyIAccessible
            }
            .WithPattern<IUiaSelectionItemPattern>(selection)
            .WithPattern<IUiaExpandCollapsePattern>(expand)
            .WithPattern<IUiaLegacyIAccessiblePattern>(legacy);

    [Theory]
    // One of the two states changed: verified, whichever it is and whatever the other is
    [InlineData(false, UiaExpandCollapseState.Collapsed, false, UiaExpandCollapseState.Expanded, true)]
    [InlineData(true, UiaExpandCollapseState.Collapsed, true, UiaExpandCollapseState.Expanded, true)]
    [InlineData(false, UiaExpandCollapseState.Collapsed, true, UiaExpandCollapseState.Collapsed, true)]
    [InlineData(true, UiaExpandCollapseState.Collapsed, false, UiaExpandCollapseState.Collapsed, true)]
    // Neither changed
    [InlineData(false, UiaExpandCollapseState.Collapsed, false, UiaExpandCollapseState.Collapsed, false)]
    // A selection that was there before and after says nothing; the expand state beside it still does
    [InlineData(true, UiaExpandCollapseState.Collapsed, true, UiaExpandCollapseState.Collapsed, false)]
    // A leaf node's expand state says nothing; the selection beside it still does, unless it was there before and after
    [InlineData(false, UiaExpandCollapseState.LeafNode, false, UiaExpandCollapseState.LeafNode, false)]
    [InlineData(false, UiaExpandCollapseState.LeafNode, true, UiaExpandCollapseState.LeafNode, true)]
    [InlineData(true, UiaExpandCollapseState.LeafNode, true, UiaExpandCollapseState.LeafNode, null)]
    // A leaf node on one side only is a change
    [InlineData(false, UiaExpandCollapseState.LeafNode, false, UiaExpandCollapseState.Collapsed, true)]
    [InlineData(true, UiaExpandCollapseState.LeafNode, true, UiaExpandCollapseState.Expanded, true)]
    [InlineData(true, UiaExpandCollapseState.Expanded, true, UiaExpandCollapseState.LeafNode, true)]
    public async Task Invoke_ThroughTheDefaultAction_OfAnElementWithTwoStates_ComparesEachOfThem(
        bool selected, UiaExpandCollapseState expandState, bool selectedAfter, UiaExpandCollapseState expandStateAfter, bool? verified)
    {
        // Arrange - the default action leaves the tree item in the state after
        var selection = new FakeSelectionItemPattern(selected);
        var expand = new FakeExpandCollapsePattern(expandState);
        var legacy = new FakeLegacyPattern("Expand")
        {
            OnDefaultAction = () => (selection.IsSelected, expand.ExpandCollapseState) = (selectedAfter, expandStateAfter)
        };
        var item = RefOf(TreeItem(selection, expand, legacy));

        // Act
        var result = await ActAsync(item, ElementActionKind.Invoke);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.LegacyIAccessible);
        legacy.DefaultActions.Should().Be(1);
        result.Before!.IsSelected.Should().Be(selected);
        result.Before.ExpandCollapseState.Should().Be(expandState);
        result.After!.IsSelected.Should().Be(selectedAfter);
        result.After.ExpandCollapseState.Should().Be(expandStateAfter);
        result.OutcomeVerified.Should().Be(verified);
        result.Warnings!.Any(w => w.Contains("may have done nothing")).Should().Be(verified == false);
    }

    [Fact]
    public async Task Click_ThroughTheDefaultAction_OfALeafNode_ThatHasAnExpandStateAfterwards_IsVerified()
    {
        // Arrange - click uses the default action of an element with ExpandCollapse only when it is a leaf; a tree item that
        // loads its children when it is opened is a leaf before and expanded after
        var expand = new FakeExpandCollapsePattern(UiaExpandCollapseState.LeafNode);
        var legacy = new FakeLegacyPattern("Double Click") { OnDefaultAction = expand.Expand };
        var folder = RefOf(new FakeUiaNode("TreeItem", "Archive") { ActionPatterns = ["ExpandCollapse"], ProcessId = Pid, OtherPatterns = UiaPatterns.LegacyIAccessible }
            .WithPattern<IUiaExpandCollapsePattern>(expand)
            .WithPattern<IUiaLegacyIAccessiblePattern>(legacy));

        // Act
        var result = await ActAsync(folder, ElementActionKind.Click);

        // Assert
        result.Method.Should().Be(ElementActionMethod.LegacyIAccessible);
        legacy.DefaultActions.Should().Be(1);
        result.Before!.ExpandCollapseState.Should().Be(UiaExpandCollapseState.LeafNode);
        result.After!.ExpandCollapseState.Should().Be(UiaExpandCollapseState.Expanded);
        result.OutcomeVerified.Should().BeTrue();
        result.Warnings.Should().ContainSingle().Which.Should().Contain("'Double Click'");
    }

    [Fact]
    public async Task Click_ThroughTheDefaultAction_OfALeafNode_IsAPlainSuccess()
    {
        // Arrange - a leaf's expand state cannot change, so it says nothing about the action
        var legacy = new FakeLegacyPattern("Press");
        var leaf = RefOf(new FakeUiaNode("TreeItem", "readme.md") { ActionPatterns = ["ExpandCollapse"], ProcessId = Pid, OtherPatterns = UiaPatterns.LegacyIAccessible }
            .WithPattern<IUiaExpandCollapsePattern>(new FakeExpandCollapsePattern(UiaExpandCollapseState.LeafNode))
            .WithPattern<IUiaLegacyIAccessiblePattern>(legacy));

        // Act
        var clicked = await ActAsync(leaf, ElementActionKind.Click);
        var invoked = await ActAsync(leaf, ElementActionKind.Invoke);

        // Assert
        legacy.DefaultActions.Should().Be(2);
        clicked.Method.Should().Be(ElementActionMethod.LegacyIAccessible);
        clicked.OutcomeVerified.Should().BeNull();
        clicked.Warnings.Should().ContainSingle().Which.Should().Contain("'Press'");
        invoked.OutcomeVerified.Should().BeNull();
        invoked.Warnings.Should().ContainSingle().Which.Should().Contain("'Press'");
    }

    [Theory]
    [InlineData(ElementActionKind.Invoke)]
    [InlineData(ElementActionKind.Click)]
    public async Task APasswordFieldsMsaaPattern_IsNeverRead_SoItsValueIsNot(ElementActionKind action)
    {
        // Arrange - MSAA's state of an element includes its value (accValue), which for a password field can be the password
        var legacy = new RecordingLegacyPattern();
        var password = RefOf(new FakeUiaNode("Edit", "Password") { ProcessId = Pid, IsPassword = true, OtherPatterns = UiaPatterns.LegacyIAccessible }
            .WithPattern<IUiaLegacyIAccessiblePattern>(legacy));

        // Act
        var result = await ActAsync(password, action);

        // Assert
        result.ErrorCode.Should().Be("PatternNotSupported");
        legacy.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Click_OnACheckBox_TogglesIt_AndIsVerifiedByTheNewState()
    {
        // Arrange
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off);
        var box = RefOf(CheckBox(toggle));

        // Act
        var result = await ActAsync(box, ElementActionKind.Click);

        // Assert
        result.Method.Should().Be(ElementActionMethod.Toggle);
        result.Before!.ToggleState.Should().Be(UiaToggleState.Off);
        result.After!.ToggleState.Should().Be(UiaToggleState.On);
        result.OutcomeVerified.Should().BeTrue();
    }

    [Theory]
    [InlineData(UiaToggleState.Off, false, "on", 1)]
    [InlineData(UiaToggleState.Off, true, "indeterminate", 2)]
    [InlineData(UiaToggleState.On, false, "off", 1)]
    public async Task Toggle_ToAState_TogglesUntilItIsReached(UiaToggleState start, bool threeState, string goal, int toggles)
    {
        // Arrange
        var toggle = new FakeCyclingTogglePattern(start, threeState);
        var box = RefOf(CheckBox(toggle));

        // Act
        var result = await ActAsync(box, ElementActionKind.Toggle, goal);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        toggle.Toggles.Should().Be(toggles);
        result.After!.ToggleState.Should().Be(ElementActionService.ParseToggleState(goal));
        result.OutcomeVerified.Should().BeTrue();
    }

    [Fact]
    public async Task Toggle_ToAStateTheBoxDoesNotHave_StopsWhenItIsBackWhereItStarted()
    {
        // Arrange - a two-state box asked for indeterminate (its three-state parent in Windows Features looks the same)
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off);
        var box = RefOf(CheckBox(toggle));

        // Act
        var result = await ActAsync(box, ElementActionKind.Toggle, "indeterminate");

        // Assert - a third toggle could only turn it on again: the user's setting is left as it was
        result.ErrorCode.Should().Be("ActionFailed");
        toggle.Toggles.Should().Be(2);
        result.After!.ToggleState.Should().Be(UiaToggleState.Off);
        result.Error.Should().Contain("back to Off").And.Contain("as it was");
    }

    [Fact]
    public async Task Toggle_ToTheStateItIsIn_DoesNothing_AndIsVerified()
    {
        // Arrange
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.On);
        var box = RefOf(CheckBox(toggle));

        // Act
        var result = await ActAsync(box, ElementActionKind.Toggle, "on");

        // Assert
        result.Success.Should().BeTrue();
        result.Method.Should().Be(ElementActionMethod.None);
        result.OutcomeVerified.Should().BeTrue();
        toggle.Toggles.Should().Be(0);
        _runner.Runs.Should().Be(0);
    }

    [Fact]
    public async Task Toggle_WhoseStateDoesNotChange_IsNotToggledAgain_AndFails()
    {
        // Arrange - an application that ignores the toggle: toggling again could only click once too often
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off) { Stuck = true };
        var box = RefOf(CheckBox(toggle));

        // Act
        var result = await ActAsync(box, ElementActionKind.Toggle, "on");

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("ActionFailed");
        toggle.Toggles.Should().Be(1);
        result.After!.ToggleState.Should().Be(UiaToggleState.Off);
    }

    [Fact]
    public async Task Toggle_ToAState_WaitsForAStateThatUpdatesLate_BeforeItTogglesAgain()
    {
        // Arrange - Chromium and Electron toggle asynchronously: the old state is reported for a while
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off) { StaleReads = 5 };
        var box = RefOf(CheckBox(toggle));

        // Act
        var result = await ActAsync(box, ElementActionKind.Toggle, "on");

        // Assert
        result.Success.Should().BeTrue(result.Error);
        toggle.Toggles.Should().Be(1, "a stale read must not lead to a second toggle that turns the box off again");
        result.After!.ToggleState.Should().Be(UiaToggleState.On);
        result.OutcomeVerified.Should().BeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)] // the system timer's resolution
    [InlineData(35)] // a poll longer than the whole wait
    public async Task Toggle_ToAState_WaitsNoLongerThanToggleStateWait_ForAStateThatDoesNotUpdate(int pollMs)
    {
        // Arrange - the old state is reported for longer than the wait: there is no second toggle
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off) { StaleReads = 1000 };
        var box = RefOf(CheckBox(toggle));
        var start = _clock.GetTimestamp();

        // Act
        var result = await CreateSut(toggleStatePoll: TimeSpan.FromMilliseconds(pollMs))
            .ActAsync(new ElementActionRequest(box, ElementActionKind.Toggle, "on"));

        // Assert - the wait is measured on the clock, whatever the reads cost: it ends at the first read at or after 30 ms
        result.ErrorCode.Should().Be("ActionFailed");
        toggle.Toggles.Should().Be(1);
        _clock.GetElapsedTime(start).Should().Be(TimeSpan.FromMilliseconds(Math.Ceiling(30.0 / pollMs) * pollMs));
    }

    [Fact]
    public async Task Toggle_OfAThreeStateBox_WaitsForEachChange_AndReachesTheState()
    {
        // Arrange - each toggle's new state shows only after three stale reads
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off, threeState: true) { StaleReads = 3 };
        var box = RefOf(CheckBox(toggle));

        // Act
        var result = await ActAsync(box, ElementActionKind.Toggle, "indeterminate");

        // Assert
        result.Success.Should().BeTrue(result.Error);
        toggle.Toggles.Should().Be(2);
        result.After!.ToggleState.Should().Be(UiaToggleState.Indeterminate);
    }

    [Fact]
    public async Task Click_OnAnItemThatCanBeSelectedAndInvoked_SelectsIt_AndDoesNotOpenIt()
    {
        // Arrange - an Explorer or ListView item: its Invoke is the double click that opens the file
        var invoke = new FakeInvokePattern();
        var toggle = new FakeCyclingTogglePattern(UiaToggleState.Off);
        var item = new FakeUiaNode("ListItem", "report.docx") { ActionPatterns = ["Invoke", "Toggle", "SelectionItem"], ProcessId = Pid }
            .WithPattern<IUiaInvokePattern>(invoke)
            .WithPattern<IUiaTogglePattern>(toggle)
            .WithPattern<IUiaSelectionItemPattern>(new FakeSelectionItemPattern(false));
        var itemRef = RefOf(item);

        // Act
        var result = await ActAsync(itemRef, ElementActionKind.Click);

        // Assert
        result.Method.Should().Be(ElementActionMethod.SelectionItem);
        result.After!.IsSelected.Should().BeTrue();
        result.OutcomeVerified.Should().BeTrue();
        invoke.Invokes.Should().Be(0, "a single click selects; it does not open the item");
        toggle.Toggles.Should().Be(0, "a click on the row is not a click on its check box");
    }

    [Fact]
    public async Task SetValue_ThroughTheValuePattern_ReadsTheValueBack()
    {
        // Arrange
        var value = new FakeValuePattern("old");
        var name = RefOf(Edit(value));

        // Act
        var result = await ActAsync(name, ElementActionKind.SetValue, "Ada Lovelace");

        // Assert
        result.Method.Should().Be(ElementActionMethod.Value);
        value.SetValues.Should().Equal("Ada Lovelace");
        result.Before!.Value.Should().Be("old");
        result.After!.Value.Should().Be("Ada Lovelace");
        result.OutcomeVerified.Should().BeTrue();
    }

    [Fact]
    public async Task SetValue_ThatTheApplicationChanges_IsNotVerified_AndSaysToTryModeType()
    {
        // Arrange - a web input that ignores the Value pattern
        var value = new FakeValuePattern("") { Transform = _ => "" };
        var name = RefOf(Edit(value));

        // Act
        var result = await ActAsync(name, ElementActionKind.SetValue, "Ada");

        // Assert
        result.Success.Should().BeTrue("the action was done; its effect is reported, not hidden");
        result.OutcomeVerified.Should().BeFalse();
        result.Warnings.Should().Contain(w => w.Contains("mode type"));
    }

    [Fact]
    public async Task SetValue_OnAReadOnlyField_IsElementReadOnly()
    {
        var value = new FakeValuePattern("fixed", isReadOnly: true);
        var name = RefOf(Edit(value));

        var result = await ActAsync(name, ElementActionKind.SetValue, "x");

        result.ErrorCode.Should().Be("ElementReadOnly");
        value.SetValues.Should().BeEmpty();
    }

    [Fact]
    public async Task SetValue_OnAPasswordField_NeverReadsOrReturnsItsValue()
    {
        // Arrange - the field counts every read of its value
        var value = new UnreadableValuePattern();
        var password = RefOf(Edit(value, password: true));

        // Act
        var result = await ActAsync(password, ElementActionKind.SetValue, "hunter2");

        // Assert
        result.Success.Should().BeTrue(result.Error);
        value.Set.Should().Be("hunter2");
        value.Reads.Should().Be(0);
        result.Before!.IsPassword.Should().BeTrue();
        result.Before.Value.Should().BeNull();
        result.After!.Value.Should().BeNull();
        result.OutcomeVerified.Should().BeNull("a password field's value is never read, so it cannot be checked");
        JsonSerializer.Serialize(result).Should().NotContain("hunter2");
    }

    [Theory]
    [InlineData(ElementActionKind.SetValue)]
    [InlineData(ElementActionKind.AppendText)]
    [InlineData(ElementActionKind.Focus)]
    public async Task AnElementWhoseIdentityCannotBeRead_IsNotActedOn_AndItsValueIsNeverRead(ElementActionKind action)
    {
        // Arrange - without the identity it is not known whether this is a password field
        var value = new UnreadableValuePattern();
        var password = new FakeUiaNode("Edit", "Password")
        {
            ActionPatterns = ["Value"], ProcessId = Pid, IsPassword = true, IsKeyboardFocusable = true,
            IdentityException = new InvalidOperationException("RPC failed")
        }.WithPattern<IUiaValuePattern>(value);
        var passwordRef = RefOf(password);

        // Act
        var result = await ActAsync(passwordRef, action, action == ElementActionKind.Focus ? null : "x");

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("ElementAccessFailed");
        result.Error.Should().Contain("password field");
        value.Reads.Should().Be(0);
        value.Set.Should().BeNull();
        JsonSerializer.Serialize(result).Should().NotContain("hunter2");
    }

    [Fact]
    public async Task AppendText_AddsToTheWholeValue()
    {
        // Arrange
        var value = new FakeValuePattern("Hello");
        var name = RefOf(Edit(value));

        // Act
        var result = await ActAsync(name, ElementActionKind.AppendText, ", world");

        // Assert
        value.SetValues.Should().Equal("Hello, world");
        result.OutcomeVerified.Should().BeTrue();
    }

    [Fact]
    public async Task AppendText_ToAPasswordField_WithModeValue_IsRefused()
    {
        var password = RefOf(Edit(new UnreadableValuePattern(), password: true));

        var result = await ActAsync(password, ElementActionKind.AppendText, "x");

        result.ErrorCode.Should().Be("InvalidArguments");
        result.Error.Should().Contain("mode type");
    }

    [Fact]
    public async Task Expand_ThenCollapse_ReportTheNewState()
    {
        // Arrange
        var pattern = new FakeExpandCollapsePattern(UiaExpandCollapseState.Collapsed);
        var combo = RefOf(new FakeUiaNode("ComboBox", "Font") { ActionPatterns = ["ExpandCollapse"], ProcessId = Pid }
            .WithPattern<IUiaExpandCollapsePattern>(pattern));

        // Act
        var expanded = await ActAsync(combo, ElementActionKind.Expand);
        var collapsed = await ActAsync(combo, ElementActionKind.Collapse);

        // Assert
        expanded.After!.ExpandCollapseState.Should().Be(UiaExpandCollapseState.Expanded);
        expanded.OutcomeVerified.Should().BeTrue();
        collapsed.After!.ExpandCollapseState.Should().Be(UiaExpandCollapseState.Collapsed);
        collapsed.OutcomeVerified.Should().BeTrue();
    }

    [Fact]
    public async Task Expand_OfALeafNode_IsPatternNotSupported()
    {
        var leaf = RefOf(new FakeUiaNode("TreeItem", "readme.md") { ActionPatterns = ["ExpandCollapse"] }
            .WithPattern<IUiaExpandCollapsePattern>(new FakeExpandCollapsePattern(UiaExpandCollapseState.LeafNode)));

        var result = await ActAsync(leaf, ElementActionKind.Expand);

        result.ErrorCode.Should().Be("PatternNotSupported");
    }

    [Fact]
    public async Task Expand_ThatOpensAPopup_ReportsItAsOpenedPopup()
    {
        // Arrange - the dropdown is a new top-level window of the app
        var combo = RefOf(new FakeUiaNode("ComboBox", "Font") { ActionPatterns = ["ExpandCollapse"], ProcessId = Pid }
            .WithPattern<IUiaExpandCollapsePattern>(new FakeExpandCollapsePattern(UiaExpandCollapseState.Collapsed)));
        var dropdown = new OpenedWindow(0x7700, "", "ComboLBox", Pid, "app");
        _probe.Setup(p => p.OpenedSince(It.IsAny<AppWindowSnapshot>())).Returns(new AppWindowsOpened([], [dropdown]));

        // Act
        var result = await ActAsync(combo, ElementActionKind.Expand);

        // Assert
        result.OpenedPopup.Should().Be(dropdown);
        _probe.Verify(p => p.Snapshot(It.Is<IReadOnlyCollection<int>>(ids => ids.Contains(Pid))), Times.Once);
    }

    [Fact]
    public async Task AnOpenedPopup_HasTheRefOfItsWindowsRootElement_RegisteredUnderItsOwnWindow()
    {
        // Arrange - the dropdown's window is in the tree (roadmap M3.F19)
        nint popupHandle = 0x7700;
        var combo = RefOf(new FakeUiaNode("ComboBox", "Font") { ActionPatterns = ["ExpandCollapse"], ProcessId = Pid }
            .WithPattern<IUiaExpandCollapsePattern>(new FakeExpandCollapsePattern(UiaExpandCollapseState.Collapsed)));
        var list = new FakeUiaNode("List", "Fonts") { ProcessId = Pid, NativeWindowHandle = popupHandle };
        _tree.WithWindow(popupHandle, list);
        AppWindow(popupHandle);
        _probe.Setup(p => p.OpenedSince(It.IsAny<AppWindowSnapshot>()))
            .Returns(new AppWindowsOpened([], [new OpenedWindow(popupHandle, "", "ComboLBox", Pid, "app")]));

        // Act
        var result = await ActAsync(combo, ElementActionKind.Expand);

        // Assert - a ref of the popup's window, as get_active_popups gives, that resolves to the popup's root element
        var popupRef = result.OpenedPopup!.Ref;
        popupRef.Should().NotBeNull();
        _registry.Lookup(popupRef!).WindowHandle.Should().Be(popupHandle);
        _registry.Resolve(popupRef!, CancellationToken.None).Element!.Node.Should().BeSameAs(list);
        _guard.Verify(g => g.CheckElementWindow(It.IsAny<InputTarget>(), popupHandle), Times.Once,
            "the popup's own window passes the target checks before it is read");
    }

    [Fact]
    public async Task AnOpenedPopup_ThatTheTargetChecksRefuse_IsNotRead_AndHasNoRef()
    {
        // Arrange - the policy denies the popup's process
        nint popupHandle = 0x7700;
        var combo = RefOf(new FakeUiaNode("ComboBox", "Font") { ActionPatterns = ["ExpandCollapse"], ProcessId = Pid }
            .WithPattern<IUiaExpandCollapsePattern>(new FakeExpandCollapsePattern(UiaExpandCollapseState.Collapsed)));
        _tree.WithWindow(popupHandle, new FakeUiaNode("List", "Fonts") { ProcessId = Pid });
        AppWindow(popupHandle);
        var dropdown = new OpenedWindow(popupHandle, "", "ComboLBox", Pid, "app");
        _probe.Setup(p => p.OpenedSince(It.IsAny<AppWindowSnapshot>())).Returns(new AppWindowsOpened([], [dropdown]));
        _guard.Setup(g => g.CheckElementWindow(It.IsAny<InputTarget>(), popupHandle)).Returns((InputTarget target, nint _) =>
            InputGuardResult.Refuse(InputErrorCode.TargetDeniedByPolicy, "Denied by the policy.", target));

        // Act
        var result = await ActAsync(combo, ElementActionKind.Expand);

        // Assert - the action's own result, the popup named without a ref
        result.Success.Should().BeTrue(result.Error);
        result.OpenedPopup.Should().Be(dropdown);
        _tree.ReadNodes.Should().NotContain("Fonts");
    }

    [Fact]
    public async Task AnOpenedPopup_WhoseRootCannotBeRead_HasNoRef_AndTheActionStillSucceeds()
    {
        nint popupHandle = 0x7700;
        var combo = RefOf(new FakeUiaNode("ComboBox", "Font") { ActionPatterns = ["ExpandCollapse"], ProcessId = Pid }
            .WithPattern<IUiaExpandCollapsePattern>(new FakeExpandCollapsePattern(UiaExpandCollapseState.Collapsed)));
        _tree.WithWindow(popupHandle, new FakeUiaNode("List", "Fonts") { ProcessId = Pid });
        AppWindow(popupHandle);
        _tree.FromHandleFailure = handle => handle == popupHandle ? new TimeoutException("no answer") : null;
        var dropdown = new OpenedWindow(popupHandle, "", "ComboLBox", Pid, "app");
        _probe.Setup(p => p.OpenedSince(It.IsAny<AppWindowSnapshot>())).Returns(new AppWindowsOpened([], [dropdown]));

        var result = await ActAsync(combo, ElementActionKind.Expand);

        result.Success.Should().BeTrue(result.Error);
        result.OpenedPopup.Should().Be(dropdown);
    }

    [Theory]
    [InlineData(ElementActionKind.Select, false, true)]
    [InlineData(ElementActionKind.AddToSelection, false, true)]
    [InlineData(ElementActionKind.RemoveFromSelection, true, false)]
    public async Task SelectionActions_ReportTheSelection(ElementActionKind action, bool before, bool after)
    {
        var item = RefOf(new FakeUiaNode("ListItem", "Bravo") { ActionPatterns = ["SelectionItem"] }
            .WithPattern<IUiaSelectionItemPattern>(new FakeSelectionItemPattern(before)));

        var result = await ActAsync(item, action);

        result.Method.Should().Be(ElementActionMethod.SelectionItem);
        result.After!.IsSelected.Should().Be(after);
        result.OutcomeVerified.Should().BeTrue();
    }

    [Fact]
    public async Task Scroll_UsesTheNearestScrollableAncestor_AndReportsThePercentAndItsRef()
    {
        // Arrange - an item inside a list that scrolls
        var scroll = new FakeScrollPattern(vertical: 0);
        var list = new FakeUiaNode("List", "Files") { OtherPatterns = UiaPatterns.Scroll, ProcessId = Pid }.WithPattern<IUiaScrollPattern>(scroll);
        _window.With(list);
        var item = RefOf(new FakeUiaNode("ListItem", "a.txt") { ProcessId = Pid }, list);

        // Act
        var result = await ActAsync(item, ElementActionKind.Scroll, direction: ElementScrollDirection.Down);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.Scroll);
        scroll.Scrolls.Should().Equal((UiaScrollAmount.NoAmount, UiaScrollAmount.LargeIncrement));
        result.Scroll!.VerticalPercent.Should().Be(25);
        result.Scroll.AtEnd.Should().BeFalse();
        result.Scroll.ContainerRef.Should().NotBeNull().And.NotBe(item);
        result.OutcomeVerified.Should().BeTrue();
    }

    [Fact]
    public async Task Scroll_OfAnItem_ReportsItsScrollableAncestorsPercent_BeforeAndAfter()
    {
        // Arrange - the item has no Scroll pattern: before and after carry the position of the list it scrolls (roadmap M3.F19)
        var scroll = new FakeScrollPattern(vertical: 40);
        var list = new FakeUiaNode("List", "Files") { OtherPatterns = UiaPatterns.Scroll, ProcessId = Pid }.WithPattern<IUiaScrollPattern>(scroll);
        _window.With(list);
        var item = RefOf(new FakeUiaNode("ListItem", "a.txt") { ProcessId = Pid }, list);

        // Act
        var result = await ActAsync(item, ElementActionKind.Scroll, direction: ElementScrollDirection.Down);

        // Assert
        result.Before!.VerticalScrollPercent.Should().Be(40);
        result.After!.VerticalScrollPercent.Should().Be(65);
        result.Before.HorizontalScrollPercent.Should().BeNull("the list does not scroll horizontally");
    }

    [Fact]
    public async Task Scroll_ToAPercent_SetsTheScrollPercentOnTheAxisOfItsDirection_AndIsVerified()
    {
        // Arrange - realize's scroll fallback puts a list back where it was (roadmap M3.F19)
        var scroll = new FakeScrollPattern(vertical: 100);
        var list = RefOf(new FakeUiaNode("List", "Files") { OtherPatterns = UiaPatterns.Scroll }.WithPattern<IUiaScrollPattern>(scroll));

        // Act
        var result = await CreateSut().ActAsync(new ElementActionRequest(list, ElementActionKind.Scroll, Direction: ElementScrollDirection.Up,
            ScrollPercent: 40));

        // Assert - one SetScrollPercent, not a page
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.Scroll);
        scroll.Vertical.Should().Be(40);
        scroll.Scrolls.Should().BeEmpty();
        result.Scroll!.VerticalPercent.Should().Be(40);
        result.OutcomeVerified.Should().BeTrue();
        _runner.Runs.Should().Be(1, "it is a pattern action like any scroll");
    }

    [Fact]
    public async Task Scroll_ToThePercentItIsAt_DoesNothing()
    {
        var scroll = new FakeScrollPattern(vertical: 40);
        var list = RefOf(new FakeUiaNode("List", "Files") { OtherPatterns = UiaPatterns.Scroll }.WithPattern<IUiaScrollPattern>(scroll));

        var result = await CreateSut().ActAsync(new ElementActionRequest(list, ElementActionKind.Scroll, Direction: ElementScrollDirection.Up,
            ScrollPercent: 40));

        result.Method.Should().Be(ElementActionMethod.None);
        result.OutcomeVerified.Should().BeTrue();
        _runner.Runs.Should().Be(0);
    }

    [Fact]
    public async Task Scroll_AtTheEnd_DoesNothing_AndSaysAtEnd()
    {
        var scroll = new FakeScrollPattern(vertical: 100);
        var list = RefOf(new FakeUiaNode("List", "Files") { OtherPatterns = UiaPatterns.Scroll }.WithPattern<IUiaScrollPattern>(scroll));

        var result = await ActAsync(list, ElementActionKind.Scroll, direction: ElementScrollDirection.Down);

        result.Method.Should().Be(ElementActionMethod.None);
        result.Scroll!.AtEnd.Should().BeTrue();
        scroll.Scrolls.Should().BeEmpty();
    }

    [Fact]
    public async Task SetRangeValue_SetsTheNumber_AndRefusesOneOutsideTheRange()
    {
        // Arrange
        var range = new FakeRangeValuePattern(10);
        var slider = RefOf(new FakeUiaNode("Slider", "Volume") { ActionPatterns = ["RangeValue"] }.WithPattern<IUiaRangeValuePattern>(range));

        // Act
        var set = await ActAsync(slider, ElementActionKind.SetRangeValue, "42.5");
        var outside = await ActAsync(slider, ElementActionKind.SetRangeValue, "150");

        // Assert
        set.After!.RangeValue.Should().Be(42.5);
        set.OutcomeVerified.Should().BeTrue();
        outside.ErrorCode.Should().Be("InvalidArguments");
        range.Value.Should().Be(42.5);
    }

    [Fact]
    public async Task WindowClose_OfATopLevelWindow_IsRefused_PointingToCloseWindow()
    {
        // Arrange - the element is the window itself
        var pattern = new FakeWindowPattern();
        _window.WithPattern<IUiaWindowPattern>(pattern);
        var window = _registry.Register(Handle, _tree.ReadElement(_window), new ElementOrigin(_registry.NextGeneration()))!;

        // Act
        var result = await ActAsync(window, ElementActionKind.WindowClose);

        // Assert
        result.ErrorCode.Should().Be("InvalidArguments");
        result.Error.Should().Contain("close_window");
        pattern.Closes.Should().Be(0, "the close guards of close_window must not be bypassed");
    }

    [Fact]
    public async Task WindowClose_OfAWindowInsideTheApplication_ClosesIt_AndIsVerifiedByItsGoing()
    {
        // Arrange - an MDI child: a window of its own, under the main window
        var pattern = new FakeWindowPattern();
        var child = new FakeUiaNode("Window", "report.txt") { OtherPatterns = UiaPatterns.Window, NativeWindowHandle = 0x5200, ProcessId = Pid };
        child.WithPattern<IUiaWindowPattern>(pattern);
        pattern.OnClose = child.Vanish;
        var childRef = RefOf(child);

        // Act
        var result = await ActAsync(childRef, ElementActionKind.WindowClose);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.Window);
        pattern.Closes.Should().Be(1);
        result.After.Should().BeNull();
        result.OutcomeVerified.Should().BeTrue();
    }

    [Fact]
    public async Task WindowClose_OfTheWindowsOwnElement_WithoutAHandleOfItsOwn_IsRefused()
    {
        // Arrange - the provider reports no native handle for the root element: it is still the top-level window
        var pattern = new FakeWindowPattern();
        var root = new FakeUiaNode("Window", "Main") { ProcessId = Pid, OtherPatterns = UiaPatterns.Window }.WithPattern<IUiaWindowPattern>(pattern);
        _tree.WithWindow(Handle, root);
        var rootRef = _registry.Register(Handle, _tree.ReadElement(root), new ElementOrigin(_registry.NextGeneration()))!;

        // Act
        var result = await ActAsync(rootRef, ElementActionKind.WindowClose);

        // Assert
        result.ErrorCode.Should().Be("InvalidArguments");
        result.Error.Should().Contain("close_window");
        pattern.Closes.Should().Be(0);
    }

    [Fact]
    public async Task WindowClose_OfAUwpAppsCoreWindow_IsRefused_PointingToItsFrameWindow()
    {
        // Arrange - a CoreWindow is a child of its ApplicationFrameWindow, but closing it ends the app
        const nint coreWindow = 0x5300;
        _windows.Setup(w => w.GetClassName(coreWindow)).Returns("Windows.UI.Core.CoreWindow");
        var pattern = new FakeWindowPattern();
        var core = new FakeUiaNode("Window", "Calculator") { OtherPatterns = UiaPatterns.Window, NativeWindowHandle = coreWindow, ProcessId = Pid };
        core.WithPattern<IUiaWindowPattern>(pattern);
        var coreRef = RefOf(core);

        // Act
        var result = await ActAsync(coreRef, ElementActionKind.WindowClose);

        // Assert
        result.ErrorCode.Should().Be("InvalidArguments");
        result.Error.Should().Contain($"close_window (handle {(long)Handle})");
        pattern.Closes.Should().Be(0);
    }

    [Fact]
    public async Task Realize_OfAnItemThatIsNotVirtualized_DoesNothing_AndSaysSo()
    {
        var item = RefOf(new FakeUiaNode("ListItem", "Item 00001"));

        var result = await ActAsync(item, ElementActionKind.Realize);

        result.Method.Should().Be(ElementActionMethod.None);
        result.OutcomeVerified.Should().BeTrue("it is on screen");
        result.Warnings.Should().Contain(w => w.Contains("not a virtualized item"));
    }

    [Fact]
    public async Task Realize_OfAnOffscreenItemThatCanNeitherBeRealizedNorScrolled_IsNotVerified()
    {
        // Arrange - no VirtualizedItem and no ScrollItem pattern: nothing can bring it on screen
        var item = RefOf(new FakeUiaNode("ListItem", "Row 80") { IsOffscreen = true });

        // Act
        var result = await ActAsync(item, ElementActionKind.Realize);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.None);
        result.OutcomeVerified.Should().BeFalse("realize's outcome is that the item is on screen, and it is not");
        result.After!.IsOffscreen.Should().BeTrue();
        result.Warnings.Should().Contain(w => w.Contains("cannot be scrolled into view"))
            .And.NotContain(w => w.Contains("does not show its effect"), "nothing was done that could still take effect");
    }

    #endregion

    #region realize (roadmap M3.10)

    /// <summary>
    /// A 10,000-item virtual list in the window, its first 30 items realized, and the ref of an item it has not realized,
    /// registered as find_ui_elements' searchVirtualized registers it: read property by property, since the placeholder fails
    /// a whole read (as WPF's does).
    /// </summary>
    private (FakeVirtualList List, string ItemRef) VirtualList(int index)
    {
        var list = new FakeVirtualList(10_000, realized: 30, i => $"Item {i:D5}", Pid);
        _window.With(list.List);
        var item = _tree.ReadVirtualizedItem(list.Items[index]).Element;
        var itemRef = _registry.Register(Handle, item, new ElementOrigin(_registry.NextGeneration()))!;
        return (list, itemRef);
    }

    [Fact]
    public async Task Realize_OfAnItemTheListHasNotRealized_RealizesIt_ThenScrollsItIntoView_OnTheActionRunner()
    {
        // Arrange
        var (list, item) = VirtualList(5000);

        // Act
        var result = await ActAsync(item, ElementActionKind.Realize);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.VirtualizedItem);
        result.Before!.IsOffscreen.Should().BeTrue();
        result.After!.IsOffscreen.Should().BeFalse();
        result.OutcomeVerified.Should().BeTrue();
        list.VirtualizedOf(5000).Realizes.Should().Be(1);
        list.ScrollItemOf(5000).Calls.Should().Be(1, "the fake's Realize leaves the item offscreen, as a provider that does not scroll");
        list.IsRealized(5000).Should().BeTrue();
        _runner.Runs.Should().Be(1, "Realize and ScrollIntoView are one pattern action, on the action runner");
    }

    [Fact]
    public async Task Realize_ThatBringsTheItemIntoViewItself_IsNotScrolledAgain()
    {
        // Arrange - WPF's Realize scrolls the item into view
        var (list, item) = VirtualList(5000);
        var node = list.Items[5000];
        list.VirtualizedOf(5000).OnRealize = () =>
        {
            node.Unrealized = false;
            list.List.With(node);
            node.IsOffscreen = false;
        };

        // Act
        var result = await ActAsync(item, ElementActionKind.Realize);

        // Assert
        result.OutcomeVerified.Should().BeTrue();
        list.ScrollItemOf(5000).Calls.Should().Be(0);
    }

    [Fact]
    public async Task Realize_ThatLeavesTheItemOffscreen_IsNotVerified()
    {
        var (list, item) = VirtualList(5000);
        list.ScrollItemOf(5000).OnScrollIntoView = null;

        var result = await ActAsync(item, ElementActionKind.Realize);

        result.Success.Should().BeTrue();
        result.OutcomeVerified.Should().BeFalse();
        result.Warnings.Should().Contain(w => w.Contains("does not show its effect"));
    }

    [Fact]
    public async Task Realize_OfAnOffscreenItemThatIsNotVirtualized_ScrollsItIntoView()
    {
        var scrollItem = new FakeScrollItemPattern();
        var node = new FakeUiaNode("ListItem", "Row 80") { IsOffscreen = true, OtherPatterns = UiaPatterns.ScrollItem };
        scrollItem.OnScrollIntoView = () => node.IsOffscreen = false;
        var item = RefOf(node.WithPattern<IUiaScrollItemPattern>(scrollItem));

        var result = await ActAsync(item, ElementActionKind.Realize);

        result.Method.Should().Be(ElementActionMethod.ScrollItem);
        result.OutcomeVerified.Should().BeTrue();
        result.Warnings.Should().Contain(w => w.Contains("only scrolled into view"));
    }

    [Fact]
    public async Task Realize_IsRefused_WhenTheTargetChecksRefuse_OrInputIsPaused_AndNothingIsRealized()
    {
        // Arrange
        var (list, item) = VirtualList(5000);
        _guard.Setup(g => g.CheckTarget(It.IsAny<InputTarget>())).Returns((InputTarget target) =>
            InputGuardResult.Refuse(InputErrorCode.TargetIsAgentHost, "The agent's own window.", target));

        // Act
        var refused = await ActAsync(item, ElementActionKind.Realize);
        _session.Pause(InputControlSources.Hotkey);
        var paused = await ActAsync(item, ElementActionKind.Realize);

        // Assert
        refused.ErrorCode.Should().Be("TargetIsAgentHost");
        paused.ErrorCode.Should().Be("PausedByUser");
        list.VirtualizedOf(5000).Realizes.Should().Be(0);
        list.ScrollItemOf(5000).Calls.Should().Be(0);
    }

    [Fact]
    public async Task SearchVirtualized_ThenRealize_PutsTheItemInTheTreeAndInView_WhereAPlainSearchFindsIt()
    {
        // Arrange - find_ui_elements' search with the same tree and registry
        var list = new FakeVirtualList(10_000, realized: 30, i => $"Item {i:D5}", Pid);
        _window.With(list.List);
        var search = new ElementSearchService(_tree, _worker, _registry, _windows.Object, Permissive.TargetPolicy);
        var query = new ElementQuery(Handle, Name: "Item 07500", Timeout: TimeSpan.FromSeconds(5));
        (await search.FindAsync(query)).MatchCount.Should().Be(0);
        var found = await search.FindAsync(query with { SearchVirtualized = true });
        var item = found.Elements.Should().ContainSingle().Subject;
        item.Virtualized.Should().BeTrue();

        // Act
        var result = await ActAsync(item.Ref!, ElementActionKind.Realize);

        // Assert - realized and on screen: the plain search (visible elements only) finds it, under the same ref
        result.Success.Should().BeTrue(result.Error);
        result.OutcomeVerified.Should().BeTrue();
        var after = await search.FindAsync(query);
        after.Elements.Should().ContainSingle().Which.Ref.Should().Be(item.Ref);
    }

    [Fact]
    public async Task RealizeByCriteria_TheSearchElementActionMakes_FindsThePlaceholder_AndRealizesIt()
    {
        // Arrange - the query element_action realize makes from its criteria (ElementActionTools.FindOneAsync): offscreen and
        // disabled elements included, two results to tell one from several, the lists' unrealized items too. The placeholder
        // fails a whole read, as WPF's does
        var list = new FakeVirtualList(10_000, realized: 30, i => $"Item {i:D5}", Pid);
        _window.With(list.List);
        var search = new ElementSearchService(_tree, _worker, _registry, _windows.Object, Permissive.TargetPolicy);
        var query = new ElementQuery(Handle, Name: "Item 09000", ControlTypes: ["ListItem"], VisibleOnly: false, EnabledOnly: false,
            MaxResults: 2, Detail: ElementDetail.Minimal, Timeout: TimeSpan.FromSeconds(5))
        {
            SearchVirtualized = true,
            IncludeHostPopups = true
        };

        // Act
        var found = await search.FindAsync(query);
        var result = await ActAsync(found.Elements!.Single().Ref!, ElementActionKind.Realize);

        // Assert - one match, complete; realized through its VirtualizedItem pattern and verified on screen
        (found.MatchCount, found.Truncated).Should().Be((1, false));
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.VirtualizedItem);
        result.OutcomeVerified.Should().BeTrue();
        result.Before!.IsOffscreen.Should().BeTrue();
        result.Before.IsPassword.Should().BeNull("the placeholder does not say, and it is not reported as one");
        list.IsRealized(9000).Should().BeTrue();
    }

    [Fact]
    public async Task RealizeByCriteria_OfAnExplorerPlaceholderWithoutARuntimeId_RealizesIt_AndReportsTheRealItemsRef()
    {
        // Arrange - File Explorer (roadmap M3.F37): the list returns a Custom placeholder without a runtime id for a file it has
        // not realized, which the action used to refuse ("The element has no runtime id")
        var list = new FakeVirtualList(10_000, realized: 30, i => $"Item {i:D5}", Pid).WithExplorerPlaceholders();
        _window.With(list.List);
        var search = new ElementSearchService(_tree, _worker, _registry, _windows.Object, Permissive.TargetPolicy);
        var query = new ElementQuery(Handle, Name: "Item 09000", ControlTypes: ["ListItem"], VisibleOnly: false, EnabledOnly: false,
            MaxResults: 2, Detail: ElementDetail.Minimal, Timeout: TimeSpan.FromSeconds(5))
        {
            SearchVirtualized = true,
            IncludeHostPopups = true
        };

        // Act
        var found = await search.FindAsync(query);
        var placeholder = found.Elements.Should().ContainSingle().Subject;
        var result = await ActAsync(placeholder.Ref!, ElementActionKind.Realize);

        // Assert - realized through the placeholder's VirtualizedItem pattern, verified on the real item, under the same ref
        (found.MatchCount, found.Truncated, placeholder.ControlType).Should().Be((1, false, "Custom"));
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.VirtualizedItem);
        result.Before!.IsOffscreen.Should().BeTrue();
        result.After!.IsOffscreen.Should().BeFalse();
        result.OutcomeVerified.Should().BeTrue();
        result.Ref.Should().Be(placeholder.Ref);
        list.IsRealized(9000).Should().BeTrue();
        var real = await search.FindAsync(new ElementQuery(Handle, Name: "Item 09000", ControlTypes: ["ListItem"], Timeout: TimeSpan.FromSeconds(5)));
        real.Elements.Should().ContainSingle().Which.Ref.Should().Be(result.Ref);
    }

    [Fact]
    public async Task RealizeByCriteria_ThroughTheTool_OfAnExplorerPlaceholder_IsDone()
    {
        // Arrange - the call measured on Explorer: handle, name, maxScrolls 20, and the natural controlType
        var list = new FakeVirtualList(300, realized: 42, i => $"item-{i:D3}.txt", Pid).WithExplorerPlaceholders();
        _window.With(list.List);
        var tool = new ElementActionTools(CreateSut(), new ElementSearchService(_tree, _worker, _registry, _windows.Object, Permissive.TargetPolicy), _registry, Permissive.HostConfirmation);

        // Act
        var result = await tool.ElementAction(ElementActionKind.Realize, handle: Handle, name: "item-250.txt", controlType: "ListItem",
            maxScrolls: 20).Payload<ElementActionResult>();

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Ref.Should().NotBeNull();
        result.OutcomeVerified.Should().BeTrue();
        list.IsRealized(250).Should().BeTrue();
        _registry.Resolve(result.Ref!, CancellationToken.None).Element!.Node.Should().BeSameAs(list.Items[250]);
    }

    [Fact]
    public async Task Realize_OfAnExplorerPlaceholder_IsRefused_WhenInputIsPaused_AndNothingIsRealized()
    {
        // Arrange
        var list = new FakeVirtualList(100, realized: 10, i => $"Item {i:D5}", Pid).WithExplorerPlaceholders();
        _window.With(list.List);
        var found = await new ElementSearchService(_tree, _worker, _registry, _windows.Object, Permissive.TargetPolicy).FindAsync(
            new ElementQuery(Handle, Name: "Item 00050", Timeout: TimeSpan.FromSeconds(5)) { SearchVirtualized = true });
        _session.Pause(InputControlSources.Hotkey);

        // Act
        var result = await ActAsync(found.Elements!.Single().Ref!, ElementActionKind.Realize);

        // Assert
        result.ErrorCode.Should().Be("PausedByUser");
        list.IsRealized(50).Should().BeFalse();
    }

    [Fact]
    public async Task Click_OnAnItemTheListHasNotRealized_IsElementOffscreen_AndPointsToRealize()
    {
        // Arrange
        var (list, item) = VirtualList(5000);

        // Act
        var result = await ActAsync(item, ElementActionKind.Click);

        // Assert - the ref resolves to the placeholder (not ElementStale), and nothing is done to an item not on screen
        result.ErrorCode.Should().Be("ElementOffscreen");
        result.Error.Should().Contain("realize");
        list.IsRealized(5000).Should().BeFalse();
    }

    [Fact]
    public async Task Realize_ThatLeavesTheItemUnrealized_IsNotVerified_AndTheItemIsNotReportedGone()
    {
        // Arrange - a provider whose Realize does nothing: the item is still a placeholder afterwards
        var (list, item) = VirtualList(5000);
        list.VirtualizedOf(5000).OnRealize = null;

        // Act
        var result = await ActAsync(item, ElementActionKind.Realize);

        // Assert - read again property by property, it is still there, offscreen
        result.Success.Should().BeTrue(result.Error);
        result.OutcomeVerified.Should().BeFalse();
        result.After!.IsOffscreen.Should().BeTrue();
        result.Warnings.Should().NotContain(w => w.Contains("gone"));
    }

    #endregion

    #region Blocking actions

    [Fact]
    public async Task AnActionStillBlockedAtTheTimeout_WithANewWindow_IsInvokedPendingModal()
    {
        // Arrange - a Win32 Invoke that waits for the dialog it opened
        _runner.Outcome = UiaActionStatus.Pending;
        var save = RefOf(Button("Save As..."));
        var dialog = new OpenedWindow(0x7800, "Save As", "#32770", Pid, "app");
        _probe.Setup(p => p.OpenedSince(It.IsAny<AppWindowSnapshot>())).Returns(new AppWindowsOpened([dialog], []));

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.Success.Should().BeTrue();
        result.Status.Should().Be(ElementActionStatus.InvokedPendingModal);
        result.OpenedPopup.Should().Be(dialog);
        result.OutcomeVerified.Should().BeNull();
        result.Warnings.Should().Contain(w => w.Contains("Save As"));
    }

    [Fact]
    public async Task AnActionStillBlockedAtTheTimeout_GivesTheDialogItWaitsFor_ItsRootsRef()
    {
        // Arrange - the dialog answers while the Invoke waits for it (roadmap M3.F19)
        _runner.Outcome = UiaActionStatus.Pending;
        var save = RefOf(Button("Save As..."));
        nint dialogHandle = 0x7800;
        _tree.WithWindow(dialogHandle, new FakeUiaNode("Window", "Save As") { ProcessId = Pid, NativeWindowHandle = dialogHandle });
        AppWindow(dialogHandle);
        _probe.Setup(p => p.OpenedSince(It.IsAny<AppWindowSnapshot>()))
            .Returns(new AppWindowsOpened([new OpenedWindow(dialogHandle, "Save As", "#32770", Pid, "app")], []));

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.Status.Should().Be(ElementActionStatus.InvokedPendingModal);
        _registry.Lookup(result.OpenedPopup!.Ref!).WindowHandle.Should().Be(dialogHandle);
    }

    [Fact]
    public async Task AnActionStillBlockedAtTheTimeout_WaitsForTheDialog_NotForAWindowAboveIt()
    {
        // Arrange - a hover card of the application showed above the dialog the Invoke waits for
        _runner.Outcome = UiaActionStatus.Pending;
        var save = RefOf(Button("Save As..."));
        var card = new OpenedWindow(0x7900, "", "Chrome_WidgetWin_1", Pid, "app");
        var dialog = new OpenedWindow(0x7800, "Save As", "#32770", Pid, "app");
        _probe.Setup(p => p.OpenedSince(It.IsAny<AppWindowSnapshot>())).Returns(new AppWindowsOpened([dialog], [card]));

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.Status.Should().Be(ElementActionStatus.InvokedPendingModal);
        result.OpenedPopup.Should().Be(dialog);
        result.Warnings.Should().Contain(w => w.Contains("2 new windows"));
    }

    [Fact]
    public async Task AnActionStillBlockedAtTheTimeout_WithOnlyAWindowThatIsNoDialog_IsActionTimedOut()
    {
        // Arrange - only a popup appeared (Explorer: a taskbar thumbnail the user hovered while the action was blocked)
        _runner.Outcome = UiaActionStatus.Pending;
        var save = RefOf(Button("Save"));
        var popup = new OpenedWindow(0x7900, "", "TaskListThumbnailWnd", Pid, "explorer");
        _probe.Setup(p => p.OpenedSince(It.IsAny<AppWindowSnapshot>())).Returns(new AppWindowsOpened([], [popup]));

        // Act
        var result = await ActAsync(save, ElementActionKind.Invoke);

        // Assert
        result.ErrorCode.Should().Be("ActionTimedOut");
        result.Status.Should().BeNull();
        result.Error.Should().Contain("no new dialog").And.Contain("may still take effect");
    }

    [Fact]
    public async Task AnActionStillBlockedAtTheTimeout_WithoutANewWindow_IsActionTimedOut()
    {
        _runner.Outcome = UiaActionStatus.Pending;
        var save = RefOf(Button("Save"));

        var result = await ActAsync(save, ElementActionKind.Invoke);

        result.ErrorCode.Should().Be("ActionTimedOut");
        result.Error.Should().Contain("may still take effect");
    }

    [Fact]
    public async Task WhenTooManyActionsAreBlocked_TheActionIsNotStarted()
    {
        _runner.Outcome = UiaActionStatus.Refused;
        var save = RefOf(Button("Save"));

        var result = await ActAsync(save, ElementActionKind.Invoke);

        result.ErrorCode.Should().Be("ActionsPending");
    }

    #endregion

    #region Mouse and keyboard

    [Fact]
    public async Task FallbackMouse_ActivatesTheWindow_AndClicksAtTheClickPoint_ThroughTheGuardedInput_OutsideTheGate()
    {
        // Arrange - a control with no pattern at all
        var tag = InputGate.TagFlow();
        var node = new FakeUiaNode("Custom", "Canvas button") { Bounds = new UiaRect(100, 200, 80, 24), ClickablePoint = new UiaPoint(130, 210) };
        var target = RefOf(node);
        var heldDuringClick = true;
        _input.Setup(i => i.Click(130, 210, InputTarget.Window(Handle, false), false, It.IsAny<CancellationToken>()))
            .Callback(() => heldDuringClick = InputGate.IsHeldBy(tag))
            .Returns(new ClickResult(true, 130, 210, "left") { ReceivingWindow = Main });

        // Act
        var result = await ActAsync(target, ElementActionKind.Click, fallback: ElementActionFallback.Mouse);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.Mouse);
        result.ReceivingWindow.Should().Be(Main);
        _foreground.Verify(f => f.EnsureForeground(Handle, It.IsAny<int>()), Times.Once);
        heldDuringClick.Should().BeFalse("the input service takes the gate itself; holding it here would deadlock");
    }

    [Fact]
    public async Task RightClick_IsAlwaysAGuardedMouseClick_AtTheCentreWhenTheProviderHasNoClickPoint()
    {
        // Arrange - UI Automation's hit test finds the button there
        var button = Button("Save");
        var target = RefOf(button);
        _tree.AtPoint = (_, _) => button;
        _input.Setup(i => i.RightClick(140, 212, It.IsAny<InputTarget>(), false, It.IsAny<CancellationToken>()))
            .Returns(new ClickResult(true, 140, 212, "right") { ReceivingWindow = Main });

        // Act
        var result = await ActAsync(target, ElementActionKind.RightClick);

        // Assert
        result.Method.Should().Be(ElementActionMethod.Mouse);
        result.Warnings.Should().BeNull();
        _input.Verify(i => i.RightClick(140, 212, InputTarget.Window(Handle, false), false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AClickPoint_ThatHitsAnElementInsideTheElement_IsOnTheElement()
    {
        // Arrange - a button's label is what the hit test finds
        var button = Button("Save");
        var target = RefOf(button);
        var label = new FakeUiaNode("Text", "Save") { ProcessId = Pid };
        button.With(label);
        _tree.AtPoint = (_, _) => label;
        _input.Setup(i => i.RightClick(140, 212, InputTarget.Window(Handle, false), false, It.IsAny<CancellationToken>()))
            .Returns(new ClickResult(true, 140, 212, "right") { ReceivingWindow = Main });

        // Act
        var result = await ActAsync(target, ElementActionKind.RightClick);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Warnings.Should().BeNull();
    }

    [Theory]
    [InlineData(ElementActionKind.RightClick, ElementActionFallback.None)]
    [InlineData(ElementActionKind.DoubleClick, ElementActionFallback.None)]
    [InlineData(ElementActionKind.Click, ElementActionFallback.Mouse)]
    public async Task AnElementAnotherElementCovers_IsNotClicked_AndIsTargetOccluded(ElementActionKind action, ElementActionFallback fallback)
    {
        // Arrange - a sticky header of the same window lies over the button wherever it is tried
        var target = RefOf(new FakeUiaNode("Custom", "Save") { ProcessId = Pid, Bounds = new UiaRect(100, 200, 80, 24) });
        var header = new FakeUiaNode("Pane", "Header") { ProcessId = Pid };
        _window.With(header);
        var tried = new List<(int X, int Y)>();
        _tree.AtPoint = (x, y) =>
        {
            tried.Add((x, y));
            return header;
        };

        // Act
        var result = await ActAsync(target, action, fallback: fallback);

        // Assert - the strict input mock has no click set up: nothing was sent
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("TargetOccluded");
        result.Error.Should().Contain("Nothing was clicked").And.Contain("scroll_into_view");
        tried.Should().Equal((140, 212), (120, 206), (160, 206), (120, 218), (160, 218));
        _input.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AClickPointThatIsCovered_GivesWayToAnotherPointOfTheBounds_ThatHitsTheElement()
    {
        // Arrange - the provider's clickable point lies under a banner, the centre does not
        var button = Button("Save");
        button.ClickablePoint = new UiaPoint(110, 205);
        var target = RefOf(button);
        var banner = new FakeUiaNode("Pane", "Cookie banner") { ProcessId = Pid };
        _window.With(banner);
        _tree.AtPoint = (x, y) => (x, y) == (110, 205) ? banner : button;
        _input.Setup(i => i.RightClick(140, 212, InputTarget.Window(Handle, false), false, It.IsAny<CancellationToken>()))
            .Returns(new ClickResult(true, 140, 212, "right") { ReceivingWindow = Main });

        // Act
        var result = await ActAsync(target, ElementActionKind.RightClick);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Warnings.Should().BeNull();
    }

    [Fact]
    public async Task AClickPointWhereOnlyAnAncestorIsFound_IsClicked_WithAWarningThatItWasNotVerified()
    {
        // Arrange - some providers do not hit-test their inner elements: the hit test finds the window itself
        var target = RefOf(Button("Save"));
        _tree.AtPoint = (_, _) => _window;
        _input.Setup(i => i.RightClick(140, 212, InputTarget.Window(Handle, false), false, It.IsAny<CancellationToken>()))
            .Returns(new ClickResult(true, 140, 212, "right") { ReceivingWindow = Main });

        // Act
        var result = await ActAsync(target, ElementActionKind.RightClick);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Warnings.Should().Contain(w => w.Contains("could not be checked"));
    }

    [Fact]
    public async Task AClickPoint_IsTriedOnlyInsideTheWindow()
    {
        // Arrange - the element reaches past the window's right edge (at 150): the points outside it are not tried
        var target = RefOf(new FakeUiaNode("Custom", "Wide") { ProcessId = Pid, Bounds = new UiaRect(100, 200, 200, 24) });
        _windows.Setup(w => w.GetWindowRect(Handle)).Returns((0, 0, 150, 400));
        var header = new FakeUiaNode("Pane", "Header") { ProcessId = Pid };
        _window.With(header);
        var tried = new List<(int X, int Y)>();
        _tree.AtPoint = (x, y) =>
        {
            tried.Add((x, y));
            return header;
        };

        // Act
        var result = await ActAsync(target, ElementActionKind.RightClick);

        // Assert
        result.ErrorCode.Should().Be("TargetOccluded");
        tried.Should().OnlyContain(p => p.X >= 100 && p.X < 150).And.Contain((125, 212));
    }

    [Fact]
    public async Task AGuardedClickTheInputGuardRefuses_ReportsItsCode()
    {
        var target = RefOf(Button("Save"));
        _input.Setup(i => i.DoubleClick(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<InputTarget>(), false, It.IsAny<CancellationToken>()))
            .Returns(new ClickResult(false, 140, 212, "double", "Covered by another window.", InputErrorCode.TargetOccluded));

        var result = await ActAsync(target, ElementActionKind.DoubleClick);

        result.ErrorCode.Should().Be("TargetOccluded");
        result.Method.Should().Be(ElementActionMethod.Mouse);
    }

    /// <summary>The input service's ModifiersHeld message, which names its own releaseHeldModifiers parameter.</summary>
    private const string ModifiersHeldMessage =
        "LeftCtrl is held down, by the user or stuck, so nothing (more) was clicked: with a modifier down, keys become shortcuts " +
        "and clicks become Ctrl- or Shift-clicks. If the user is using the keyboard, wait and try again. If nobody is pressing it, " +
        "pass releaseHeldModifiers: true (or call release_all_input with releaseHeldModifiers: true) to release it.";

    [Fact]
    public async Task AModifierHeldDown_IsModifiersHeld_WithAdviceThatElementActionCanFollow()
    {
        // Arrange - element_action has no releaseHeldModifiers: an agent that passed it would get the same refusal again
        var button = Button("Save");
        var target = RefOf(button);
        _tree.AtPoint = (_, _) => button;
        _input.Setup(i => i.RightClick(140, 212, It.IsAny<InputTarget>(), false, It.IsAny<CancellationToken>()))
            .Returns(new ClickResult(false, 140, 212, "right", ModifiersHeldMessage, InputErrorCode.ModifiersHeld) { HeldModifiers = ["LeftCtrl"] });

        // Act
        var result = await ActAsync(target, ElementActionKind.RightClick);

        // Assert
        result.ErrorCode.Should().Be("ModifiersHeld");
        result.Error.Should().Contain("LeftCtrl").And.Contain("release_all_input with releaseHeldModifiers: true")
            .And.NotContain("pass releaseHeldModifiers");
    }

    [Fact]
    public async Task AModifierHeldDown_WhileTyping_IsModifiersHeld_WithAdviceThatElementActionCanFollow()
    {
        // Arrange
        var name = RefOf(Edit(new FakeValuePattern("old")));
        _input.Setup(i => i.SendKeysAsync("^a", It.IsAny<InputTarget>(), false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SendKeysResult(false, "^a", ModifiersHeldMessage, InputErrorCode.ModifiersHeld));

        // Act
        var result = await ActAsync(name, ElementActionKind.SetValue, "Ada", ElementValueMode.Type);

        // Assert
        result.ErrorCode.Should().Be("ModifiersHeld");
        result.Error.Should().Contain("release_all_input").And.NotContain("pass releaseHeldModifiers");
    }

    [Fact]
    public async Task AWindowThatCannotBeActivated_GetsNoClick()
    {
        var target = RefOf(Button("Save"));
        _foreground.Setup(f => f.EnsureForeground(Handle, It.IsAny<int>())).Returns(new FocusOutcome
        {
            Target = Handle, IsForeground = false, ErrorCode = WindowErrorCode.FocusFailed, Error = "The lock refused it."
        });

        var result = await ActAsync(target, ElementActionKind.RightClick);

        result.ErrorCode.Should().Be("TargetNotForeground");
        _input.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(WindowErrorCode.Cloaked, "TargetNotForeground")]      // as the input tools report it
    [InlineData(WindowErrorCode.WindowHidden, "TargetNotForeground")]
    [InlineData(WindowErrorCode.FocusFailed, "TargetNotForeground")]
    [InlineData(WindowErrorCode.None, "TargetNotForeground")]
    [InlineData(WindowErrorCode.InvalidHandle, "InvalidHandle")]
    [InlineData(WindowErrorCode.NotResponding, "NotResponding")]
    [InlineData(WindowErrorCode.PausedByUser, "PausedByUser")]
    [InlineData(WindowErrorCode.TargetDeniedByPolicy, "TargetDeniedByPolicy")]
    public async Task AnActivationThatFails_IsReportedWithTheCodesTheInputPathUses(WindowErrorCode activation, string expected)
    {
        // Arrange
        var target = RefOf(Button("Save"));
        _foreground.Setup(f => f.EnsureForeground(Handle, It.IsAny<int>())).Returns(new FocusOutcome
        {
            Target = Handle, IsForeground = false, ErrorCode = activation, Error = "It did not come to the front."
        });

        // Act
        var result = await ActAsync(target, ElementActionKind.RightClick);

        // Assert
        result.ErrorCode.Should().Be(expected);
        result.Error.Should().Contain("It did not come to the front.");
        _input.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AMenuThatStaysOpen_IsTargetInMenuMode_ForAClick_WordedForTheClick()
    {
        // Arrange - activation could not close the menu (it ignores Esc)
        var target = RefOf(Button("Save"));
        _foreground.Setup(f => f.EnsureForeground(Handle, It.IsAny<int>()))
            .Returns(new FocusOutcome { Target = Handle, IsForeground = true, InMenuMode = true });

        // Act
        var result = await ActAsync(target, ElementActionKind.RightClick);

        // Assert
        result.ErrorCode.Should().Be("TargetInMenuMode");
        result.Error.Should().Contain("Nothing was clicked").And.NotContain("keys would");
        _input.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AMenuThatStaysOpen_IsTargetInMenuMode_ForKeys()
    {
        var name = RefOf(Edit(new FakeValuePattern("old")));
        _foreground.Setup(f => f.EnsureForeground(Handle, It.IsAny<int>()))
            .Returns(new FocusOutcome { Target = Handle, IsForeground = true, InMenuMode = true });

        var result = await ActAsync(name, ElementActionKind.SetValue, "Ada", ElementValueMode.Type);

        result.ErrorCode.Should().Be("TargetInMenuMode");
        result.Error.Should().Contain("keys would select menu items");
        _input.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SetValue_ModeType_ToAConfirmedHostOnARussianLayout_SendsCtrlAThenTheText_AsTheQuestionShowed()
    {
        // Arrange - the element's window is the agent's host, its keyboard layout Russian; the real input service sends, into a
        // fake input wrapper, and the user is asked through an MCP client
        var value = new FakeValuePattern("old");
        var name = RefOf(Edit(value));
        var wrapper = new FakeInputWrapper();
        using var session = new InputSession(wrapper);
        wrapper.BeforeSend = batch =>
        {
            if (batch.Any(e => e.Kind == InputEventKind.Unicode))
            {
                value.Value = "да";
            }
        };
        var input = new InputSimulationService(TestDataFactory.CreateMockMonitorService().Object, wrapper,
            TestDataFactory.CreateAllowingInputGuard(Main).Object, session, Permissive.PasteGuard, Permissive.Takeover,
            keyboardLayout: new FakeKeyboardLayoutWrapper { Layout = FakeKeyboardLayoutWrapper.Russian });
        var service = new ElementActionService(_tree, _worker, _registry, _guard.Object, session, _runner, _probe.Object, input,
            _foreground.Object, _windows.Object, _clipboard.Object)
        {
            SettleDelay = TimeSpan.Zero,
            GateTimeout = TimeSpan.FromSeconds(10),
            Clock = _clock,
            Sleep = _clock.Advance
        };
        _guard.Setup(g => g.HostWindowToConfirm(It.Is<InputTarget>(t => t.WindowHandle == Handle && t.AllowHostTarget)))
            .Returns(new HostWindowToConfirm(Main, false));
        var questions = new List<string>();
        var options = new ModelContextProtocol.Client.McpClientOptions
        {
            Handlers = new ModelContextProtocol.Client.McpClientHandlers
            {
                ElicitationHandler = (request, _) =>
                {
                    lock (questions)
                    {
                        questions.Add(request!.Message);
                    }

                    return ValueTask.FromResult(new ModelContextProtocol.Protocol.ElicitResult
                    {
                        Action = "accept",
                        Content = new Dictionary<string, JsonElement> { [UserConfirmation.ConfirmField] = JsonSerializer.SerializeToElement(true) }
                    });
                }
            }
        };
        var tools = new ElementActionTools(service, Mock.Of<IElementSearchService>(), _registry, new HostTargetConfirmation(_guard.Object, session));
        await using var server = await InProcessMcpServer.StartAsync([], builder => builder.AddToolErrorReporting().WithServerTools(tools),
            clientOptions: options);

        // Act
        var result = await server.CallToolAsync("element_action", new Dictionary<string, object?>
        {
            ["action"] = "set_value", ["ref"] = name, ["value"] = "да", ["mode"] = "type", ["allowHostTarget"] = true
        });

        // Assert - Ctrl+A, then the text as characters, as the question showed them
        var payload = JsonDocument.Parse(result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Single().Text).RootElement;
        payload.GetProperty("success").GetBoolean().Should().BeTrue(payload.ToString());
        var chords = SendKeysParser.Chords(wrapper.Batches.SelectMany(b => b).ToList());
        chords.Should().Equal(
            new KeyChord(KeyModifiers.Control, InputEventKind.VirtualKey, 0x41),
            new KeyChord(KeyModifiers.None, InputEventKind.Unicode, 'д'),
            new KeyChord(KeyModifiers.None, InputEventKind.Unicode, 'а'));
        questions.Should().ContainSingle().Which.Should().Contain("select all (Ctrl+A), then type").And.Contain("⟦да⟧");
    }

    [Fact]
    public async Task SetValue_ModeType_FocusesTheElement_SelectsAll_AndTypes_ThroughTheGuardedInput()
    {
        // Arrange
        var value = new FakeValuePattern("old");
        var name = RefOf(Edit(value));
        var keys = new List<string>();
        _input.Setup(i => i.SendKeysAsync(It.IsAny<string>(), InputTarget.Window(Handle, false), false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((string k, InputTarget _, bool _, int _, CancellationToken _) => keys.Add(k))
            .ReturnsAsync((string k, InputTarget _, bool _, int _, CancellationToken _) => new SendKeysResult(true, k) { ReceivingWindow = Main });
        _input.Setup(i => i.TypeTextAsync("Ada", 0, InputTarget.Window(Handle, false), false, It.IsAny<TextControlChars?>(), It.IsAny<TextInputMethod>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                keys.Add("Ada");
                value.Value = "Ada";
            })
            .ReturnsAsync(new TypeTextResult(true, 3, 3) { ReceivingWindow = Main });

        // Act
        var result = await ActAsync(name, ElementActionKind.SetValue, "Ada", ElementValueMode.Type);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.Keyboard);
        keys.Should().Equal("^a", "Ada");
        _tree.Reads.Should().Contain("SetFocus:Name");
        _foreground.Verify(f => f.EnsureForeground(Handle, It.IsAny<int>()), Times.Once);
        value.SetValues.Should().BeEmpty("mode type never uses the Value pattern");
        result.OutcomeVerified.Should().BeTrue();
        result.ReceivingWindow.Should().Be(Main);
    }

    [Fact]
    public async Task SetValue_ModeType_WhenFocusDoesNotLandOnTheElement_SendsNoKey()
    {
        // Arrange - select-all would reach whatever control has focus
        var name = RefOf(Edit(new FakeValuePattern("old")));
        _tree.SetFocusMovesFocus = false;

        // Act
        var result = await ActAsync(name, ElementActionKind.SetValue, "Ada", ElementValueMode.Type);

        // Assert
        result.ErrorCode.Should().Be("FocusNotOnElement");
        _input.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("List", ElementValueMode.Type)]   // Ctrl+A, Delete: every file of a folder to the Recycle Bin
    [InlineData("DataGrid", ElementValueMode.Type)]
    [InlineData("Pane", ElementValueMode.Paste)]
    [InlineData("Button", ElementValueMode.Type)] // a space would press it
    public async Task SetValue_ModeTypeOrPaste_OnAnElementThatIsNotATextField_SendsNoKey(string controlType, ElementValueMode mode)
    {
        // Arrange
        var container = RefOf(new FakeUiaNode(controlType, "Items View") { ProcessId = Pid, IsKeyboardFocusable = true });

        // Act
        var result = await ActAsync(container, ElementActionKind.SetValue, "", mode);

        // Assert
        result.ErrorCode.Should().Be("PatternNotSupported");
        result.Error.Should().Contain("text field");
        _input.VerifyNoOtherCalls();
        _tree.Reads.Should().NotContain(r => r.StartsWith("SetFocus:"));
    }

    [Fact]
    public async Task SetValue_ModeType_OnAGridCellWithAWritableValue_SendsNoKey()
    {
        // A grid's Ctrl+A selects every row, and Delete can delete them: only text controls take keys
        var cell = RefOf(new FakeUiaNode("DataItem", "Amount") { ActionPatterns = ["Value"], ProcessId = Pid, IsKeyboardFocusable = true }
            .WithPattern<IUiaValuePattern>(new FakeValuePattern("42")));

        var result = await ActAsync(cell, ElementActionKind.SetValue, "", ElementValueMode.Type);

        result.ErrorCode.Should().Be("PatternNotSupported");
        _input.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SetValue_ModeType_WhenFocusLandsOnAControlInsideTheElement_SendsNoKey()
    {
        // Arrange - an Edit whose SetFocus puts focus on a button inside it (a clear button): the keys would go there
        var edit = Edit(new FakeValuePattern("old"));
        var name = RefOf(edit);
        var clear = new FakeUiaNode("Button", "Clear") { ProcessId = Pid, IsKeyboardFocusable = true };
        edit.With(clear);
        _tree.SetFocusMovesFocus = false;
        _tree.Focused = clear;

        // Act
        var result = await ActAsync(name, ElementActionKind.SetValue, "Ada", ElementValueMode.Type);

        // Assert
        result.ErrorCode.Should().Be("FocusNotOnElement");
        _input.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SetValue_ModeType_WhenFocusMovesToAnotherControlBeforeSelectAll_SendsNoKey()
    {
        // Arrange - the user or a parallel call moves focus within the window after element_action checked it, before
        // Ctrl+A: the input guard runs the target's focus recheck inside its gate before the keys (roadmap M3.F17)
        var value = new FakeValuePattern("old");
        var name = RefOf(Edit(value));
        var search = new FakeUiaNode("Edit", "Search") { ProcessId = Pid, IsKeyboardFocusable = true };
        _input.Setup(i => i.SendKeysAsync("^a", It.IsAny<InputTarget>(), false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string k, InputTarget target, bool _, int _, CancellationToken _) =>
            {
                _tree.Focused = search;
                return SendKeysAsTheGuardWould(k, target);
            });

        // Act
        var result = await ActAsync(name, ElementActionKind.SetValue, "Ada", ElementValueMode.Type);

        // Assert
        result.ErrorCode.Should().Be("FocusNotOnElement");
        result.Error.Should().Contain("moved off the element").And.Contain("Nothing was typed");
        value.Value.Should().Be("old");
    }

    [Fact]
    public async Task SetValue_ModeType_WhenFocusMovesToAnotherControlAfterSelectAll_TypesNothing()
    {
        // Arrange - focus moves between Ctrl+A and the text, two calls of the input service
        var value = new FakeValuePattern("old");
        var name = RefOf(Edit(value));
        var search = new FakeUiaNode("Edit", "Search") { ProcessId = Pid, IsKeyboardFocusable = true };
        _input.Setup(i => i.SendKeysAsync("^a", It.IsAny<InputTarget>(), false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string k, InputTarget target, bool _, int _, CancellationToken _) => SendKeysAsTheGuardWould(k, target));
        _input.Setup(i => i.TypeTextAsync("Ada", 0, It.IsAny<InputTarget>(), false, It.IsAny<TextControlChars?>(), It.IsAny<TextInputMethod>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string text, int _, InputTarget target, bool _, TextControlChars? _, TextInputMethod _, CancellationToken _) =>
            {
                _tree.Focused = search;
                return target.FocusRecheck?.Invoke() is { } moved
                    ? new TypeTextResult(false, text.Length, 0, $"Nothing was typed. {moved.Error}", InputErrorCode.TargetLostFocus) { ReceivingWindow = Main }
                    : new TypeTextResult(true, text.Length, text.Length) { ReceivingWindow = Main };
            });

        // Act
        var result = await ActAsync(name, ElementActionKind.SetValue, "Ada", ElementValueMode.Type);

        // Assert
        result.ErrorCode.Should().Be("FocusNotOnElement");
        result.Error.Should().Contain("Only Ctrl+A was sent");
        value.Value.Should().Be("old");
    }

    [Fact]
    public async Task SetValue_ModeType_WhenFocusCannotBeReadInsideTheGate_SendsNoKey()
    {
        // Arrange - the application stops answering UI Automation after the first check: the recheck fails closed
        var name = RefOf(Edit(new FakeValuePattern("old")));
        _input.Setup(i => i.SendKeysAsync("^a", It.IsAny<InputTarget>(), false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string k, InputTarget target, bool _, int _, CancellationToken _) =>
            {
                _tree.FocusedException = new TimeoutException("The read did not finish in time.");
                return SendKeysAsTheGuardWould(k, target);
            });

        // Act
        var result = await ActAsync(name, ElementActionKind.SetValue, "Ada", ElementValueMode.Type);

        // Assert
        result.ErrorCode.Should().Be("OperationTimedOut");
        result.Error.Should().Contain("keyboard focus").And.Contain("Nothing was typed");
    }

    [Fact]
    public async Task SetValue_ModeType_WhenTheFocusRecheckTimeRanOutBeforeItWasAsked_SendsNoKey_AndBlamesNoApplication()
    {
        // Arrange - the recheck's deadline passed before its read was asked for: the worker starts none, the application is
        // never asked where focus is
        var worker = new ExpiringUiaWorker();
        var name = RefOf(Edit(new FakeValuePattern("old")));
        _input.Setup(i => i.SendKeysAsync("^a", It.IsAny<InputTarget>(), false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string k, InputTarget target, bool _, int _, CancellationToken _) =>
            {
                worker.Expired = true;
                return SendKeysAsTheGuardWould(k, target);
            });

        // Act
        var result = await CreateSut(worker: worker).ActAsync(new ElementActionRequest(name, ElementActionKind.SetValue, "Ada", ElementValueMode.Type));

        // Assert
        worker.ExpiredCalls.Should().Be(1);
        result.ErrorCode.Should().Be("OperationTimedOut");
        result.Error.Should().Contain("keyboard focus").And.Contain("was not asked").And.Contain("Nothing was typed")
            .And.NotContain("did not say in time").And.NotContain("did not answer");
    }

    /// <summary>The input service's answer to keys whose target's focus recheck, run by the guard inside the gate, refuses or not.</summary>
    private static SendKeysResult SendKeysAsTheGuardWould(string keys, InputTarget target) =>
        target.FocusRecheck?.Invoke() is { } moved
            ? new SendKeysResult(false, keys, $"Nothing was sent. {moved.Error}", InputErrorCode.TargetLostFocus) { ReceivingWindow = Main }
            : new SendKeysResult(true, keys) { ReceivingWindow = Main };

    [Fact]
    public async Task SetValue_ModeType_OnAnEditableComboBox_TypesIntoItsEdit()
    {
        // Arrange - an editable combo box takes its text in the Edit that is its child
        var combo = new FakeUiaNode("ComboBox", "Font") { ActionPatterns = ["Value"], ProcessId = Pid, IsKeyboardFocusable = true }
            .WithPattern<IUiaValuePattern>(new FakeValuePattern("Arial"));
        var comboRef = RefOf(combo);
        var text = new FakeUiaNode("Edit", "Font") { ProcessId = Pid, IsKeyboardFocusable = true };
        combo.With(text);
        _tree.SetFocusMovesFocus = false;
        _tree.Focused = text;
        _input.Setup(i => i.SendKeysAsync("^a", It.IsAny<InputTarget>(), false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SendKeysResult(true, "^a"));
        _input.Setup(i => i.TypeTextAsync("Calibri", 0, It.IsAny<InputTarget>(), false, It.IsAny<TextControlChars?>(), It.IsAny<TextInputMethod>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TypeTextResult(true, 7, 7));

        // Act
        var result = await ActAsync(comboRef, ElementActionKind.SetValue, "Calibri", ElementValueMode.Type);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.Method.Should().Be(ElementActionMethod.Keyboard);
    }

    [Fact]
    public async Task SetValue_ModePaste_IsRefused_WhenTheUserTurnedClipboardWritesOff()
    {
        // Arrange - HELMSMAN_EXCLUDE_TOOLS=set_clipboard: the user's clipboard must not be replaced
        var toolsets = ToolsetSelection.FromEnvironment(
            name => name == ToolsetSelection.ExcludeToolsVariable ? "set_clipboard" : null, Toolsets.Server);
        var name = RefOf(Edit(new FakeValuePattern("old")));

        // Act
        var result = await CreateSut(toolsets).ActAsync(new ElementActionRequest(name, ElementActionKind.SetValue, "Ada", ElementValueMode.Paste));

        // Assert
        result.ErrorCode.Should().Be("InvalidArguments");
        result.Error.Should().Contain("set_clipboard").And.Contain("mode type");
        _clipboard.Verify(c => c.SetText(It.IsAny<string>()), Times.Never);
        _guard.Verify(g => g.CheckTarget(It.IsAny<InputTarget>()), Times.Never);
    }

    [Fact]
    public async Task SetValue_ModePaste_TakesNoMoreThanSetClipboard()
    {
        var name = RefOf(Edit(new FakeValuePattern("old")));

        var result = await ActAsync(name, ElementActionKind.SetValue, new string('x', ClipboardService.MaxTextLength + 1), ElementValueMode.Paste);

        result.ErrorCode.Should().Be("InvalidArguments");
        _clipboard.Verify(c => c.SetText(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task SetValue_ModePaste_IntoAPasswordField_IsRefused_SoThePasswordNeverReachesTheClipboard()
    {
        var password = RefOf(Edit(new UnreadableValuePattern(), password: true));

        var result = await ActAsync(password, ElementActionKind.SetValue, "hunter2", ElementValueMode.Paste);

        result.ErrorCode.Should().Be("InvalidArguments");
        result.Error.Should().Contain("clipboard");
        _clipboard.Verify(c => c.SetText(It.IsAny<string>()), Times.Never);
        _input.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SetValue_ModePaste_PutsTheTextOnTheClipboardInsideTheGate_ThenPastesThroughTheGuardedInput()
    {
        // Arrange
        var tag = InputGate.TagFlow();
        var name = RefOf(Edit(new FakeValuePattern("old")));
        var heldWhileSet = false;
        _clipboard.Setup(c => c.SetText("Ada")).Callback(() => heldWhileSet = InputGate.IsHeldBy(tag)).Returns(new SetClipboardResult(true, 3));
        var keys = new List<string>();
        _input.Setup(i => i.SendKeysAsync(It.IsAny<string>(), It.IsAny<InputTarget>(), false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((string k, InputTarget _, bool _, int _, CancellationToken _) => keys.Add(k))
            .ReturnsAsync((string k, InputTarget _, bool _, int _, CancellationToken _) => new SendKeysResult(true, k));

        // Act
        var result = await ActAsync(name, ElementActionKind.SetValue, "Ada", ElementValueMode.Paste);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        heldWhileSet.Should().BeTrue("set_clipboard replaces the clipboard inside the gate too");
        keys.Should().Equal("^a", "^v");
    }

    [Fact]
    public async Task AppendText_ModeType_GoesToTheEnd_InsteadOfSelectingAll()
    {
        var name = RefOf(Edit(new FakeValuePattern("Hello")));
        var keys = new List<string>();
        _input.Setup(i => i.SendKeysAsync(It.IsAny<string>(), It.IsAny<InputTarget>(), false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((string k, InputTarget _, bool _, int _, CancellationToken _) => keys.Add(k))
            .ReturnsAsync((string k, InputTarget _, bool _, int _, CancellationToken _) => new SendKeysResult(true, k));
        _input.Setup(i => i.TypeTextAsync(", world", 0, It.IsAny<InputTarget>(), false, It.IsAny<TextControlChars?>(), It.IsAny<TextInputMethod>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TypeTextResult(true, 7, 7));

        var result = await ActAsync(name, ElementActionKind.AppendText, ", world", ElementValueMode.Type);

        result.Success.Should().BeTrue(result.Error);
        keys.Should().Equal("^{END}");
    }

    [Fact]
    public async Task Focus_ActivatesTheWindow_AndSetsFocus()
    {
        var name = RefOf(Edit(new FakeValuePattern("")));

        var result = await ActAsync(name, ElementActionKind.Focus);

        result.Method.Should().Be(ElementActionMethod.Focus);
        result.After!.HasKeyboardFocus.Should().BeTrue();
        result.OutcomeVerified.Should().BeTrue();
        _foreground.Verify(f => f.EnsureForeground(Handle, It.IsAny<int>()), Times.Once);
    }

    #endregion

    #region Capture freshness

    private Task<ElementActionResult> ActTellingAsync(ICaptureFreshness freshness, string elementRef, ElementActionKind action) =>
        CreateSut(captureFreshness: freshness).ActAsync(new ElementActionRequest(elementRef, action));

    [Fact]
    public async Task APatternActionThatCompleted_TellsTheCaptureFreshnessStoreItsWindow()
    {
        // Arrange - input that a capture of the window should show (warning CaptureUnchangedAfterInput)
        var freshness = new Mock<ICaptureFreshness>();
        var save = RefOf(Button("Save"));

        // Act
        var result = await ActTellingAsync(freshness.Object, save, ElementActionKind.Invoke);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        freshness.Verify(f => f.InputSent(Handle, false), Times.Once);
    }

    [Fact]
    public async Task AFocusActionThatCompleted_TellsTheCaptureFreshnessStoreItsWindow()
    {
        // Arrange
        var freshness = new Mock<ICaptureFreshness>();
        var name = RefOf(Edit(new FakeValuePattern("")));

        // Act
        var result = await ActTellingAsync(freshness.Object, name, ElementActionKind.Focus);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        freshness.Verify(f => f.InputSent(Handle, false), Times.Once);
    }

    [Fact]
    public async Task SetValue_ModeType_WhoseFocusLanded_TellsTheCaptureFreshnessStoreItsWindowOnce()
    {
        // Arrange - the keys go through the input service (mocked here), which tells the store itself; SetFocus is told here
        var freshness = new Mock<ICaptureFreshness>();
        var name = RefOf(Edit(new FakeValuePattern("old")));
        _input.Setup(i => i.SendKeysAsync(It.IsAny<string>(), It.IsAny<InputTarget>(), false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string k, InputTarget _, bool _, int _, CancellationToken _) => new SendKeysResult(true, k) { ReceivingWindow = Main });
        _input.Setup(i => i.TypeTextAsync("Ada", 0, It.IsAny<InputTarget>(), false, It.IsAny<TextControlChars?>(), It.IsAny<TextInputMethod>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TypeTextResult(true, 3, 3) { ReceivingWindow = Main });

        // Act
        await CreateSut(captureFreshness: freshness.Object)
            .ActAsync(new ElementActionRequest(name, ElementActionKind.SetValue, "Ada", ElementValueMode.Type));

        // Assert
        freshness.Verify(f => f.InputSent(Handle, false), Times.Once);
    }

    [Fact]
    public async Task SetValue_ModeType_WhenFocusDoesNotLandOnTheElement_TellsNothing()
    {
        // Arrange - FocusNotOnElement: nothing was typed, so a capture should not expect a change
        var freshness = new Mock<ICaptureFreshness>();
        var name = RefOf(Edit(new FakeValuePattern("old")));
        _tree.SetFocusMovesFocus = false;

        // Act
        var result = await CreateSut(captureFreshness: freshness.Object)
            .ActAsync(new ElementActionRequest(name, ElementActionKind.SetValue, "Ada", ElementValueMode.Type));

        // Assert
        result.ErrorCode.Should().Be("FocusNotOnElement");
        freshness.Verify(f => f.InputSent(It.IsAny<nint>(), It.IsAny<bool>()), Times.Never);
    }

    [Theory]
    [InlineData(UiaActionStatus.Pending)]
    [InlineData(UiaActionStatus.Refused)]
    public async Task APatternActionThatDidNotComplete_TellsNothing(UiaActionStatus outcome)
    {
        // Arrange
        _runner.Outcome = outcome;
        var freshness = new Mock<ICaptureFreshness>();
        var save = RefOf(Button("Save"));

        // Act
        await ActTellingAsync(freshness.Object, save, ElementActionKind.Invoke);

        // Assert
        freshness.Verify(f => f.InputSent(It.IsAny<nint>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task APatternActionTheApplicationRefused_TellsNothing()
    {
        // Arrange
        var freshness = new Mock<ICaptureFreshness>();
        var save = RefOf(Button("Save", new FakeInvokePattern { OnInvoke = () => throw new InvalidOperationException("disabled") }));

        // Act
        var result = await ActTellingAsync(freshness.Object, save, ElementActionKind.Invoke);

        // Assert
        result.ErrorCode.Should().Be("ActionFailed");
        freshness.Verify(f => f.InputSent(It.IsAny<nint>(), It.IsAny<bool>()), Times.Never);
    }

    #endregion

    #region Arguments

    [Theory]
    [InlineData(ElementActionKind.SetValue, null, ElementValueMode.Value, null, "set_value needs value")]
    [InlineData(ElementActionKind.AppendText, "", ElementValueMode.Value, null, "append_text needs value")]
    [InlineData(ElementActionKind.SetRangeValue, "lots", ElementValueMode.Value, null, "a number")]
    [InlineData(ElementActionKind.Toggle, "maybe", ElementValueMode.Value, null, "on, off or indeterminate")]
    [InlineData(ElementActionKind.Scroll, null, ElementValueMode.Value, null, "needs direction")]
    [InlineData(ElementActionKind.Invoke, "x", ElementValueMode.Value, null, "value is for")]
    [InlineData(ElementActionKind.Invoke, null, ElementValueMode.Type, null, "mode is for")]
    [InlineData(ElementActionKind.Invoke, null, ElementValueMode.Value, ElementScrollDirection.Up, "direction is for")]
    [InlineData(ElementActionKind.MenuPath, null, ElementValueMode.Value, null, "menu_path needs value")]
    [InlineData(ElementActionKind.MenuPath, "File>>Save", ElementValueMode.Value, null, "empty item")]
    public void ArgumentError_NamesWhatDoesNotFitTheAction(
        ElementActionKind action, string? value, ElementValueMode mode, ElementScrollDirection? direction, string expected)
    {
        ElementActionService.ArgumentError(new ElementActionRequest("w1e1", action, value, mode, direction))
            .Should().Contain(expected);
    }

    [Theory]
    [InlineData(ElementActionKind.Invoke, null, 40.0, "scrollPercent is for scroll")]
    [InlineData(ElementActionKind.Scroll, ElementScrollDirection.Up, 140.0, "0 to 100")]
    [InlineData(ElementActionKind.Scroll, ElementScrollDirection.Up, double.NaN, "0 to 100")]
    public void ArgumentError_RefusesAScrollPercent_OtherThanForScroll_OrOutsideTheRange(
        ElementActionKind action, ElementScrollDirection? direction, double percent, string expected)
    {
        ElementActionService.ArgumentError(new ElementActionRequest("w1e1", action, Direction: direction, ScrollPercent: percent))
            .Should().Contain(expected);
    }

    [Fact]
    public void ArgumentError_RefusesFallbackMouse_ForAnActionAClickDoesNotDo()
    {
        ElementActionService.ArgumentError(new ElementActionRequest("w1e1", ElementActionKind.Expand, Fallback: ElementActionFallback.Mouse))
            .Should().Contain("fallback mouse");
        ElementActionService.ArgumentError(new ElementActionRequest("w1e1", ElementActionKind.Click, Fallback: ElementActionFallback.Mouse))
            .Should().BeNull();

        // menu_path's items are expanded and invoked through their patterns only: a mouse fallback is refused, not ignored
        ElementActionService.ArgumentError(new ElementActionRequest("w1e1", ElementActionKind.MenuPath, "File>Save As",
                Fallback: ElementActionFallback.Mouse))
            .Should().Contain("fallback mouse");
    }

    [Fact]
    public async Task MenuPath_IsNoActionOnOneElement_ForTheService_AndIsRefusedBeforeAnythingIsRead()
    {
        ElementActionService.ArgumentError(new ElementActionRequest("w1e1", ElementActionKind.MenuPath, "File>Save As")).Should().BeNull();

        var result = await ActAsync("w1e1", ElementActionKind.MenuPath, "File>Save As");

        result.ErrorCode.Should().Be(ToolErrorReporting.InvalidArgumentsErrorCode);
        result.Error.Should().Contain("item by item");
        _guard.Verify(g => g.CheckTarget(It.IsAny<InputTarget>()), Times.Never);
    }

    [Fact]
    public async Task ActAsync_WithArgumentsThatDoNotFit_DoesNothing()
    {
        var result = await ActAsync("w1e1", ElementActionKind.SetValue);

        result.ErrorCode.Should().Be(ToolErrorReporting.InvalidArgumentsErrorCode);
        _guard.Verify(g => g.CheckTarget(It.IsAny<InputTarget>()), Times.Never);
    }

    #endregion

    #region A ref moved to a re-created element

    /// <summary>
    /// Window > Document "Page 1" > Button "Confirm", found by a search that proved its criteria unique in the window; then
    /// the page moves on: Page 1 is gone and Page 2 has its own Confirm button. Returns the ref and the new button's Invoke.
    /// </summary>
    private (string ConfirmRef, FakeInvokePattern NextInvoke, FakeUiaNode Next) NextPagesLookAlike()
    {
        var first = Button("Confirm");
        var page1 = new FakeUiaNode("Document", "Page 1") { ProcessId = Pid };
        _window.With(page1);
        page1.With(first);
        var confirmRef = _registry.Register(Handle, _tree.ReadElement(first),
            new ElementOrigin(_registry.NextGeneration(), new ElementCriteria(Name: "Confirm", ControlTypes: ["Button"]), Unique: true))!;
        first.Vanish();
        page1.Vanish();
        var nextInvoke = new FakeInvokePattern();
        var next = Button("Confirm", nextInvoke);
        _window.With(new FakeUiaNode("Document", "Page 2") { ProcessId = Pid }.With(next));
        return (confirmRef, nextInvoke, next);
    }

    [Fact]
    public async Task ARefMovedToAReCreatedLookAlike_IsRefused_AndNothingIsDone()
    {
        // Arrange - an invoke that timed out on page 1 is retried on the same ref after the page moved on
        var (confirmRef, nextInvoke, _) = NextPagesLookAlike();

        // Act
        var result = await ActAsync(confirmRef, ElementActionKind.Invoke);
        var again = await ActAsync(confirmRef, ElementActionKind.Invoke);

        // Assert - refused, also on a retry, until a read returns the element again
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.ElementStale));
        result.RefMoved.Should().BeTrue();
        result.Error.Should().Contain("re-created").And.Contain("find_ui_elements");
        again.ErrorCode.Should().Be(nameof(UIElementErrorCode.ElementStale));
        nextInvoke.Invokes.Should().Be(0);
        _runner.Runs.Should().Be(0);
    }

    [Fact]
    public async Task ARefMovedToAReCreatedElement_IsActedOn_OnceAReadReturnedItAgain()
    {
        // Arrange - the agent read the page again: the search returns the moved ref for the element it now names
        var (confirmRef, nextInvoke, next) = NextPagesLookAlike();
        (await ActAsync(confirmRef, ElementActionKind.Invoke)).RefMoved.Should().BeTrue();
        var read = _registry.Register(Handle, _tree.ReadElement(next), new ElementOrigin(_registry.NextGeneration()));

        // Act
        var result = await ActAsync(read!, ElementActionKind.Invoke);

        // Assert
        read.Should().Be(confirmRef);
        result.Success.Should().BeTrue(result.Error);
        result.RefMoved.Should().BeNull();
        nextInvoke.Invokes.Should().Be(1);
    }

    #endregion

    /// <summary>A password field's Value pattern: it counts the reads of its value, which must never happen.</summary>
    private sealed class UnreadableValuePattern : IUiaValuePattern
    {
        public string? Set { get; private set; }

        public int Reads { get; private set; }

        public string? Value
        {
            get
            {
                Reads++;
                return "hunter2-before";
            }
        }

        public bool IsReadOnly => false;

        public void SetValue(string value) => Set = value;
    }

    /// <summary>An MSAA pattern that records every member used, which must not happen for a password field.</summary>
    private sealed class RecordingLegacyPattern : IUiaLegacyIAccessiblePattern
    {
        public List<string> Calls { get; } = [];

        public string? DefaultAction
        {
            get
            {
                Calls.Add(nameof(DefaultAction));
                return "Press";
            }
        }

        public void DoDefaultAction() => Calls.Add(nameof(DoDefaultAction));
    }
}
