using System.Text.Json;
using Helmsman.Infrastructure;
using Helmsman.Tools;

namespace Helmsman.Tests.Unit.Services;

/// <summary>
/// get_desktop_state's observation (roadmap M3.12): the window in front, the cursor, the keys and the pause always; the
/// windows, the focused element, the target's popups and elements (with refs, through the shared reads) and a capture as
/// asked; one deadline for all of it, with partial results and an error per part that was not read.
/// </summary>
public class DesktopStateServiceTests
{
    private const ushort VkCapital = 0x14;
    private const ushort VkLControl = 0xA2;

    /// <summary>
    /// How long a test waits in real time for a call to return once its clock (<see cref="ManualTimerClock"/>) has passed
    /// what the call waits for: only a guard against a call that never returns, far above what a busy machine adds.
    /// </summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
    private static readonly nint Notepad = 0x1A0B2C;
    private static readonly nint Terminal = 0x2C0D4E;
    private static readonly nint Menu = 0x260A38;
    private static readonly nint KeePass = 0x3C1F50;

    private readonly Mock<IWindowService> _windows = new();
    private readonly FakeInputWrapper _input = new();
    private readonly InputSession _session;
    private readonly Mock<IElementInspectionService> _inspection = new();
    private readonly Mock<IUIElementService> _elements = new();
    private readonly Mock<IPopupService> _popups = new();
    private readonly Mock<IScreenshotService> _screenshots = new();
    private readonly Mock<IProcessSecurityProbe> _security = new();
    private readonly List<(nint Handle, UIElementFilter? Filter)> _walks = [];
    private ITargetPolicy _policy = new TargetPolicy(TargetPolicySettings.Default, Permissive.Windows);
    private ToolsetSelection? _toolsets;

    public DesktopStateServiceTests()
    {
        _session = new InputSession(_input);
        var notepad = Window(Notepad, "notes.txt - Notepad", "notepad");
        var terminal = Window(Terminal, "pwsh", "WindowsTerminal") with { IsAgentHost = true };
        var all = new List<WindowInfo> { notepad, terminal, Window(KeePass, "Passwords.kdbx - KeePass", "KeePass") };
        all.AddRange(Enumerable.Range(1, 30).Select(i => Window(0x400000 + i, $"Window {i}", "app")));

        _windows.Setup(w => w.GetForegroundWindow()).Returns(notepad);
        _windows.Setup(w => w.GetAllWindows(It.IsAny<bool>())).Returns(all);
        _windows.Setup(w => w.IsValidWindow(It.IsAny<nint>())).Returns((nint h) => all.Any(w => w.Handle == h));
        _windows.Setup(w => w.GetWindowInfo(It.IsAny<nint>())).Returns((nint h) => all.FirstOrDefault(w => w.Handle == h));
        _input.MovePointer(640, 360);
        _security.Setup(p => p.GetSessionLock()).Returns(SessionLockState.Unlocked);

        _inspection.Setup(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusedElementResult(true,
                new UIElementDetails("Text editor", "Document", "RichEditD2DPT", "RichEditD2DPT", "Win32", new BoundsDto(8, 80, 1200, 700),
                    true, false, true, true, false, ["Value"], Value: "secret draft", Ref: "w4120035e3"),
                Notepad, "notes.txt - Notepad", 4242, "notepad", 3));
        _elements.Setup(e => e.GetUIElementsAsync(It.IsAny<nint>(), It.IsAny<int>(), It.IsAny<UIElementFilter?>(),
                It.IsAny<IProgress<OperationProgress>?>(), It.IsAny<CancellationToken>()))
            .Callback((nint handle, int _, UIElementFilter? filter, IProgress<OperationProgress>? _, CancellationToken _) =>
            {
                lock (_walks)
                {
                    _walks.Add((handle, filter));
                }
            })
            .ReturnsAsync((nint handle, int depth, UIElementFilter? _, IProgress<OperationProgress>? _, CancellationToken _) =>
                handle == Menu
                    ? Walk(handle, Element("w4120036e1", "MenuItem", "Delete"), Element("w4120036e2", "MenuItem", "Rename"))
                    : Walk(handle, Element("w4120035e7", "Button", "Save"), Element("w4120035e8", "Edit", "File name")));
        _popups.Setup(p => p.GetActivePopupsAsync(It.IsAny<nint>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>()))
            .ReturnsAsync((nint window, TimeSpan _, CancellationToken _, TimeSpan? _) => new ActivePopupsResult(true, window, "notes.txt - Notepad", true,
                [new ActivePopup("w4120036e0", Menu, PopupKind.Menu, null, "#32768", 4242, "notepad", null, new BoundsDto(600, 200, 200, 300), "Menu")],
                2));
        _popups.Setup(p => p.IsInForeground(It.IsAny<nint>())).Returns(false);
        _popups.Setup(p => p.GetPopupList(It.IsAny<nint>())).Returns(new PopupList([], false));
    }

    /// <param name="clock">The clock of the deadline: a test that moves it decides when the deadline passes. Default the system clock.</param>
    private DesktopStateService CreateSut(TimeProvider? clock = null) => new(
        _windows.Object, _session, _input, _inspection.Object, _elements.Object, _popups.Object, _screenshots.Object, _policy,
        _security.Object, _toolsets, clock);

    private static WindowInfo Window(nint handle, string title, string process) =>
        new(handle, title, process, 4000 + (int)(handle % 1000), new WindowRect(0, 0, 1280, 720), WindowState.Normal, true, 0);

    private static UIElementInfo Element(string elementRef, string type, string name) =>
        new(name, type, null, new BoundsDto(10, 20, 80, 24), true, false, Ref: elementRef);

    private static UIElementResult Walk(nint handle, params UIElementInfo[] elements) =>
        new(true, handle, "title", elements, elements.Length, 10, 5);

    private static DesktopStateRequest Request(
        nint? window = null, IReadOnlySet<DesktopStateSection>? include = null, int maxElements = 80, ElementSearchScope? scope = null,
        int maxWindows = 20, TimeSpan? timeout = null) =>
        new(window, include ?? DesktopStateRequest.DefaultInclude, maxElements, InteractableOnly: true, scope, maxWindows,
            ScreenshotMaxLongEdge: 1280, timeout ?? TimeSpan.FromSeconds(5));

    [Fact]
    public async Task TheDefaultObservation_ReadsTheWindowInFront_AndEverySectionButTheScreenshot()
    {
        // Arrange
        _input.Press(VkLControl);
        _input.Toggled.Add(VkCapital);

        // Act
        var (state, image) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        // Assert
        state.Success.Should().BeTrue();
        state.Errors.Should().BeNull();
        state.WindowHandle.Should().Be(Notepad);
        state.WindowTitle.Should().Be("notes.txt - Notepad");
        state.Foreground.Should().Be(new DesktopWindow(Notepad, "notes.txt - Notepad", "notepad", 4000 + (int)(Notepad % 1000)));
        state.Cursor.Should().Be(new ScreenPoint(640, 360));
        state.Input.Paused.Should().BeFalse();
        state.Input.ModifiersDown.Should().ContainSingle().Which.Should().Contain("Ctrl");
        state.Input.CapsLock.Should().BeTrue();
        state.Focus!.Ref.Should().Be("w4120035e3");
        state.Focus.ControlType.Should().Be("Document");
        state.Focus.WindowHandle.Should().Be(Notepad);
        state.Popups.Should().ContainSingle().Which.Ref.Should().Be("w4120036e0");
        state.Elements!.Text.Should().Be("w4120035e7 Button 'Save' @10,20 80x24\nw4120035e8 Edit 'File name' @10,20 80x24");
        state.Elements.Count.Should().Be(2);
        state.Elements.Scope.Should().Be(ElementSearchScope.Window);
        state.Screenshot.Should().BeNull();
        image.Should().BeNull();
        _screenshots.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TheParts_OfOneRead_ShareOneProcessList_AndTheNextReadTakesANewOne()
    {
        // Arrange - the popups and the walk (its warm-up) each list the processes, as the real services do
        var snapshots = 0;
        var processes = new NativeProcessWrapper(snapshot: () =>
        {
            Interlocked.Increment(ref snapshots);
            return new Dictionary<int, (int ParentProcessId, string ImageName)>();
        });
        _popups.Setup(p => p.GetPopupList(It.IsAny<nint>())).Returns(() =>
        {
            processes.GetProcessList();
            return new PopupList([], false);
        });
        _popups.Setup(p => p.GetActivePopupsAsync(
                It.IsAny<nint>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>()))
            .Returns((nint window, TimeSpan _, CancellationToken _, TimeSpan? _) => Task.Run(() =>
            {
                processes.GetProcessList();
                return new ActivePopupsResult(true, window, "notes.txt - Notepad", true, [], 2);
            }));
        _elements.Setup(e => e.GetUIElementsAsync(It.IsAny<nint>(), It.IsAny<int>(), It.IsAny<UIElementFilter?>(),
                It.IsAny<IProgress<OperationProgress>?>(), It.IsAny<CancellationToken>()))
            .Returns((nint handle, int _, UIElementFilter? _, IProgress<OperationProgress>? _, CancellationToken _) => Task.Run(() =>
            {
                processes.GetProcessList();
                return Walk(handle, Element("w4120035e7", "Button", "Save"));
            }));
        var sut = CreateSut();

        // Act
        await sut.GetStateAsync(Request(), CancellationToken.None);
        var afterOne = Volatile.Read(ref snapshots);
        await sut.GetStateAsync(Request(), CancellationToken.None);

        // Assert - a second look reads the processes again
        afterOne.Should().Be(1);
        Volatile.Read(ref snapshots).Should().Be(2);
    }

    [Fact]
    public async Task TheElements_AreReadThroughTheSharedWalk_WithItsFiltersAndWarmUp()
    {
        await CreateSut().GetStateAsync(Request(maxElements: 40), CancellationToken.None);

        var (handle, filter) = _walks.Should().ContainSingle().Subject;
        handle.Should().Be(Notepad);
        filter!.InteractableOnly.Should().BeTrue();
        filter.VisibleOnly.Should().BeTrue();
        filter.MaxElements.Should().Be(40);
        filter.AccessibilityWarmupBudget.Should().NotBeNull("web content is warmed up as get_ui_elements does");
    }

    [Fact]
    public async Task APlainRead_AsksForNoComparison_AndCarriesNoStamps()
    {
        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        _walks.Should().ContainSingle().Which.Filter!.ForComparison.Should().BeFalse();
        state.Elements!.Stamps.Should().BeNull("a plain read costs and returns what it did before observe 'changes'");
    }

    [Fact]
    public async Task AComparisonRead_PassesTheComparisonFilter_AndCarriesOneStampPerElementLine()
    {
        // Arrange
        var on = new ElementStamp(ToggleState: 1);
        _elements.Setup(e => e.GetUIElementsAsync(It.IsAny<nint>(), It.IsAny<int>(), It.IsAny<UIElementFilter?>(),
                It.IsAny<IProgress<OperationProgress>?>(), It.IsAny<CancellationToken>()))
            .Callback((nint handle, int _, UIElementFilter? filter, IProgress<OperationProgress>? _, CancellationToken _) => _walks.Add((handle, filter)))
            .ReturnsAsync((nint handle, int _, UIElementFilter? _, IProgress<OperationProgress>? _, CancellationToken _) => Walk(handle,
                Element("w4120035e7", "CheckBox", "Remember me") with { Stamp = on },
                Element("w4120035e8", "Text", "Ready") with { Stamp = new ElementStamp(TextOnly: true) }));

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(include: new HashSet<DesktopStateSection> { DesktopStateSection.Elements })
            with { ForComparison = true }, CancellationToken.None);

        // Assert
        _walks.Should().ContainSingle().Which.Filter!.ForComparison.Should().BeTrue();
        state.Elements!.Stamps.Should().Equal(on, new ElementStamp(TextOnly: true));
        JsonSerializer.Serialize(state, ToolJson.SerializerOptions).Should().NotContain("ToggleState").And.NotContain("stamps");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AComparisonRead_KeepsTheCutOfAPopupWalkThatListedNoElement(bool cutAtDepth, bool truncated)
    {
        // Arrange - a dialog whose first ten levels are panes and groups that are not listed
        const nint dialog = 0x2B0C;
        _popups.Setup(p => p.IsInForeground(Notepad)).Returns(true);
        _popups.Setup(p => p.GetPopupList(Notepad)).Returns(new PopupList(
            [new PopupWindow(dialog, PopupKind.Dialog, "Save As", "#32770", 4242, Notepad, PopupRelation.Owned, null, false)], false));
        _elements.Setup(e => e.GetUIElementsAsync(It.IsAny<nint>(), It.IsAny<int>(), It.IsAny<UIElementFilter?>(),
                It.IsAny<IProgress<OperationProgress>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((nint handle, int _, UIElementFilter? _, IProgress<OperationProgress>? _, CancellationToken _) =>
                handle == dialog
                    ? new UIElementResult(true, handle, "Save As", [], 0, 10, 5, Truncated: truncated,
                        TruncationReason: truncated ? UIElementTruncationReason.Timeout : null) { CutAtDepth = cutAtDepth }
                    : Walk(handle, Element("w1e1", "Button", "Save") with { Stamp = new ElementStamp() }));
        var include = new HashSet<DesktopStateSection> { DesktopStateSection.Elements };

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(window: Notepad, include: include) with { ForComparison = true },
            CancellationToken.None);

        // Assert
        state.Elements!.DepthLimit.Should().Be(cutAtDepth ? 10 : null);
        state.Elements.Truncated.Should().Be(truncated);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task AReadOfMorePopupsThanItLists_SaysSo(bool sectionCut, bool walkCut, bool cut)
    {
        _popups.Setup(p => p.IsInForeground(Notepad)).Returns(true);
        _popups.Setup(p => p.GetPopupList(Notepad)).Returns(new PopupList([], walkCut));
        _popups.Setup(p => p.GetActivePopupsAsync(
                It.IsAny<nint>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>()))
            .ReturnsAsync((nint window, TimeSpan _, CancellationToken _, TimeSpan? _) =>
                new ActivePopupsResult(true, window, "notes.txt - Notepad", true, [], 2, Truncated: sectionCut));

        var (state, _) = await CreateSut().GetStateAsync(Request(window: Notepad) with { ForComparison = true }, CancellationToken.None);

        state.PopupsCut.Should().Be(cut);
        JsonSerializer.Serialize(state, ToolJson.SerializerOptions).Should().NotContain("opupsCut");
    }

    [Fact]
    public async Task AnAutomationIdWithoutQuotes_IsShownWhole_SoItsStampNeedsNoHashPastTheNameCut()
    {
        // The line cuts an automation id only when it needs quotes; one longer than the name cut is written whole
        var id = "editor-" + new string('i', 300);
        _elements.Setup(e => e.GetUIElementsAsync(It.IsAny<nint>(), It.IsAny<int>(), It.IsAny<UIElementFilter?>(),
                It.IsAny<IProgress<OperationProgress>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((nint handle, int _, UIElementFilter? _, IProgress<OperationProgress>? _, CancellationToken _) =>
                Walk(handle, Element("w1e1", "Edit", "Text") with { AutomationId = id }));
        var include = new HashSet<DesktopStateSection> { DesktopStateSection.Elements };

        var (state, _) = await CreateSut().GetStateAsync(Request(window: Notepad, include: include), CancellationToken.None);

        state.Elements!.Text.Should().Contain($" aid={id} ");
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, 10)]
    [InlineData(false, true, 10)]
    public async Task AComparisonRead_SaysWhenAWalkFoundElementsBelowItsLastLevel(bool windowCut, bool popupCut, int? depthLimit)
    {
        // Arrange - a dialog of the window open in front, read before the window
        const nint dialog = 0x2B0C;
        _popups.Setup(p => p.IsInForeground(Notepad)).Returns(true);
        _popups.Setup(p => p.GetPopupList(Notepad)).Returns(new PopupList(
            [new PopupWindow(dialog, PopupKind.Dialog, "Save As", "#32770", 4242, Notepad, PopupRelation.Owned, null, false)], false));
        _elements.Setup(e => e.GetUIElementsAsync(It.IsAny<nint>(), It.IsAny<int>(), It.IsAny<UIElementFilter?>(),
                It.IsAny<IProgress<OperationProgress>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((nint handle, int _, UIElementFilter? _, IProgress<OperationProgress>? _, CancellationToken _) =>
                Walk(handle, Element("w1e1", "Button", "Save") with { Stamp = new ElementStamp() }) with
                {
                    CutAtDepth = handle == dialog ? popupCut : windowCut
                });
        var include = new HashSet<DesktopStateSection> { DesktopStateSection.Elements };

        // Act
        var (compared, _) = await CreateSut().GetStateAsync(Request(window: Notepad, include: include) with { ForComparison = true },
            CancellationToken.None);
        var (plain, _) = await CreateSut().GetStateAsync(Request(window: Notepad, include: include), CancellationToken.None);

        // Assert
        compared.Elements!.DepthLimit.Should().Be(depthLimit);
        plain.Elements!.DepthLimit.Should().BeNull("only a comparison read says it");
        JsonSerializer.Serialize(compared, ToolJson.SerializerOptions).Should().NotContain("epthLimit");
    }

    /// <summary>
    /// <paramref name="deepest"/> at the last level the elements walk reads (<see cref="DesktopStateService.MaxDepth"/>), inside
    /// nested panes under <paramref name="top"/>.
    /// </summary>
    private static FakeUiaNode AtTheLastLevel(FakeUiaNode top, params FakeUiaNode[] deepest)
    {
        var parent = top;
        for (var level = 1; level < DesktopStateService.MaxDepth; level++)
        {
            var pane = new FakeUiaNode("Pane", $"Level {level}");
            parent.With(pane);
            parent = pane;
        }

        parent.With(deepest);
        return top;
    }

    /// <summary>The service over the real elements walk of <paramref name="tree"/>, with no popup, and nothing focused.</summary>
    private DesktopStateService OverTheRealWalk(FakeUiaTree tree, INativeWindowWrapper? native = null)
    {
        _inspection.Setup(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusedElementResult(false, null, null, null, null, null, 1, "No element has keyboard focus.",
                UIElementErrorCode.ElementNotFound));
        _popups.Setup(p => p.GetActivePopupsAsync(It.IsAny<nint>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>()))
            .ReturnsAsync((nint window, TimeSpan _, CancellationToken _, TimeSpan? _) =>
                new ActivePopupsResult(true, window, "notes.txt - Notepad", true, [], 1));
        return new DesktopStateService(_windows.Object, _session, _input, _inspection.Object,
            new UIElementService(tree, new UiaWorker(), native ?? Permissive.Windows, Permissive.TargetPolicy, Permissive.SecurityProbe),
            _popups.Object, _screenshots.Object, _policy, _security.Object);
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, 10)]
    [InlineData(false, true, 10)]
    public async Task AComparisonRead_OverTheRealWalk_IsCutOnlyByAnElementAtTheLastLevelThatHasAChild_InAPopupAsInTheWindow(
        bool windowHoldsMore, bool popupHoldsMore, int? depthLimit)
    {
        // Arrange - a window and its dialog in front, each with an icon at the last level the walk reads, a leaf unless it
        // holds more
        var dialogHandle = (nint)0x1A0C00;
        var native = new Mock<INativeWindowWrapper>();
        foreach (var handle in new[] { Notepad, dialogHandle })
        {
            native.Setup(w => w.IsWindow(handle)).Returns(true);
            native.Setup(w => w.RespondsWithin(handle, It.IsAny<uint>())).Returns(true);
        }

        native.Setup(w => w.GetWindow(dialogHandle, 4)).Returns(Notepad);
        var windowIcon = new FakeUiaNode("Image", "Brush");
        var dialogIcon = new FakeUiaNode("Image", "Folder");
        if (windowHoldsMore)
        {
            windowIcon.With(new FakeUiaNode("Text", "Below"));
        }

        if (popupHoldsMore)
        {
            dialogIcon.With(new FakeUiaNode("Text", "Below"));
        }

        var tree = new FakeUiaTree()
            .WithWindow(Notepad, AtTheLastLevel(new FakeUiaNode("Window", "notes.txt - Notepad"), windowIcon))
            .WithWindow(dialogHandle, AtTheLastLevel(new FakeUiaNode("Window", "Save As") { NativeWindowHandle = dialogHandle }, dialogIcon));
        _popups.Setup(p => p.IsInForeground(Notepad)).Returns(true);
        _popups.Setup(p => p.GetPopupList(Notepad)).Returns(new PopupList(
            [new PopupWindow(dialogHandle, PopupKind.Dialog, "Save As", "#32770", 4242, Notepad, PopupRelation.Owned, null, false)], false));
        var sut = OverTheRealWalk(tree, native.Object);
        var include = new HashSet<DesktopStateSection> { DesktopStateSection.Elements };

        // Act
        var (compared, _) = await sut.GetStateAsync(Request(window: Notepad, include: include) with { ForComparison = true },
            CancellationToken.None);
        var probes = tree.ChildProbes.ToList();
        var (plain, _) = await sut.GetStateAsync(Request(window: Notepad, include: include), CancellationToken.None);

        // Assert - each walk asks its own icon, and only a comparison read asks
        compared.Errors.Should().BeNull();
        compared.Elements!.Truncated.Should().BeFalse();
        compared.Elements.DepthLimit.Should().Be(depthLimit);
        probes.Should().BeEquivalentTo(["Folder", "Brush"]);
        plain.Elements!.DepthLimit.Should().BeNull();
        tree.ChildProbes.Should().HaveCount(probes.Count, "a plain read asks nothing");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, null)]
    public async Task ObserveChanges_OverTheRealWalk_AnActThatDidNothing_IsUnchanged_UnlessAnElementAtTheLastLevelHoldsMore(
        bool holdsMore, bool? changed)
    {
        // Arrange - a ribbon whose icons lie at the last level the walk reads, as Paint's do: 23 leaves
        var icons = Enumerable.Range(1, 23).Select(i => new FakeUiaNode("Image", $"Icon {i}")).ToArray();
        if (holdsMore)
        {
            icons[^1].With(new FakeUiaNode("Text", "Below"));
        }

        var tree = new FakeUiaTree().WithWindow(Notepad, AtTheLastLevel(
            new FakeUiaNode("Window", "notes.txt - Notepad").With(new FakeUiaNode("Button", "Save") { ActionPatterns = ["Invoke"] }), icons));
        var sut = OverTheRealWalk(tree);

        // Act - the act changes nothing
        var before = await ActionObservation.BeforeAsync(ObserveMode.Changes, Notepad, sut, CancellationToken.None);
        var result = await ActionObservation.ResultAsync(new TypeTextResult(true, 1, 1), true, Notepad, false, ObserveMode.Changes,
            (r, s) => r with { Observed = s }, sut, _windows.Object, CancellationToken.None, before,
            (r, c) => r with { Changes = c });

        // Assert - leaves at the last level hide nothing: unchanged after the second look, three reads of 23 questions
        var changes = result.Payload<TypeTextResult>().Changes!;
        changes.Changed.Should().Be(changed);
        if (holdsMore)
        {
            changes.Warning.Should().Contain("the read stops at 10 levels below the window");
        }
        else
        {
            changes.Warning.Should().BeNull();
            tree.ChildProbes.Should().HaveCount(3 * 23);
        }
    }

    [Theory]
    [InlineData(new[] { "Toggle" }, true)]
    [InlineData(new[] { "SelectionItem" }, true)]
    [InlineData(new[] { "ExpandCollapse" }, true)]
    [InlineData(new[] { "Invoke", "RangeValue" }, true)]
    [InlineData(new[] { "Invoke", "Value" }, false)]
    [InlineData(new string[0], false)]
    public async Task AFocusedElementWithAStateOnlyItsLineShows_IsMarkedHasStates(string[] patterns, bool hasStates)
    {
        // The patterns come with the focus read: no further call
        _inspection.Setup(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusedElementResult(true,
                new UIElementDetails("Size", "Custom", null, null, "Win32", new BoundsDto(8, 80, 120, 20),
                    true, false, true, true, false, patterns, Ref: "w4120035e3"),
                Notepad, "notes.txt - Notepad", 4242, "notepad", 3));

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        state.Focus!.HasStates.Should().Be(hasStates);
        JsonSerializer.Serialize(state, ToolJson.SerializerOptions).Should().NotContain("asStates");
    }

    [Theory]
    [InlineData(AppText.MaxLength, false)]
    [InlineData(AppText.MaxLength + 1, true)]
    public async Task AWindowTitleThatIsCut_HasAHashOfTheWholeTitle(int length, bool hashed)
    {
        var title = "notes.txt " + new string('n', length - 10);
        var notepad = Window(Notepad, title, "notepad");
        _windows.Setup(w => w.GetForegroundWindow()).Returns(notepad);
        _windows.Setup(w => w.GetAllWindows(It.IsAny<bool>())).Returns([notepad]);
        _windows.Setup(w => w.GetWindowInfo(Notepad)).Returns(notepad);

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        state.TitleHash.Should().Be(hashed ? StringComparer.Ordinal.GetHashCode(title) : null);
        JsonSerializer.Serialize(state, ToolJson.SerializerOptions).Should().NotContain("itleHash");
    }

    [Theory]
    [InlineData("ComboBox", new[] { "Value" }, false, null, true)]
    [InlineData("Edit", new[] { "Value" }, false, null, true)]
    [InlineData("ComboBox", new[] { "Value" }, false, 1234, false)]
    [InlineData("ComboBox", new[] { "Value" }, true, null, false)]
    [InlineData("ComboBox", new[] { "ExpandCollapse" }, false, null, false)]
    public async Task AFocusedElementThatAnnouncesAValueItCouldNotRead_IsMarkedValueUnread(
        string controlType, string[] patterns, bool password, int? valueHash, bool unread)
    {
        _inspection.Setup(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusedElementResult(true,
                new UIElementDetails("Size", controlType, null, null, "Win32", new BoundsDto(8, 80, 120, 20),
                    true, false, true, true, password, patterns, Ref: "w4120035e3") { ValueHash = valueHash },
                Notepad, "notes.txt - Notepad", 4242, "notepad", 3));

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        state.Focus!.ValueUnread.Should().Be(unread);
        System.Text.Json.JsonSerializer.Serialize(state, ToolJson.SerializerOptions).Should().NotContain("alueUnread");
    }

    [Fact]
    public async Task TheFocusedElementsValueStamp_IsTheHashOfItsWholeValue()
    {
        _inspection.Setup(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusedElementResult(true,
                new UIElementDetails("Notes", "Edit", null, null, "Win32", new BoundsDto(8, 80, 1200, 700),
                    true, false, true, true, false, ["Value"], Value: "first 200", ValueTruncated: true, Ref: "w4120035e3") { ValueHash = 1234 },
                Notepad, "notes.txt - Notepad", 4242, "notepad", 3));

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        state.Focus!.ValueStamp.Should().Be(1234, "an edit past the returned part of a long value must change the stamp");
    }

    [Theory]
    [InlineData("Pane", true, false, null, true)]
    [InlineData("Document", false, false, null, true)]
    [InlineData("Edit", false, false, null, true)]
    [InlineData("Edit", true, false, 1234, false)]
    [InlineData("Edit", false, true, null, false)]
    [InlineData("Button", false, false, null, false)]
    public async Task AFocusedElementWhoseContentOnlyTheTextPatternShows_IsMarkedUnread(
        string controlType, bool textPattern, bool password, int? valueHash, bool unread)
    {
        // A terminal, a document or an edit without a value: typing into it changes nothing a value hash would show
        _inspection.Setup(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusedElementResult(true,
                new UIElementDetails("Content", controlType, null, null, "Win32", new BoundsDto(8, 80, 1200, 700),
                    true, false, true, true, password, [], Ref: "w4120035e3") { ValueHash = valueHash, HasTextPattern = textPattern },
                Notepad, "notes.txt - Notepad", 4242, "notepad", 3));

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        state.Focus!.ContentUnread.Should().Be(unread);
        System.Text.Json.JsonSerializer.Serialize(state, ToolJson.SerializerOptions).Should().NotContain("ContentUnread",
            "it is for observe 'changes' only").And.NotContain("contentUnread");
    }

    [Fact]
    public async Task APasswordFieldInFocus_HasNoValueStamp()
    {
        _inspection.Setup(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusedElementResult(true,
                new UIElementDetails("Password", "Edit", null, null, "Win32", new BoundsDto(8, 80, 300, 24),
                    true, false, true, true, true, ["Value"], Value: "hunter2", Ref: "w4120035e3") { ValueHash = 99 },
                Notepad, "notes.txt - Notepad", 4242, "notepad", 3));

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        state.Focus!.ValueStamp.Should().BeNull("a password field's value is never compared");
    }

    [Fact]
    public async Task TheFocusedElementsValue_IsNeverReturned()
    {
        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        System.Text.Json.JsonSerializer.Serialize(state, ToolJson.SerializerOptions).Should().NotContain("secret draft");
    }

    [Fact]
    public async Task TheWindows_AreCompactRowsFrontFirst_CutAtMaxWindows_WithTheTotal()
    {
        var (state, _) = await CreateSut().GetStateAsync(Request(maxWindows: 5), CancellationToken.None);

        state.Windows.Should().HaveCount(5);
        state.Windows![0].Should().Be(new DesktopWindowRow(Notepad, "notes.txt - Notepad", "notepad", "normal", 0));
        state.Windows[1].IsAgentHost.Should().BeTrue("the agent's own terminal is marked");
        state.WindowCount.Should().Be(33);
    }

    [Fact]
    public async Task AWindowRowWhoseMonitorCannotBeRead_LeavesTheMonitorOut()
    {
        // Issue #12: it used to say monitor 0
        var notepad = Window(Notepad, "notes.txt - Notepad", "notepad") with { MonitorIndex = null };
        _windows.Setup(w => w.GetAllWindows(It.IsAny<bool>())).Returns([notepad]);

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        state.Windows!.Single().Monitor.Should().BeNull();
        System.Text.Json.JsonSerializer.Serialize(state.Windows, ToolJson.SerializerOptions).Should().NotContain("\"monitor\"");
    }

    [Fact]
    public async Task ALongTitleOrAutomationId_IsCut_WhereverTheObservationReturnsIt()
    {
        // roadmap M3.F14: the application chooses them; the window in front, its row and the focused element's id are cut
        var title = "notes.txt " + new string('n', 5000) + " - Notepad";
        var notepad = Window(Notepad, title, "notepad");
        _windows.Setup(w => w.GetForegroundWindow()).Returns(notepad);
        _windows.Setup(w => w.GetAllWindows(It.IsAny<bool>())).Returns([notepad]);
        _windows.Setup(w => w.GetWindowInfo(Notepad)).Returns(notepad);
        var id = "editor-" + new string('i', 5000);
        _inspection.Setup(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusedElementResult(true,
                new UIElementDetails("Text editor", "Document", id, "RichEditD2DPT", "Win32", new BoundsDto(8, 80, 1200, 700),
                    true, false, true, true, false, ["Value"], Ref: "w4120035e3"),
                Notepad, title, 4242, "notepad", 3));

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        var cut = title[..(AppText.MaxLength - 1)] + "…";
        state.WindowTitle.Should().Be(cut);
        state.Foreground!.Title.Should().Be(cut);
        state.Windows!.Single().Title.Should().Be(cut);
        state.Focus!.AutomationId.Should().Be(id[..(AppText.MaxLength - 1)] + "…");
    }

    [Fact]
    public async Task OnlyTheSectionsAskedFor_AreRead()
    {
        var (state, _) = await CreateSut().GetStateAsync(Request(include: new HashSet<DesktopStateSection> { DesktopStateSection.Focus }),
            CancellationToken.None);

        state.Focus.Should().NotBeNull();
        state.Windows.Should().BeNull();
        state.Elements.Should().BeNull();
        state.Popups.Should().BeNull();
        state.Cursor.Should().NotBeNull("the cheap parts are always read");
        _elements.VerifyNoOtherCalls();
        _popups.Verify(p => p.GetActivePopupsAsync(It.IsAny<nint>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>()), Times.Never);
    }

    [Fact]
    public async Task ThePause_IsReported()
    {
        _session.Pause(InputControlSources.Hotkey);

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        state.Input.Paused.Should().BeTrue();
        state.Input.PausedBy.Should().Be(InputControlSources.Hotkey);
    }

    [Fact]
    public async Task TheAgentsOwnTerminalInFront_IsNotRead_ButTheRestIs()
    {
        // The agent's terminal is in front while it works: its elements are the conversation, not the app it means
        _windows.Setup(w => w.GetForegroundWindow()).Returns(Window(Terminal, "pwsh", "WindowsTerminal") with { IsAgentHost = true });

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        state.Success.Should().BeTrue();
        state.WindowHandle.Should().Be(0);
        state.Foreground!.IsAgentHost.Should().BeTrue();
        state.Windows.Should().NotBeEmpty();
        state.Elements.Should().BeNull();
        state.Popups.Should().BeNull();
        state.Focus.Should().BeNull("keyboard focus is in the window in front, which is not read unasked");
        state.Errors.Should().BeEquivalentTo(
        [
            new { Section = "target", ErrorCode = nameof(InputErrorCode.TargetIsAgentHost) },
            new { Section = "focus", ErrorCode = nameof(InputErrorCode.TargetIsAgentHost) }
        ], o => o.WithStrictOrdering());
        state.Errors![0].Error.Should().Contain("window").And.NotContain("ancestor processes");
        _elements.VerifyNoOtherCalls();
        _inspection.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnAppInFrontThatCountsAsTheHostOnlyWhileTheAncestorsAreUnknown_IsNotRead_AndTheErrorSaysWhy()
    {
        // Arrange - the server cannot read its ancestors, and the terminal in front started before it
        _windows.Setup(w => w.GetForegroundWindow()).Returns(Window(Terminal, "pwsh", "WindowsTerminal") with
        {
            IsAgentHost = true, IsAgentHostOnlyWhileAncestorsUnknown = true
        });

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        // Assert - refused as the host is, without calling it the agent's terminal as fact
        state.Elements.Should().BeNull();
        state.Errors.Should().Contain(e => e.Section == "target" && e.ErrorCode == nameof(InputErrorCode.TargetIsAgentHost))
            .Which.Error.Should().Contain(HostGuard.AncestorsUnknownNote);
        _elements.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TheFocus_InAnAppInFrontThatCountsAsTheHostOnlyWhileTheAncestorsAreUnknown_IsNotRead_AndTheErrorSaysWhy()
    {
        // Arrange - Notepad is named, while the focus is in a window in front that counts as the host's only for now
        _windows.Setup(w => w.GetForegroundWindow()).Returns(Window(Terminal, "pwsh", "WindowsTerminal") with
        {
            IsAgentHost = true, IsAgentHostOnlyWhileAncestorsUnknown = true
        });
        FocusIn(Terminal);

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(window: Notepad), CancellationToken.None);

        // Assert
        state.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Section = "focus", ErrorCode = nameof(InputErrorCode.TargetIsAgentHost) });
        state.Errors![0].Error.Should().Contain(HostGuard.AncestorsUnknownNote);
    }

    [Fact]
    public async Task TheFocus_InAnotherWindowThatCountsAsTheHostOnlyWhileTheAncestorsAreUnknown_IsLeftOut_AndTheErrorSaysWhy()
    {
        // Arrange - Notepad is in front, but the focus read finds the element in a window that counts as the host's for now
        _windows.Setup(w => w.GetWindowInfo(Terminal)).Returns(Window(Terminal, "pwsh", "WindowsTerminal") with
        {
            IsAgentHost = true, IsAgentHostOnlyWhileAncestorsUnknown = true
        });
        FocusIn(Terminal);

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        // Assert
        state.Focus.Should().BeNull();
        state.Errors.Should().Contain(e => e.Section == "focus" && e.ErrorCode == nameof(InputErrorCode.TargetIsAgentHost))
            .Which.Error.Should().Contain(HostGuard.AncestorsUnknownNote);
    }

    [Fact]
    public async Task TheAgentsTerminal_IsRead_WhenNamed()
    {
        var (state, _) = await CreateSut().GetStateAsync(Request(window: Terminal), CancellationToken.None);

        state.WindowHandle.Should().Be(Terminal);
        state.Elements.Should().NotBeNull("a named window is read as get_ui_elements reads it");
    }

    [Fact]
    public async Task AWindowThePolicyDenies_IsNotRead_UnaskedOrNamed()
    {
        _policy = new TargetPolicy(TargetPolicySettings.Default with { DeniedProcesses = ["notepad"] }, Permissive.Windows);

        var (unnamed, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);
        var (named, _) = await CreateSut().GetStateAsync(Request(window: Notepad), CancellationToken.None);

        foreach (var state in new[] { unnamed, named })
        {
            state.WindowHandle.Should().Be(0);
            state.Elements.Should().BeNull();
            state.Popups.Should().BeNull();
            state.Focus.Should().BeNull("the denied window in front holds the keyboard focus");
            state.Errors.Should().BeEquivalentTo(
            [
                new { Section = "target", ErrorCode = nameof(InputErrorCode.TargetDeniedByPolicy) },
                new { Section = "focus", ErrorCode = nameof(InputErrorCode.TargetDeniedByPolicy) }
            ], o => o.WithStrictOrdering());
            state.Windows.Should().NotBeEmpty("the window list is no read of the denied window");
        }

        named.Errors![0].Error.Should().Contain("notes.txt - Notepad").And.Contain("not read");
        _elements.VerifyNoOtherCalls();
        _popups.Verify(p => p.GetActivePopupsAsync(It.IsAny<nint>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>()), Times.Never);
        _inspection.Verify(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never,
            "neither observation reads the denied window's focus at all");
    }

    [Fact]
    public async Task AWindowWhoseProcessCannotBeNamed_IsNotRead_UnaskedOrNamed_WhileThePolicyDeniesAnything()
    {
        // Arrange - the window service reports a process it cannot name (it may run elevated) as "Unknown": the window cannot
        // be checked against the policy, so it is not chosen, as the reads themselves would refuse it
        var vault = Window(Notepad, "Vault", WindowInfo.UnknownProcessName);
        _windows.Setup(w => w.GetForegroundWindow()).Returns(vault);
        _windows.Setup(w => w.GetWindowInfo(Notepad)).Returns(vault);

        // Act
        var (unnamed, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);
        var (named, _) = await CreateSut().GetStateAsync(Request(window: Notepad), CancellationToken.None);

        // Assert
        foreach (var state in new[] { unnamed, named })
        {
            state.WindowHandle.Should().Be(0);
            state.Elements.Should().BeNull();
            state.Popups.Should().BeNull();
            state.Focus.Should().BeNull("the window in front holds the keyboard focus");
            state.Errors.Should().BeEquivalentTo(
            [
                new { Section = "target", ErrorCode = nameof(InputErrorCode.TargetDeniedByPolicy) },
                new { Section = "focus", ErrorCode = nameof(InputErrorCode.TargetDeniedByPolicy) }
            ], o => o.WithStrictOrdering());
            state.Errors![0].Error.Should().Contain("cannot be read");
        }

        _elements.VerifyNoOtherCalls();
        _popups.Verify(p => p.GetActivePopupsAsync(It.IsAny<nint>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>()), Times.Never);
        _inspection.Verify(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AWindowWhoseProcessCannotBeNamed_IsRead_UnaskedOrNamed_WhenThePolicyDeniesNothing()
    {
        // Arrange
        _policy = new TargetPolicy(TargetPolicySettings.FromEnvironment(name => name == TargetPolicySettings.DenyVariable ? "none" : null), Permissive.Windows);
        var vault = Window(Notepad, "Vault", WindowInfo.UnknownProcessName);
        _windows.Setup(w => w.GetForegroundWindow()).Returns(vault);
        _windows.Setup(w => w.GetWindowInfo(Notepad)).Returns(vault);

        // Act
        var (unnamed, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);
        var (named, _) = await CreateSut().GetStateAsync(Request(window: Notepad), CancellationToken.None);

        // Assert
        foreach (var state in new[] { unnamed, named })
        {
            state.Errors.Should().BeNull();
            state.WindowHandle.Should().Be(Notepad);
            state.Elements.Should().NotBeNull();
            state.Focus.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task TheFocus_InTheAgentsOwnTerminalInFront_IsNotRead_WhenAnotherWindowIsNamed()
    {
        // Arrange - an observe after an action on Notepad, while the agent's terminal is in front
        _windows.Setup(w => w.GetForegroundWindow()).Returns(Window(Terminal, "pwsh", "WindowsTerminal") with { IsAgentHost = true });
        FocusIn(Terminal);

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(window: Notepad), CancellationToken.None);

        // Assert - no UI Automation call goes into the agent's own terminal or editor, not even to warm it up
        state.Elements.Should().NotBeNull("the named window is read");
        state.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Section = "focus", ErrorCode = nameof(InputErrorCode.TargetIsAgentHost) });
        _inspection.Verify(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheFocus_InADeniedAppInFront_IsNotRead_WhenAnotherWindowIsNamed()
    {
        // Arrange
        _policy = new TargetPolicy(TargetPolicySettings.Default with { DeniedProcesses = ["keepass"] }, Permissive.Windows);
        _windows.Setup(w => w.GetForegroundWindow()).Returns(Window(KeePass, "Passwords.kdbx - KeePass", "KeePass"));
        FocusIn(KeePass);

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(window: Notepad), CancellationToken.None);

        // Assert
        state.Focus.Should().BeNull();
        state.Errors.Should().ContainSingle().Which.ErrorCode.Should().Be(nameof(InputErrorCode.TargetDeniedByPolicy));
        _inspection.Verify(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheFocus_InAnAppInFrontWhoseProcessCannotBeNamed_IsNotRead_WhenAnotherWindowIsNamed()
    {
        // Arrange - Notepad is named, but the window in front belongs to a process the server cannot name
        _windows.Setup(w => w.GetForegroundWindow()).Returns(Window(KeePass, "Vault", WindowInfo.UnknownProcessName));
        FocusIn(KeePass);

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(window: Notepad), CancellationToken.None);

        // Assert
        state.Elements.Should().NotBeNull("the named window is read");
        state.Focus.Should().BeNull();
        state.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Section = "focus", ErrorCode = nameof(InputErrorCode.TargetDeniedByPolicy) });
        _inspection.Verify(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheFocus_InAWindowWhoseProcessCannotBeNamed_IsLeftOut_WhileThePolicyDeniesAnything()
    {
        // Arrange - Notepad is in front and allowed; the focus read finds the focus in a window of a process the server cannot
        // name (a prompt that may run elevated)
        _windows.Setup(w => w.GetWindowInfo(KeePass)).Returns(Window(KeePass, "Vault", WindowInfo.UnknownProcessName));
        FocusIn(KeePass);

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(include: new HashSet<DesktopStateSection> { DesktopStateSection.Focus }),
            CancellationToken.None);

        // Assert
        state.Focus.Should().BeNull("a focus that cannot be checked against the policy is not returned");
        state.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Section = "focus", ErrorCode = nameof(InputErrorCode.TargetDeniedByPolicy) });
    }

    [Fact]
    public async Task TheFocus_InAWindowWhoseProcessCannotBeNamed_IsRead_WhenThePolicyDeniesNothing()
    {
        // Arrange
        _policy = new TargetPolicy(TargetPolicySettings.FromEnvironment(name => name == TargetPolicySettings.DenyVariable ? "none" : null), Permissive.Windows);
        _windows.Setup(w => w.GetWindowInfo(KeePass)).Returns(Window(KeePass, "Vault", WindowInfo.UnknownProcessName));
        FocusIn(KeePass);

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(include: new HashSet<DesktopStateSection> { DesktopStateSection.Focus }),
            CancellationToken.None);

        // Assert
        state.Errors.Should().BeNull();
        state.Focus.Should().NotBeNull();
    }

    [Fact]
    public async Task TheFocus_InTheAgentsOwnTerminal_IsRead_WhenTheTerminalIsNamedAndInFront()
    {
        _windows.Setup(w => w.GetForegroundWindow()).Returns(Window(Terminal, "pwsh", "WindowsTerminal") with { IsAgentHost = true });
        FocusIn(Terminal);

        var (state, _) = await CreateSut().GetStateAsync(Request(window: Terminal), CancellationToken.None);

        state.Focus.Should().NotBeNull("the terminal was named");
        _inspection.Verify(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TheFocus_ThatMovedIntoADeniedWindowNamed_IsLeftOut()
    {
        // Arrange - Notepad is in front and allowed; the focus read finds itself in KeePass, which was named
        _policy = new TargetPolicy(TargetPolicySettings.Default with { DeniedProcesses = ["keepass"] }, Permissive.Windows);
        FocusIn(KeePass);

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(window: KeePass, include: new HashSet<DesktopStateSection> { DesktopStateSection.Focus }),
            CancellationToken.None);

        // Assert
        state.Focus.Should().BeNull("a window the policy denies is not read, named or not");
        state.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Section = "focus", ErrorCode = nameof(InputErrorCode.TargetDeniedByPolicy) });
    }

    [Fact]
    public async Task TheFocus_InADeniedWindowThatWasNotNamed_IsLeftOut()
    {
        // Arrange - Notepad is named, but KeePass (denied) is in front and holds the keyboard focus
        _policy = new TargetPolicy(TargetPolicySettings.Default with { DeniedProcesses = ["keepass"] }, Permissive.Windows);
        _windows.Setup(w => w.GetForegroundWindow()).Returns(Window(KeePass, "Passwords.kdbx - KeePass", "KeePass"));
        FocusIn(KeePass);

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(window: Notepad), CancellationToken.None);

        // Assert
        state.Elements.Should().NotBeNull("the named window is read");
        state.Focus.Should().BeNull();
        var error = state.Errors.Should().ContainSingle().Subject;
        error.Section.Should().Be("focus");
        error.ErrorCode.Should().Be(nameof(InputErrorCode.TargetDeniedByPolicy));
        System.Text.Json.JsonSerializer.Serialize(state, ToolJson.SerializerOptions).Should().NotContain("Master password");
    }

    [Fact]
    public async Task TheFocus_WhoseWindowIsNotKnown_IsJudgedByTheWindowInFront()
    {
        _policy = new TargetPolicy(TargetPolicySettings.Default with { DeniedProcesses = ["keepass"] }, Permissive.Windows);
        _windows.Setup(w => w.GetForegroundWindow()).Returns(Window(KeePass, "Passwords.kdbx - KeePass", "KeePass"));
        FocusIn(null);

        var (state, _) = await CreateSut().GetStateAsync(Request(window: Notepad), CancellationToken.None);

        state.Focus.Should().BeNull();
        state.Errors.Should().ContainSingle().Which.ErrorCode.Should().Be(nameof(InputErrorCode.TargetDeniedByPolicy));
    }

    [Fact]
    public async Task TheFocus_InTheAgentsOwnTerminal_IsLeftOut_UnlessItWasNamed()
    {
        _windows.Setup(w => w.GetForegroundWindow()).Returns(Window(Terminal, "pwsh", "WindowsTerminal") with { IsAgentHost = true });
        FocusIn(Terminal);

        var (other, _) = await CreateSut().GetStateAsync(Request(window: Notepad), CancellationToken.None);
        var (named, _) = await CreateSut().GetStateAsync(Request(window: Terminal), CancellationToken.None);

        other.Focus.Should().BeNull();
        other.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Section = "focus", ErrorCode = nameof(InputErrorCode.TargetIsAgentHost) });
        named.Focus.Should().NotBeNull("the terminal was named");
    }

    [Fact]
    public async Task TheFocus_WhoseWindowCannotBeChecked_IsLeftOut()
    {
        FocusIn(KeePass);
        _windows.Setup(w => w.GetWindowInfo(KeePass)).Throws(new InvalidOperationException("access denied"));

        var (state, _) = await CreateSut().GetStateAsync(Request(window: Notepad), CancellationToken.None);

        state.Focus.Should().BeNull("a focus that cannot be checked against the policy is not returned");
        state.Errors.Should().ContainSingle().Which.Section.Should().Be("focus");
    }

    private void FocusIn(nint? window) =>
        _inspection.Setup(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusedElementResult(true,
                new UIElementDetails("Master password", "Edit", "PwBox", "Edit", "Win32", new BoundsDto(8, 80, 300, 24),
                    true, false, true, true, true, ["Value"], Ref: "w3c1f50e4"),
                window, "focused window", 5151, "KeePass", 3));

    [Fact]
    public async Task NoWindowInFront_LeavesTheTargetOut_WithNoForegroundWindow()
    {
        _windows.Setup(w => w.GetForegroundWindow()).Returns((WindowInfo?)null);

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        state.Success.Should().BeTrue();
        state.Foreground.Should().BeNull();
        state.Errors.Should().ContainSingle().Which.ErrorCode.Should().Be(nameof(WindowErrorCode.NoForegroundWindow));
        state.Windows.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(SessionLockState.Locked)]
    [InlineData(SessionLockState.Unlocked)]
    [InlineData(SessionLockState.Unknown)]
    public async Task TheSessionLock_IsAlwaysRead_AsLockedUnlockedOrUnknown(SessionLockState lockState)
    {
        // Arrange - issue #18: the window in front does not say whether the session is locked
        _security.Setup(p => p.GetSessionLock()).Returns(lockState);

        // Act - no section asked for
        var (state, _) = await CreateSut().GetStateAsync(Request(include: new HashSet<DesktopStateSection>()), CancellationToken.None);

        // Assert
        state.SessionLock.Should().Be(lockState);
    }

    [Fact]
    public async Task AFailedCall_StillReportsTheSessionLock()
    {
        _security.Setup(p => p.GetSessionLock()).Returns(SessionLockState.Locked);

        var (state, _) = await CreateSut().GetStateAsync(Request(window: 0x999), CancellationToken.None);

        state.Success.Should().BeFalse();
        state.SessionLock.Should().Be(SessionLockState.Locked);
    }

    [Fact]
    public async Task TheSessionLock_IsWrittenEvenWhenUnknown_SinceNullFieldsAreLeftOut()
    {
        // Arrange
        _security.Setup(p => p.GetSessionLock()).Returns(SessionLockState.Unknown);

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(include: new HashSet<DesktopStateSection>()), CancellationToken.None);
        var json = JsonSerializer.Serialize(state, ToolJson.SdkResultOptions);

        // Assert - right after the window in front, which it qualifies
        json.Should().Contain("\"sessionLock\":\"unknown\"");
        json.IndexOf("\"sessionLock\"", StringComparison.Ordinal).Should().BeGreaterThan(json.IndexOf("\"foreground\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoWindowInFront_WhileTheSessionIsLocked_SaysTheSessionIsLocked()
    {
        _windows.Setup(w => w.GetForegroundWindow()).Returns((WindowInfo?)null);
        _security.Setup(p => p.GetSessionLock()).Returns(SessionLockState.Locked);

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        var error = state.Errors.Should().ContainSingle().Which;
        error.ErrorCode.Should().Be(nameof(WindowErrorCode.NoForegroundWindow));
        error.Error.Should().Contain("the session is locked").And.Contain("sessionLock");
    }

    [Theory]
    [InlineData(SessionLockState.Unlocked)]
    [InlineData(SessionLockState.Unknown)]
    public async Task NoWindowInFront_WhileTheSessionIsNotKnownToBeLocked_DoesNotBlameTheLockScreen(SessionLockState lockState)
    {
        // Nobody measured that a lock leaves no window in front: LockApp's window can be in front instead (issue #18)
        _windows.Setup(w => w.GetForegroundWindow()).Returns((WindowInfo?)null);
        _security.Setup(p => p.GetSessionLock()).Returns(lockState);

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        var error = state.Errors.Should().ContainSingle().Which;
        error.ErrorCode.Should().Be(nameof(WindowErrorCode.NoForegroundWindow));
        error.Error.Should().NotContain("lock screen").And.Contain("Call again shortly");
    }

    [Fact]
    public async Task ACloakedWindowInFront_IsMarkedCloaked()
    {
        // Arrange - a cloaked CoreWindow can report isVisible true, so only isCloaked says it is not on screen
        var lockApp = Window(0x5A0B1C, "Windows Default Lock Screen", "LockApp") with { ClassName = "Windows.UI.Core.CoreWindow", IsCloaked = true };
        _windows.Setup(w => w.GetForegroundWindow()).Returns(lockApp);

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(include: new HashSet<DesktopStateSection>()), CancellationToken.None);

        // Assert
        state.Foreground!.IsCloaked.Should().BeTrue();
    }

    [Fact]
    public async Task AWindowInFrontThatIsNotCloaked_LeavesIsCloakedOut()
    {
        var (state, _) = await CreateSut().GetStateAsync(Request(include: new HashSet<DesktopStateSection>()), CancellationToken.None);

        state.Foreground!.IsCloaked.Should().BeNull();
    }

    [Fact]
    public async Task ANamedHandleThatIsNoWindow_FailsTheCall()
    {
        var (state, _) = await CreateSut().GetStateAsync(Request(window: 0x999), CancellationToken.None);

        state.Success.Should().BeFalse();
        state.ErrorCode.Should().Be(nameof(UIElementErrorCode.InvalidHandle));
        state.Error.Should().Contain("get_desktop_state");
    }

    [Fact]
    public async Task AFailedCall_StillReportsTheRealPause()
    {
        _session.Pause(InputControlSources.Hotkey);

        var (state, _) = await CreateSut().GetStateAsync(Request(window: 0x999), CancellationToken.None);

        state.Success.Should().BeFalse();
        state.Input.Paused.Should().BeTrue("an agent must never read 'not paused' while the user paused input");
        state.Input.PausedBy.Should().Be(InputControlSources.Hotkey);
    }

    [Fact]
    public async Task APopupTitle_IsQuotedInItsHeader_AsElementNamesAre()
    {
        // A title is untrusted: no character in it may start what looks like another line
        _popups.Setup(p => p.IsInForeground(Notepad)).Returns(true);
        _popups.Setup(p => p.GetPopupList(Notepad)).Returns(new PopupList(
            [new PopupWindow(Menu, PopupKind.Dialog, "Hi\u2028w9e9 Button 'Pay'\tnow\u0085x", "#32770", 4242, 0, PopupRelation.SameProcess, null, false)],
            false));

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        var header = state.Elements!.Text!.Split('\n')[0];
        header.Should().Be("# popup 2492984 Dialog 'Hi w9e9 Button \\'Pay\\' now x'");
        state.Elements.Text.Should().NotContain("\u2028").And.NotContain("\u0085");
    }

    [Fact]
    public async Task APartThatDoesNotAnswer_IsReportedAtTheDeadline_AndTheRestIsReturned()
    {
        // Arrange - the walk never returns, not even when it is asked to stop; the test's clock decides when the deadline passes
        var never = new TaskCompletionSource<UIElementResult>();
        _elements.Setup(e => e.GetUIElementsAsync(It.IsAny<nint>(), It.IsAny<int>(), It.IsAny<UIElementFilter?>(),
                It.IsAny<IProgress<OperationProgress>?>(), It.IsAny<CancellationToken>()))
            .Returns(never.Task);
        var clock = new ManualTimerClock();
        var timeout = TimeSpan.FromSeconds(1);

        // Act - up to a tick before the deadline, then to it. The other parts are mocks that answer at once, but on a busy
        // machine their tasks may not have run yet when the test's clock jumps: wait until they were read, and a moment more
        // for them to finish, so only the walk that never returns misses the deadline
        var call = CreateSut(clock).GetStateAsync(Request(timeout: timeout), CancellationToken.None);
        SpinWait.SpinUntil(() => _windows.Invocations.Any(i => i.Method.Name == nameof(IWindowService.GetAllWindows)) &&
                                 _inspection.Invocations.Any(i => i.Method.Name == nameof(IElementInspectionService.GetFocusedElementAsync)),
            HangGuard).Should().BeTrue("the call reads the windows and the focus");
        await Task.Delay(200);
        clock.Advance(timeout - TimeSpan.FromTicks(1));
        var returnedBeforeTheDeadline = call.IsCompleted;
        clock.Advance(TimeSpan.FromTicks(1));
        var (state, _) = await call.WaitAsync(HangGuard);

        // Assert - one deadline covers the whole call: it returns when the deadline passes, and not before
        returnedBeforeTheDeadline.Should().BeFalse("the call waits for its parts until the deadline");
        state.Success.Should().BeTrue();
        state.Elements.Should().BeNull();
        var error = state.Errors.Should().ContainSingle().Subject;
        error.Section.Should().Be("elements");
        error.ErrorCode.Should().Be(nameof(UIElementErrorCode.OperationTimedOut));
        state.Focus.Should().NotBeNull();
        state.Windows.Should().NotBeEmpty();
        state.Popups.Should().NotBeNull();
    }

    [Fact]
    public async Task APartThatFails_IsReportedWithItsOwnCode()
    {
        _elements.Setup(e => e.GetUIElementsAsync(It.IsAny<nint>(), It.IsAny<int>(), It.IsAny<UIElementFilter?>(),
                It.IsAny<IProgress<OperationProgress>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UIElementResult(false, Notepad, null, null, 0, 0, 1, "The window is not responding.", UIElementErrorCode.NotResponding));
        _inspection.Setup(i => i.GetFocusedElementAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider failed"));

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        state.Success.Should().BeTrue();
        state.Errors.Should().BeEquivalentTo(
        [
            new { Section = "focus", ErrorCode = nameof(UIElementErrorCode.OperationException) },
            new { Section = "elements", ErrorCode = nameof(UIElementErrorCode.NotResponding) }
        ]);
    }

    [Fact]
    public async Task TheWindowWalksWarnings_GoWithTheElements_AndOnlyWhenThereAreAny()
    {
        // Arrange - an elevated window, whose tree UI Automation cannot read, comes back empty (roadmap M3.F16)
        var (plain, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);
        const string elevated = "TargetElevated: Window 1706796 belongs to a process that runs at a higher integrity level.";
        _elements.Setup(e => e.GetUIElementsAsync(It.IsAny<nint>(), It.IsAny<int>(), It.IsAny<UIElementFilter?>(),
                It.IsAny<IProgress<OperationProgress>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Walk(Notepad) with { Warnings = [elevated] });

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        // Assert - the empty tree is explained, not just empty
        plain.Elements!.Warnings.Should().BeNull();
        state.Elements!.Count.Should().Be(0);
        state.Elements.Text.Should().BeNull();
        state.Elements.Warnings.Should().Equal(elevated);
    }

    [Fact]
    public async Task TheElementsWalk_StopsWithTheDeadline_KeepingWhatItRead()
    {
        // A cooperative walk returns what it read when its token is cancelled
        _elements.Setup(e => e.GetUIElementsAsync(It.IsAny<nint>(), It.IsAny<int>(), It.IsAny<UIElementFilter?>(),
                It.IsAny<IProgress<OperationProgress>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (nint handle, int _, UIElementFilter? _, IProgress<OperationProgress>? _, CancellationToken token) =>
            {
                await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
                return Walk(handle, Element("w1e1", "Button", "OK")) with
                {
                    Truncated = true, TruncationReason = UIElementTruncationReason.Timeout
                };
            });

        var clock = new ManualTimerClock();
        var timeout = TimeSpan.FromSeconds(1);

        // The walk is asked to stop when its part of the deadline is used up; the deadline itself never passes
        var call = CreateSut(clock).GetStateAsync(Request(timeout: timeout), CancellationToken.None);
        clock.Advance(DesktopStateService.PartBudget(timeout));
        var (state, _) = await call.WaitAsync(HangGuard);

        state.Errors.Should().BeNull();
        state.Elements!.Count.Should().Be(1);
        state.Elements.Truncated.Should().BeTrue();
        state.Elements.TruncationReason.Should().Be(UIElementTruncationReason.Timeout);
    }

    [Fact]
    public async Task TheElementsWalk_StuckInACallWhenItIsAskedToStop_StillHandsBackWhatItRead_BeforeTheDeadline()
    {
        // Arrange - the real walk over a fake tree: the second level's listing blocks past the deadline and ignores the stop. The
        // test's clock asks the walk to stop once it is stuck there, and never reaches the deadline: the walk's stop grace runs
        // on the worker's clock, and ends before the deadline (TheUiAutomationParts_GetAStopGraceThatEndsBeforeTheDeadline)
        using var stuck = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var panel = new FakeUiaNode("Pane", "Panel")
        {
            OnGetChildren = () =>
            {
                stuck.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
        };
        var tree = new FakeUiaTree().WithWindow(Notepad,
            new FakeUiaNode("Window", "notes.txt - Notepad").With(new FakeUiaNode("Button", "Save") { ActionPatterns = ["Invoke"] }, panel));
        var clock = new ManualTimerClock();
        var timeout = TimeSpan.FromSeconds(2);
        var sut = new DesktopStateService(_windows.Object, _session, _input, _inspection.Object, new UIElementService(tree, new UiaWorker(), Permissive.Windows, Permissive.TargetPolicy, Permissive.SecurityProbe),
            _popups.Object, _screenshots.Object, _policy, _security.Object, time: clock);

        try
        {
            // Act
            var call = sut.GetStateAsync(Request(window: Notepad, timeout: timeout), CancellationToken.None);
            stuck.Wait(HangGuard).Should().BeTrue("the walk reaches the second level");
            clock.Advance(DesktopStateService.PartBudget(timeout));
            var (state, _) = await call.WaitAsync(HangGuard);

            // Assert - the first level, cut short by the timeout; not an elements error with nothing
            state.Errors.Should().BeNull();
            state.Elements!.Text.Should().Contain("Button 'Save'");
            state.Elements.Truncated.Should().BeTrue();
            state.Elements.TruncationReason.Should().Be(UIElementTruncationReason.Timeout);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task AnOwnedDialogInFront_IsWalkedOnceAsAPopup_NotAgainInsideItsOwnersTree()
    {
        // Arrange - the real walk over a fake tree: Notepad's Save As dialog, which the HWND proxy also lists among Notepad's
        // children (roadmap M3.F9)
        var dialogHandle = (nint)0x1A0C00;
        var native = new Mock<INativeWindowWrapper>();
        foreach (var handle in new[] { Notepad, dialogHandle })
        {
            native.Setup(w => w.IsWindow(handle)).Returns(true);
            native.Setup(w => w.RespondsWithin(handle, It.IsAny<uint>())).Returns(true);
        }

        native.Setup(w => w.GetWindow(dialogHandle, 4)).Returns(Notepad);
        var dialog = new FakeUiaNode("Window", "Save As") { NativeWindowHandle = dialogHandle }.With(
            new FakeUiaNode("Button", "Save") { ActionPatterns = ["Invoke"] });
        var tree = new FakeUiaTree()
            .WithWindow(Notepad, new FakeUiaNode("Window", "notes.txt - Notepad").With(
                dialog, new FakeUiaNode("Document", "Text editor") { ActionPatterns = ["Value"] }))
            .WithWindow(dialogHandle, dialog);
        _popups.Setup(p => p.IsInForeground(Notepad)).Returns(true);
        _popups.Setup(p => p.GetPopupList(Notepad)).Returns(new PopupList(
            [new PopupWindow(dialogHandle, PopupKind.Dialog, "Save As", "#32770", 4242, Notepad, PopupRelation.Owned, null, false)], false));
        var sut = new DesktopStateService(_windows.Object, _session, _input, _inspection.Object,
            new UIElementService(tree, new UiaWorker(), native.Object, Permissive.TargetPolicy, Permissive.SecurityProbe), _popups.Object, _screenshots.Object, _policy, _security.Object);

        // Act
        var (state, _) = await sut.GetStateAsync(Request(window: Notepad), CancellationToken.None);

        // Assert
        var lines = state.Elements!.Text!.Split('\n');
        lines.Should().HaveCount(4);
        lines[0].Should().StartWith($"# popup {(long)dialogHandle} Dialog");
        lines[1].Should().Contain("Button 'Save'");
        lines[2].Should().StartWith($"# window {(long)Notepad}");
        lines[3].Should().Contain("Document 'Text editor'");
        state.Elements.Count.Should().Be(2);
    }

    [Fact]
    public async Task TheUiAutomationParts_GetAStopGraceThatEndsBeforeTheDeadline()
    {
        // Arrange
        TimeSpan? popupsGrace = null;
        _popups.Setup(p => p.GetActivePopupsAsync(It.IsAny<nint>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>()))
            .Callback((nint _, TimeSpan _, CancellationToken _, TimeSpan? grace) => popupsGrace = grace)
            .ReturnsAsync(new ActivePopupsResult(true, Notepad, "notes.txt - Notepad", true, [], 1));
        var timeout = TimeSpan.FromSeconds(1);
        var slack = timeout - DesktopStateService.PartBudget(timeout);

        // Act - on a clock that does not move, so every part is asked, however slowly a busy machine starts them
        await CreateSut(new ManualTimerClock()).GetStateAsync(Request(timeout: timeout), CancellationToken.None).WaitAsync(HangGuard);

        // Assert
        popupsGrace.Should().NotBeNull().And.BeGreaterThan(TimeSpan.Zero).And.BeLessThan(slack);
        _walks.Should().ContainSingle().Which.Filter!.StopGrace.Should().NotBeNull().And.BeLessThan(slack);
    }

    [Fact]
    public async Task AStopDuringThePopupsWalks_ReturnsTheirLines_WithoutStartingTheWindowsWalk()
    {
        // Arrange - the menu's walk runs until it is asked to stop, then hands back what it read
        _popups.Setup(p => p.IsInForeground(Notepad)).Returns(true);
        _popups.Setup(p => p.GetPopupList(Notepad)).Returns(new PopupList(
            [new PopupWindow(Menu, PopupKind.Menu, null, "#32768", 4242, 0, PopupRelation.SameProcess, null, false)], false));
        _elements.Setup(e => e.GetUIElementsAsync(It.IsAny<nint>(), It.IsAny<int>(), It.IsAny<UIElementFilter?>(),
                It.IsAny<IProgress<OperationProgress>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (nint handle, int _, UIElementFilter? filter, IProgress<OperationProgress>? _, CancellationToken token) =>
            {
                lock (_walks)
                {
                    _walks.Add((handle, filter));
                }

                await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
                return Walk(handle, Element("w4120036e1", "MenuItem", "Delete")) with
                {
                    Truncated = true, TruncationReason = UIElementTruncationReason.Timeout
                };
            });

        var clock = new ManualTimerClock();
        var timeout = TimeSpan.FromSeconds(2);

        // Act - the walks are asked to stop when their part of the deadline is used up
        var call = CreateSut(clock).GetStateAsync(Request(timeout: timeout), CancellationToken.None);
        clock.Advance(DesktopStateService.PartBudget(timeout));
        var (state, _) = await call.WaitAsync(HangGuard);

        // Assert - a window walk started with a stopped token would only cost time the deadline does not have
        _walks.Select(w => w.Handle).Should().Equal(Menu);
        state.Elements!.Text.Should().StartWith("# popup").And.Contain("MenuItem 'Delete'");
        state.Elements.TruncationReason.Should().Be(UIElementTruncationReason.Timeout);
        state.Errors.Should().BeNull();
    }

    [Fact]
    public async Task APopupOfADeniedAppOrOfTheAgentsHost_IsNotWalked_AndIsCounted()
    {
        // Arrange - the named window owns a credential prompt of a denied app (in front) and a popup of the agent's host
        var prompt = new nint(0x260A50);
        _popups.Setup(p => p.IsInForeground(Notepad)).Returns(true);
        _popups.Setup(p => p.GetPopupList(Notepad)).Returns(new PopupList(
        [
            new PopupWindow(prompt, PopupKind.Dialog, "Windows Security", "Credential Dialog Xaml Host", 777, Notepad, PopupRelation.Owned,
                null, true, IsDeniedByPolicy: true),
            new PopupWindow(0x260A60, PopupKind.Popup, null, "Host popup", 888, Notepad, PopupRelation.Owned, null, false,
                IsAgentHost: true),
            new PopupWindow(Menu, PopupKind.Menu, null, "#32768", 4242, 0, PopupRelation.SameProcess, null, false)
        ], false));
        _popups.Setup(p => p.GetActivePopupsAsync(Notepad, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>()))
            .ReturnsAsync(new ActivePopupsResult(true, Notepad, "notes.txt - Notepad", true,
                [new ActivePopup("w4120036e0", Menu, PopupKind.Menu, null, "#32768", 4242, "notepad", null, null, "Menu")], 2,
                PopupsExcluded: 2));

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(window: Notepad), CancellationToken.None);

        // Assert - a popup is never named: neither is read, as a desktop search leaves such windows out
        _walks.Select(w => w.Handle).Should().Equal([Menu, Notepad]);
        state.Elements!.Text.Should().StartWith("# popup 2492984 Menu").And.NotContain("Windows Security");
        state.Popups.Should().ContainSingle().Which.Handle.Should().Be(Menu);
        state.PopupsExcluded.Should().Be(2);
        state.Errors.Should().BeNull();
    }

    [Fact]
    public async Task WithTheTargetInFront_ItsOpenPopupsAreWalkedFirst_UnderHeaders_WithinMaxElements()
    {
        // Arrange - the default scope is find_ui_elements': windowAndPopups while the window or a popup is in front
        _popups.Setup(p => p.IsInForeground(Notepad)).Returns(true);
        _popups.Setup(p => p.GetPopupList(Notepad)).Returns(new PopupList(
        [
            new PopupWindow(Menu, PopupKind.Menu, null, "#32768", 4242, 0, PopupRelation.SameProcess, null, false),
            new PopupWindow(0x260A40, PopupKind.Tooltip, "Save", "tooltips_class32", 4242, 0, PopupRelation.SameProcess, null, false)
        ], false));

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(maxElements: 10), CancellationToken.None);

        // Assert
        state.Elements!.Scope.Should().Be(ElementSearchScope.WindowAndPopups);
        state.Elements.Text.Should().Be(
            "# popup 2492984 Menu\n" +
            "w4120036e1 MenuItem 'Delete' @10,20 80x24\nw4120036e2 MenuItem 'Rename' @10,20 80x24\n" +
            "# window 1706796 'notes.txt - Notepad'\n" +
            "w4120035e7 Button 'Save' @10,20 80x24\nw4120035e8 Edit 'File name' @10,20 80x24");
        state.Elements.Count.Should().Be(4);
        _walks.Select(w => w.Handle).Should().Equal([Menu, Notepad], "a tooltip is not walked, and the popups come first");
        _walks[0].Filter!.MaxElements.Should().Be(5, "the popups get at most half of maxElements");
        _walks[1].Filter!.MaxElements.Should().Be(8, "the window gets what the popups left");
    }

    [Fact]
    public async Task APopupWhoseProviderFails_IsSkipped_AndTheWindowIsStillRead()
    {
        _popups.Setup(p => p.IsInForeground(Notepad)).Returns(true);
        _popups.Setup(p => p.GetPopupList(Notepad)).Returns(new PopupList(
            [new PopupWindow(Menu, PopupKind.Menu, null, "#32768", 4242, 0, PopupRelation.SameProcess, null, false)], false));
        _elements.Setup(e => e.GetUIElementsAsync(Menu, It.IsAny<int>(), It.IsAny<UIElementFilter?>(),
                It.IsAny<IProgress<OperationProgress>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider failed"));

        var (state, _) = await CreateSut().GetStateAsync(Request(), CancellationToken.None);

        state.Errors.Should().BeNull();
        state.Elements!.Count.Should().Be(2, "the window's two elements are read");
        state.Elements.Text.Should().NotContain("# popup");
        state.Elements.Truncated.Should().BeTrue();
        state.Elements.TruncationReason.Should().Be(UIElementTruncationReason.ElementsSkipped);
    }

    [Fact]
    public async Task ScopeWindow_WalksOnlyTheWindow()
    {
        _popups.Setup(p => p.IsInForeground(Notepad)).Returns(true);

        var (state, _) = await CreateSut().GetStateAsync(Request(scope: ElementSearchScope.Window), CancellationToken.None);

        state.Elements!.Scope.Should().Be(ElementSearchScope.Window);
        _popups.Verify(p => p.GetPopupList(It.IsAny<nint>()), Times.Never);
    }

    [Fact]
    public async Task TheScreenshot_IsCaptureWindowsCapture_AtTheLongEdgeAskedFor()
    {
        // Arrange
        CaptureOptions? options = null;
        var metadata = new ScreenshotResult(true, "jpeg", "image/jpeg", 1280, 720, new CapturedRegion(0, 0, 1600, 900),
            new ImageToScreenTransform(0, 0, 1.25, 1.25), 0, 1.25, CaptureId: "c1-ab12");
        _screenshots.Setup(s => s.CaptureWindow(Notepad, true, It.IsAny<CaptureOptions>()))
            .Callback((nint _, bool _, CaptureOptions o) => options = o)
            .Returns(new ScreenCapture<ScreenshotResult>(metadata, new EncodedImage([1, 2, 3], "image/jpeg")));
        var include = new HashSet<DesktopStateSection>(DesktopStateRequest.DefaultInclude) { DesktopStateSection.Screenshot };

        // Act
        var (state, image) = await CreateSut().GetStateAsync(Request(include: include), CancellationToken.None);

        // Assert
        image!.MimeType.Should().Be("image/jpeg");
        state.Screenshot!.CaptureId.Should().Be("c1-ab12");
        options!.MaxDimension.Should().Be(1280);
        options.Output.Should().Be(CaptureOutputMode.Image, "nothing is written to a file");
    }

    [Fact]
    public async Task TheScreenshot_OfAWindowThePolicyDenies_IsRefused_EvenWhenNamed()
    {
        _policy = new TargetPolicy(TargetPolicySettings.Default with { DeniedProcesses = ["notepad"] }, Permissive.Windows);
        var include = new HashSet<DesktopStateSection> { DesktopStateSection.Screenshot };

        var (state, image) = await CreateSut().GetStateAsync(Request(window: Notepad, include: include), CancellationToken.None);

        // The window named is refused as the target: its capture, elements and popups are all left out
        image.Should().BeNull();
        state.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Section = "target", ErrorCode = nameof(ScreenshotErrorCode.TargetDeniedByPolicy) });
        _screenshots.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TheScreenshot_OfAWindowWhosePolicyCannotBeChecked_IsRefused()
    {
        // capture_window captures nothing when the window cannot be read; neither does the observation
        _windows.Setup(w => w.GetWindowInfo(Notepad)).Throws(new InvalidOperationException("access denied"));
        var include = new HashSet<DesktopStateSection> { DesktopStateSection.Screenshot };

        var (state, image) = await CreateSut().GetStateAsync(Request(window: Notepad, include: include), CancellationToken.None);

        image.Should().BeNull();
        state.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Section = "screenshot", ErrorCode = nameof(ScreenshotErrorCode.CaptureFailed) });
        _screenshots.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TheScreenshot_OfAWindowWhoseProcessCannotBeNamed_IsRefused_WhileThePolicyDeniesAnything()
    {
        // As capture_window: the window service reports a process it cannot name as "Unknown"
        _windows.Setup(w => w.GetWindowInfo(Notepad)).Returns(Window(Notepad, "Vault", WindowInfo.UnknownProcessName));
        var include = new HashSet<DesktopStateSection> { DesktopStateSection.Screenshot };

        var (state, image) = await CreateSut().GetStateAsync(Request(window: Notepad, include: include), CancellationToken.None);

        // The window named is refused as the target, as a denied one is: its capture, elements and popups are all left out
        image.Should().BeNull();
        state.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Section = "target", ErrorCode = nameof(ScreenshotErrorCode.TargetDeniedByPolicy) });
        _screenshots.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AFailedCapture_IsReportedWithItsCode()
    {
        _screenshots.Setup(s => s.CaptureWindow(Notepad, true, It.IsAny<CaptureOptions>()))
            .Returns(new ScreenCapture<ScreenshotResult>(new ScreenshotResult(false, null, null, 0, 0, null, null, null, null,
                "The window is minimized.", nameof(ScreenshotErrorCode.WindowMinimized)), null));

        var (state, image) = await CreateSut().GetStateAsync(
            Request(include: new HashSet<DesktopStateSection> { DesktopStateSection.Screenshot }), CancellationToken.None);

        image.Should().BeNull();
        state.Screenshot.Should().BeNull();
        state.Errors.Should().ContainSingle().Which.ErrorCode.Should().Be(nameof(ScreenshotErrorCode.WindowMinimized));
    }

    #region screenshotMarks (roadmap M3.F32)

    private static readonly CapturedWindow WalkedNotepad = new(Notepad, 4242, new WindowRect(0, 0, 1280, 720), true);

    private static readonly IReadOnlySet<DesktopStateSection> ScreenshotAndElements =
        new HashSet<DesktopStateSection> { DesktopStateSection.Screenshot, DesktopStateSection.Elements };

    /// <summary>What CaptureWindowWithElements was given, in the order of the calls the test records.</summary>
    private sealed record MarkedCapture(IReadOnlyList<UIElementInfo> Elements, ElementOverlayOptions Overlays, CapturedWindow? WalkedWindow,
        CaptureOptions Options);

    private MarkedCapture? _marked;

    private void SetUpMarkedCapture(List<string>? order = null, IReadOnlyList<string>? warnings = null,
        IReadOnlyList<ExcludedWindow>? excluded = null)
    {
        _screenshots.Setup(s => s.ReadCapturedWindow(Notepad, true))
            .Callback(() => order?.Add($"window, {_walks.Count} walks"))
            .Returns(WalkedNotepad);
        _screenshots.Setup(s => s.CaptureWindowWithElements(Notepad, It.IsAny<string?>(), It.IsAny<IReadOnlyList<UIElementInfo>>(), true,
                It.IsAny<ElementOverlayOptions>(), It.IsAny<CaptureOptions>(), It.IsAny<CapturedWindow?>()))
            .Callback((nint _, string? _, IReadOnlyList<UIElementInfo> elements, bool _, ElementOverlayOptions overlays, CaptureOptions options,
                CapturedWindow? walked) =>
            {
                order?.Add($"capture, {_walks.Count} walks");
                _marked = new MarkedCapture(elements, overlays, walked, options);
            })
            .Returns(() => new ScreenCapture<AnnotatedScreenshotResult>(
                new AnnotatedScreenshotResult(true, "png", "image/png", 1280, 720, Notepad, "notes.txt - Notepad",
                    new CapturedRegion(0, 0, 1280, 720), new ImageToScreenTransform(0, 0, 1, 1), [], _marked!.Elements.Count, 4, 1,
                    MonitorScaleFactor: 1.25, CaptureMethod: "PrintWindow", Warnings: warnings, CaptureId: warnings == null ? "c2-ab12" : null,
                    Legend: "[w4120035e7] Button 'Save' center=(50,32)", MarkPrefix: "w4120035", ExcludedFromCapture: excluded),
                new EncodedImage([1, 2, 3], "image/png")));
    }

    [Fact]
    public async Task TheMarkedScreenshot_KeepsTheWindowsThatKeptOutOfIt()
    {
        // Issue #17: a marked window copied from the screen lists the toast over it, as capture_with_elements does
        var toast = new ExcludedWindow(0x6000, DisplayAffinity.ExcludeFromCapture, "Enify", "Board saved", 900, 600, 320, 100);
        SetUpMarkedCapture(excluded: [toast]);

        var (state, _) = await CreateSut().GetStateAsync(Request(include: ScreenshotAndElements) with { ScreenshotMarks = true },
            CancellationToken.None);

        state.Screenshot!.ExcludedFromCapture.Should().Equal(toast);
    }

    [Fact]
    public async Task TheScreenshotMarks_AreTheElementLinesRefs_DrawnOnACaptureMadeAfterTheWalk()
    {
        // Arrange - the window is read before the walk, so the capture can tell whether it moved meanwhile
        var order = new List<string>();
        SetUpMarkedCapture(order);

        // Act
        var (state, image) = await CreateSut().GetStateAsync(Request(include: ScreenshotAndElements) with { ScreenshotMarks = true },
            CancellationToken.None);

        // Assert - the marks are the walk's own elements, so each mark's ref starts one of the elements lines
        order.Should().Equal("window, 0 walks", "capture, 1 walks");
        _marked!.Elements.Select(e => e.Ref).Should().Equal("w4120035e7", "w4120035e8");
        state.Elements!.Text!.Split('\n').Select(line => line.Split(' ')[0]).Should().Equal("w4120035e7", "w4120035e8");
        _marked.WalkedWindow.Should().Be(WalkedNotepad);
        _marked.Overlays.Should().Be(new ElementOverlayOptions { MarkMovedWindow = false });
        _marked.Options.MaxDimension.Should().Be(1280);
        _marked.Options.Output.Should().Be(CaptureOutputMode.Image);
        image!.MimeType.Should().Be("image/png");
        state.Screenshot!.CaptureId.Should().Be("c2-ab12");
        state.Screenshot.Width.Should().Be(1280);
        state.Screenshot.ScaleFactor.Should().Be(1.25);
        state.Screenshot.MarkPrefix.Should().Be("w4120035", "the tags leave out the window part their refs share (roadmap M3.F38)");
        state.Errors.Should().BeNull();
        _screenshots.Verify(s => s.CaptureWindow(It.IsAny<nint>(), It.IsAny<bool>(), It.IsAny<CaptureOptions>()), Times.Never);
    }

    [Fact]
    public async Task TheScreenshotMarks_LeaveThePopupsLinesOut_WhichTheWindowsCaptureDoesNotShow()
    {
        // Arrange
        SetUpMarkedCapture();
        _popups.Setup(p => p.IsInForeground(Notepad)).Returns(true);
        _popups.Setup(p => p.GetPopupList(Notepad)).Returns(new PopupList(
            [new PopupWindow(Menu, PopupKind.Menu, null, "#32768", 4242, 0, PopupRelation.SameProcess, null, false)], false));

        // Act
        var (state, _) = await CreateSut().GetStateAsync(Request(include: ScreenshotAndElements) with { ScreenshotMarks = true },
            CancellationToken.None);

        // Assert
        state.Elements!.Text.Should().Contain("w4120036e1 MenuItem 'Delete'");
        _marked!.Elements.Select(e => e.Ref).Should().Equal("w4120035e7", "w4120035e8");
    }

    [Fact]
    public async Task TheScreenshotMarks_OfAWindowThatMovedDuringTheWalk_AreLeftOut_WithTheCapturesWarning()
    {
        // The service leaves the marks out (MarkMovedWindow false) and says why; the observation passes its warning on
        SetUpMarkedCapture(warnings: [CaptureWarnings.Format(CaptureWarnings.WindowMoved, "the window moved, so no marks were drawn")]);

        var (state, image) = await CreateSut().GetStateAsync(Request(include: ScreenshotAndElements) with { ScreenshotMarks = true },
            CancellationToken.None);

        image.Should().NotBeNull();
        state.Screenshot!.CaptureId.Should().BeNull();
        state.Screenshot.Warnings.Should().ContainSingle().Which.Should().StartWith(CaptureWarnings.WindowMoved + ":");
    }

    [Fact]
    public async Task TheScreenshotMarks_OfAWalkThatFailed_LeaveACaptureWithoutMarks()
    {
        // Arrange
        SetUpMarkedCapture();
        _elements.Setup(e => e.GetUIElementsAsync(It.IsAny<nint>(), It.IsAny<int>(), It.IsAny<UIElementFilter?>(),
                It.IsAny<IProgress<OperationProgress>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider failed"));

        // Act
        var (state, image) = await CreateSut().GetStateAsync(Request(include: ScreenshotAndElements) with { ScreenshotMarks = true },
            CancellationToken.None);

        // Assert
        _marked!.Elements.Should().BeEmpty();
        image.Should().NotBeNull();
        state.Screenshot.Should().NotBeNull();
        state.Errors.Should().ContainSingle().Which.Section.Should().Be("elements");
    }

    [Fact]
    public async Task TheScreenshotMarks_OfAFailedCapture_AreReportedAsTheCapturesError()
    {
        _screenshots.Setup(s => s.CaptureWindowWithElements(Notepad, It.IsAny<string?>(), It.IsAny<IReadOnlyList<UIElementInfo>>(), true,
                It.IsAny<ElementOverlayOptions>(), It.IsAny<CaptureOptions>(), It.IsAny<CapturedWindow?>()))
            .Returns(new ScreenCapture<AnnotatedScreenshotResult>(new AnnotatedScreenshotResult(false, null, null, 0, 0, Notepad, null, null,
                null, null, 0, 0, 0, Error: "The window is minimized.", ErrorCode: nameof(ScreenshotErrorCode.WindowMinimized)), null));

        var (state, image) = await CreateSut().GetStateAsync(Request(include: ScreenshotAndElements) with { ScreenshotMarks = true },
            CancellationToken.None);

        image.Should().BeNull();
        state.Screenshot.Should().BeNull();
        state.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Section = "screenshot", ErrorCode = nameof(ScreenshotErrorCode.WindowMinimized) });
    }

    [Fact]
    public async Task TheScreenshotMarks_AreNotDrawn_OnAnOrdinaryScreenshot()
    {
        _screenshots.Setup(s => s.CaptureWindow(Notepad, true, It.IsAny<CaptureOptions>()))
            .Returns(new ScreenCapture<ScreenshotResult>(new ScreenshotResult(true, "png", "image/png", 1280, 720, null, null, 0, 1.0), null));

        await CreateSut().GetStateAsync(Request(include: ScreenshotAndElements), CancellationToken.None);

        _screenshots.Verify(s => s.CaptureWindow(Notepad, true, It.IsAny<CaptureOptions>()), Times.Once);
        _screenshots.Verify(s => s.ReadCapturedWindow(It.IsAny<nint>(), It.IsAny<bool>()), Times.Never);
        _screenshots.Verify(s => s.CaptureWindowWithElements(It.IsAny<nint>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<UIElementInfo>>(),
            It.IsAny<bool>(), It.IsAny<ElementOverlayOptions>(), It.IsAny<CaptureOptions>(), It.IsAny<CapturedWindow?>()), Times.Never);
    }

    #endregion

    [Fact]
    public void TheScreenshot_IsUnavailable_WhenTheUserTurnedCapturesOff()
    {
        CreateSut().ScreenshotUnavailable().Should().BeNull("every tool is served by default");

        _toolsets = ToolsetSelection.FromEnvironment(
            name => name == ToolsetSelection.ToolsetsVariable ? "-capture" : null, Toolsets.Server);
        CreateSut().ScreenshotUnavailable().Should().Contain("capture_window");

        _toolsets = ToolsetSelection.FromEnvironment(
            name => name == ToolsetSelection.ReadOnlyVariable ? "1" : null, Toolsets.Server);
        CreateSut().ScreenshotUnavailable().Should().NotBeNull("read-only mode serves no capture tool");
    }

    [Fact]
    public void TheObservation_IsUnavailable_WhenTheUserTurnedGetDesktopStateOff()
    {
        CreateSut().StateUnavailable().Should().BeNull("every tool is served by default");

        _toolsets = ToolsetSelection.FromEnvironment(
            name => name == ToolsetSelection.ToolsetsVariable ? "-elements" : null, Toolsets.Server);
        CreateSut().StateUnavailable().Should().Contain("get_desktop_state");

        _toolsets = ToolsetSelection.FromEnvironment(
            name => name == ToolsetSelection.ExcludeToolsVariable ? "get_desktop_state" : null, Toolsets.Server);
        CreateSut().StateUnavailable().Should().Contain("get_desktop_state");

        _toolsets = ToolsetSelection.FromEnvironment(
            name => name == ToolsetSelection.ToolsetsVariable ? "-windows" : null, Toolsets.Server);
        CreateSut().StateUnavailable().Should().BeNull("get_desktop_state is in the elements toolset");
    }

    [Fact]
    public void EveryObservation_IsAvailable_UnderTheLeanPreset()
    {
        // observe 'state' and 'changes' need get_desktop_state, and 'screenshot' capture_window: the lean preset serves both
        _toolsets = ToolsetSelection.FromEnvironment(
            name => name == ToolsetSelection.ToolsetsVariable ? Toolsets.LeanPreset : null, Toolsets.Server);

        var sut = CreateSut();

        sut.StateUnavailable().Should().BeNull();
        sut.ScreenshotUnavailable().Should().BeNull();
    }

    [Fact]
    public async Task ACancelledCall_IsCancelled()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => CreateSut().GetStateAsync(Request(), cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
