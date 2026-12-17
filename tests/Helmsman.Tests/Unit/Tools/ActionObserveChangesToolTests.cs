using ModelContextProtocol.Protocol;
using Helmsman.Infrastructure;
using Helmsman.Tools;

namespace Helmsman.Tests.Unit.Tools;

/// <summary>
/// observe 'changes' on the action tools: get_desktop_state's read of the window just before the action and the same read
/// after it, compared into changes; the act is sent once whatever the reads do, and a read that fails becomes a warning (with
/// the 'state' observation when there is one), never an error.
/// </summary>
public class ActionObserveChangesToolTests
{
    private static readonly nint Notepad = 0x1A0B2C;
    private static readonly nint Dialog = 0x5000;
    private static readonly nint InFront = 0x77;
    private static readonly DesktopWindow NotepadInFront = new(Notepad, "notes.txt - Notepad", "notepad", 4242);

    private const string Before = "w1e1 Window 'Form' @0,0 800x600\n  w1e2 Button 'Save' @10,40 80x24 [disabled]";
    private const string After = "w1e1 Window 'Form' @0,0 800x600\n  w1e2 Button 'Save' @10,40 80x24\n  w1e3 Text 'Saved' @10,80 80x20";

    private readonly Mock<IInputSimulationService> _input = new();
    private readonly Mock<IDialogService> _dialogs = new();
    private readonly Mock<IWindowService> _windows = new();
    private readonly Mock<IDesktopStateService> _desktopState = new();
    private readonly List<string> _order = [];
    private readonly Queue<Func<DesktopStateRequest, DesktopState>> _reads = new();
    private readonly List<DesktopStateRequest> _requests = [];

    public ActionObserveChangesToolTests()
    {
        var notepad = new WindowSummary(Notepad, "notes.txt - Notepad", "notepad", 4242);
        _input.Setup(s => s.MouseClick(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<MouseButton>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<MouseModifier>>(), It.IsAny<InputTarget>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => _order.Add("click"))
            .Returns((int x, int y, MouseButton button, int _, IReadOnlyList<MouseModifier> _, InputTarget _, bool _, CancellationToken _) =>
                new ClickResult(true, x, y, button.ToString()) { ReceivingWindow = notepad });
        _input.Setup(s => s.TypeTextAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<InputTarget>(), It.IsAny<bool>(), It.IsAny<TextControlChars?>(), It.IsAny<TextInputMethod>(), It.IsAny<CancellationToken>()))
            .Callback(() => _order.Add("type"))
            .ReturnsAsync((string text, int _, InputTarget _, bool _, TextControlChars? _, TextInputMethod _, CancellationToken _) =>
                new TypeTextResult(true, text.Length, text.Length) { ReceivingWindow = notepad });
        _input.Setup(s => s.SendKeysAsync(It.IsAny<string>(), It.IsAny<InputTarget>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => _order.Add("keys"))
            .ReturnsAsync((string keys, InputTarget _, bool _, int _, CancellationToken _) => new SendKeysResult(true, keys) { ReceivingWindow = notepad });
        _input.Setup(s => s.PressKeysAsync(It.IsAny<KeyList>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<InputTarget>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => _order.Add("press"))
            .ReturnsAsync(new SendKeysResult(true, "enter") { ReceivingWindow = notepad });
        _input.Setup(s => s.DragAsync(It.IsAny<DragRequest>(), It.IsAny<InputTarget>(), It.IsAny<InputTarget>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => _order.Add("drag"))
            .ReturnsAsync(new DragResult(true, 1, 2, 3, 4) { ReceivingWindow = notepad });
        _dialogs.Setup(d => d.RespondAsync(It.IsAny<DialogResponseRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => _order.Add("answer"))
            .ReturnsAsync(new DialogResponseResult(true, Dialog, "Notepad", DialogClosed: true));
        _windows.Setup(w => w.IsValidWindow(It.IsAny<nint>())).Returns(true);
        _desktopState.Setup(s => s.GetStateAsync(It.IsAny<DesktopStateRequest>(), It.IsAny<CancellationToken>()))
            .Callback((DesktopStateRequest request, CancellationToken _) =>
            {
                _order.Add($"read {request.Window}");
                _requests.Add(request);
            })
            .ReturnsAsync((DesktopStateRequest request, CancellationToken _) =>
                new DesktopStateSnapshot((_reads.Count > 0 ? _reads.Dequeue() : r => State(r.Window ?? InFront, After))(request), null));
    }

    private InputSimulationTools CreateInputSut() => new(_input.Object, Mock.Of<ICoordinateSpaceResolver>(), Permissive.HostConfirmation, _windows.Object, _desktopState.Object);

    private DialogTools CreateDialogSut() => new(_dialogs.Object, Mock.Of<IFileDialogService>(), Permissive.HostConfirmation, _windows.Object, _desktopState.Object);

    /// <summary>
    /// A comparison read of <paramref name="window"/>: every element line with a stamp whose states were read, and nothing
    /// focused (its focus read found no focused element).
    /// </summary>
    private static DesktopState State(nint window, string text, DesktopWindow? foreground = null) =>
        new(true, window, "notes.txt - Notepad", foreground ?? NotepadInFront, SessionLockState.Unlocked, null, null,
            new DesktopInputState(false), null, null, null,
            new DesktopElements(text, text.Split('\n').Length, false, null, ElementSearchScope.Window)
            {
                Stamps = text.Split('\n').Select(_ => (ElementStamp?)new ElementStamp()).ToList()
            }, null, [new DesktopStateError("focus", "ElementNotFound", "No element has keyboard focus.")], 9);

    [Fact]
    public async Task MouseClick_ReadsBeforeAndAfter_AndReturnsOnlyWhatChanged()
    {
        _reads.Enqueue(r => State(r.Window ?? InFront, Before));

        var result = await CreateInputSut().MouseClick(100, 200, windowHandle: Notepad, observe: ObserveMode.Changes);

        _order.Should().Equal($"read {Notepad}", "click", $"read {Notepad}");
        result.IsError.Should().NotBe(true);
        result.Content.Should().ContainSingle();
        var payload = result.Payload<ClickResult>();
        payload.Observed.Should().BeNull("changes replaces the whole observation");
        payload.Changes!.Changed.Should().BeTrue();
        payload.Changes.Added.Should().Be("w1e3 Text 'Saved' @10,80 80x20");
        payload.Changes.Updated.Should().Be("w1e2 Button 'Save' (now enabled)");
    }

    [Fact]
    public async Task NothingChanged_SaysSo()
    {
        _reads.Enqueue(r => State(r.Window ?? InFront, After));

        var result = await CreateInputSut().TypeText("x", windowHandle: Notepad, observe: ObserveMode.Changes);

        result.Payload<TypeTextResult>().Changes!.Changed.Should().BeFalse();
        result.Payload<TypeTextResult>().Changes!.Warning.Should().BeNull();
        // false is said only after a second look, a moment later, also finds nothing changed
        _order.Should().Equal($"read {Notepad}", "type", $"read {Notepad}", $"read {Notepad}");
    }

    [Fact]
    public async Task ALateChange_IsSeenByTheSecondLook()
    {
        _reads.Enqueue(r => State(r.Window ?? InFront, Before));
        _reads.Enqueue(r => State(r.Window ?? InFront, Before));

        var result = await CreateInputSut().MouseClick(100, 200, windowHandle: Notepad, observe: ObserveMode.Changes);

        _order.Should().Equal($"read {Notepad}", "click", $"read {Notepad}", $"read {Notepad}");
        var changes = result.Payload<ClickResult>().Changes!;
        changes.Changed.Should().BeTrue();
        changes.Added.Should().Be("w1e3 Text 'Saved' @10,80 80x20");
    }

    [Fact]
    public async Task ASecondLookThatFails_IsUnknownNotUnchanged()
    {
        _reads.Enqueue(r => State(r.Window ?? InFront, After));
        _reads.Enqueue(r => State(r.Window ?? InFront, After));
        _reads.Enqueue(_ => throw new TimeoutException());

        var result = await CreateInputSut().TypeText("x", windowHandle: Notepad, observe: ObserveMode.Changes);

        var changes = result.Payload<TypeTextResult>().Changes!;
        changes.Changed.Should().BeNull();
        changes.Warning.Should().Contain("second look");
    }

    [Fact]
    public async Task NoTimeLeftToLookAgain_IsUnknownNotUnchanged()
    {
        var before = await ActionObservation.BeforeAsync(ObserveMode.Changes, Notepad, _desktopState.Object, CancellationToken.None,
            remaining: TimeSpan.FromMilliseconds(240));

        var result = await ActionObservation.ResultAsync(new TypeTextResult(true, 1, 1), true, Notepad, false, ObserveMode.Changes,
            (r, s) => r with { Observed = s }, _desktopState.Object, _windows.Object, CancellationToken.None, before,
            (r, c) => r with { Changes = c });

        var changes = result.Payload<TypeTextResult>().Changes!;
        changes.Changed.Should().BeNull();
        changes.Warning.Should().Contain("no time left");
        _requests.Should().HaveCount(2, "the second look is not made without time for it");
    }

    [Fact]
    public async Task TheSecondLook_GetsOnlyTheTimeTheCallHasLeft()
    {
        var before = await ActionObservation.BeforeAsync(ObserveMode.Changes, Notepad, _desktopState.Object, CancellationToken.None,
            remaining: TimeSpan.FromMilliseconds(1000));

        var result = await ActionObservation.ResultAsync(new TypeTextResult(true, 1, 1), true, Notepad, false, ObserveMode.Changes,
            (r, s) => r with { Observed = s }, _desktopState.Object, _windows.Object, CancellationToken.None, before,
            (r, c) => r with { Changes = c });

        result.Payload<TypeTextResult>().Changes!.Changed.Should().BeFalse();
        _requests.Should().HaveCount(3);
        _requests[2].Timeout.Should().BeLessThan(TimeSpan.FromMilliseconds(1000));
    }

    [Fact]
    public async Task WithoutADeadline_ASlowWindow_StillGetsARealSecondLook_AndARealFalse()
    {
        // A window whose read takes about 0.9 s: the second read gets about twice that, so it ends and says nothing changed
        var before = await ActionObservation.BeforeAsync(ObserveMode.Changes, Notepad, _desktopState.Object, CancellationToken.None);
        _reads.Enqueue(r =>
        {
            Thread.Sleep(900);
            return State(r.Window ?? InFront, After);
        });
        _reads.Enqueue(r =>
        {
            Thread.Sleep(1000);
            return State(r.Window ?? InFront, After);
        });

        var result = await ActionObservation.ResultAsync(new TypeTextResult(true, 1, 1), true, Notepad, false, ObserveMode.Changes,
            (r, s) => r with { Observed = s }, _desktopState.Object, _windows.Object, CancellationToken.None, before,
            (r, c) => r with { Changes = c });

        var changes = result.Payload<TypeTextResult>().Changes!;
        changes.Changed.Should().BeFalse();
        changes.Warning.Should().BeNull();
        _requests.Should().HaveCount(3);
        _requests[2].Timeout.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(1700), "twice the first read's 0.9 s");
    }

    [Fact]
    public async Task WithoutADeadline_AVerySlowWindow_GetsNoMoreThanTheReadsOwnTimeoutForTheSecondLook()
    {
        // A first read of 2.7 s would give the second 5.4 s: it gets the read's own default timeout of 5 s at most
        var before = await ActionObservation.BeforeAsync(ObserveMode.Changes, Notepad, _desktopState.Object, CancellationToken.None);
        _reads.Enqueue(r =>
        {
            Thread.Sleep(2700);
            return State(r.Window ?? InFront, After);
        });
        _reads.Enqueue(r => State(r.Window ?? InFront, After));

        var result = await ActionObservation.ResultAsync(new TypeTextResult(true, 1, 1), true, Notepad, false, ObserveMode.Changes,
            (r, s) => r with { Observed = s }, _desktopState.Object, _windows.Object, CancellationToken.None, before,
            (r, c) => r with { Changes = c });

        result.Payload<TypeTextResult>().Changes!.Changed.Should().BeFalse();
        _requests.Should().HaveCount(3);
        _requests[2].Timeout.Should().BeLessThanOrEqualTo(TimeSpan.FromMilliseconds(5010))
            .And.BeGreaterThan(TimeSpan.FromMilliseconds(4500));
    }

    [Fact]
    public async Task WithoutADeadline_AFastWindow_GetsTheReadDeadlineForTheSecondLook()
    {
        var before = await ActionObservation.BeforeAsync(ObserveMode.Changes, Notepad, _desktopState.Object, CancellationToken.None);

        var result = await ActionObservation.ResultAsync(new TypeTextResult(true, 1, 1), true, Notepad, false, ObserveMode.Changes,
            (r, s) => r with { Observed = s }, _desktopState.Object, _windows.Object, CancellationToken.None, before,
            (r, c) => r with { Changes = c });

        result.Payload<TypeTextResult>().Changes!.Changed.Should().BeFalse();
        _requests.Should().HaveCount(3);
        _requests[2].Timeout.Should().BeGreaterThan(TimeSpan.FromMilliseconds(1400))
            .And.BeLessThanOrEqualTo(ActionObservation.BeforeReadDeadline + TimeSpan.FromMilliseconds(10));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1400)]
    public async Task TheSecondLooksReadOfTheWindowInFront_GetsOnlyWhatIsLeftOfItsBudget(int? remainingMs)
    {
        // The second look finds another window in front and reads it too: that read gets what the first read left, no more
        var before = await ActionObservation.BeforeAsync(ObserveMode.Changes, Notepad, _desktopState.Object, CancellationToken.None,
            remaining: remainingMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null);
        _reads.Enqueue(r => State(r.Window ?? InFront, After));
        _reads.Enqueue(r =>
        {
            Thread.Sleep(400);
            return State(r.Window ?? InFront, After, new DesktopWindow(Dialog, "Save", "notepad", 4242));
        });
        _reads.Enqueue(r => State(r.Window ?? Dialog, "w2e1 Button 'OK' @0,0 80x24", new DesktopWindow(Dialog, "Save", "notepad", 4242)));

        var result = await ActionObservation.ResultAsync(new TypeTextResult(true, 1, 1), true, Notepad, false, ObserveMode.Changes,
            (r, s) => r with { Observed = s }, _desktopState.Object, _windows.Object, CancellationToken.None, before,
            (r, c) => r with { Changes = c });

        result.Payload<TypeTextResult>().Changes!.Changed.Should().BeTrue();
        _requests.Should().HaveCount(4);
        // Without a deadline the look has its wait and the read deadline, 1.5 s, as the first read was fast
        var budget = TimeSpan.FromMilliseconds(remainingMs ?? 1650);
        _requests[3].Window.Should().BeNull("the window in front is read");
        _requests[3].Timeout.Should().BeLessThanOrEqualTo(budget - TimeSpan.FromMilliseconds(150 + 400 - 10));
    }

    [Fact]
    public async Task ASecondLookThatRanOutOfItsBudget_IsUnknownNotUnchanged()
    {
        // The first read after the action took what the call had left: no second look is started
        var before = await ActionObservation.BeforeAsync(ObserveMode.Changes, Notepad, _desktopState.Object, CancellationToken.None,
            remaining: TimeSpan.FromMilliseconds(600));
        _reads.Enqueue(r =>
        {
            Thread.Sleep(400);
            return State(r.Window ?? InFront, After);
        });

        var result = await ActionObservation.ResultAsync(new TypeTextResult(true, 1, 1), true, Notepad, false, ObserveMode.Changes,
            (r, s) => r with { Observed = s }, _desktopState.Object, _windows.Object, CancellationToken.None, before,
            (r, c) => r with { Changes = c });

        result.Payload<TypeTextResult>().Changes!.Changed.Should().BeNull();
        _requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task EveryInputTool_ComparesAroundItsInput()
    {
        var tools = CreateInputSut();

        var keys = await tools.SendKeys("{ENTER}", windowHandle: Notepad, observe: ObserveMode.Changes);
        var press = await tools.PressKeys(KeyList.Of("enter"), windowHandle: Notepad, observe: ObserveMode.Changes);
        var drag = await tools.Drag(1, 2, 3, 4, windowHandle: Notepad, observe: ObserveMode.Changes);

        // Nothing changes here, so each comparison looks a second time before it says so
        _order.Should().Equal($"read {Notepad}", "keys", $"read {Notepad}", $"read {Notepad}", $"read {Notepad}", "press",
            $"read {Notepad}", $"read {Notepad}", $"read {Notepad}", "drag", $"read {Notepad}", $"read {Notepad}");
        keys.Payload<SendKeysResult>().Changes.Should().NotBeNull();
        press.Payload<SendKeysResult>().Changes.Should().NotBeNull();
        drag.Payload<DragResult>().Changes.Should().NotBeNull();
    }

    [Fact]
    public async Task AFailedReadBefore_StillActsOnce_AndWarnsWithTheStateObservation()
    {
        _reads.Enqueue(r => State(r.Window ?? InFront, Before) with
        {
            Errors = [new DesktopStateError("elements", "Timeout", "slow")]
        });

        var result = await CreateInputSut().MouseClick(100, 200, windowHandle: Notepad, observe: ObserveMode.Changes);

        _order.Count(o => o == "click").Should().Be(1);
        result.IsError.Should().NotBe(true);
        var payload = result.Payload<ClickResult>();
        payload.Changes!.Changed.Should().BeNull();
        payload.Changes.Warning.Should().Contain("before");
        payload.Observed.Should().NotBeNull("the agent still sees the window after the click");
    }

    [Fact]
    public async Task AReadBeforeThatThrows_StillActsOnce()
    {
        _desktopState.SetupSequence(s => s.GetStateAsync(It.IsAny<DesktopStateRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"))
            .ReturnsAsync(new DesktopStateSnapshot(State(Notepad, After), null));

        var result = await CreateInputSut().MouseClick(100, 200, windowHandle: Notepad, observe: ObserveMode.Changes);

        _order.Count(o => o == "click").Should().Be(1);
        result.IsError.Should().NotBe(true);
        result.Payload<ClickResult>().Changes!.Warning.Should().Contain("InvalidOperationException");
    }

    [Fact]
    public async Task AReadAfterThatThrows_IsAWarning_NotAnError()
    {
        _desktopState.SetupSequence(s => s.GetStateAsync(It.IsAny<DesktopStateRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DesktopStateSnapshot(State(Notepad, Before), null))
            .ThrowsAsync(new InvalidOperationException("boom"));

        var result = await CreateInputSut().MouseClick(100, 200, windowHandle: Notepad, observe: ObserveMode.Changes);

        result.IsError.Should().NotBe(true);
        result.Payload<ClickResult>().Changes!.Changed.Should().BeNull();
        result.Payload<ClickResult>().Changes!.Warning.Should().Contain("after");
    }

    [Fact]
    public async Task AReadAfterThatTimedOut_IsAWarning_WithTheStateObservation()
    {
        _reads.Enqueue(r => State(r.Window ?? InFront, Before));
        _reads.Enqueue(r => State(r.Window ?? InFront, After) with
        {
            Elements = new DesktopElements(After, 3, true, UIElementTruncationReason.Timeout, ElementSearchScope.Window)
        });

        var result = await CreateInputSut().MouseClick(100, 200, windowHandle: Notepad, observe: ObserveMode.Changes);

        var payload = result.Payload<ClickResult>();
        payload.Changes!.Changed.Should().BeNull();
        payload.Observed.Should().NotBeNull();
    }

    [Fact]
    public async Task AWindowThatClosed_ReadsTheWindowInFront_AndListsItsLines()
    {
        _reads.Enqueue(r => State(r.Window ?? InFront, Before));
        _windows.Setup(w => w.IsValidWindow(Notepad)).Returns(false);

        var result = await CreateInputSut().SendKeys("%{F4}", windowHandle: Notepad, observe: ObserveMode.Changes);

        _order.Should().Equal($"read {Notepad}", "keys", "read ");
        var changes = result.Payload<SendKeysResult>().Changes!;
        changes.WindowClosed.Should().BeTrue();
        changes.WindowWas.Should().Be(Notepad);
        changes.WindowHandle.Should().Be(InFront);
        changes.Added.Should().StartWith("w1e1 Window 'Form'");
    }

    [Fact]
    public async Task AnotherWindowInFront_IsReadAndItsLinesListed()
    {
        var saveAs = new DesktopWindow(0x4444, "Save As", "notepad", 4242);
        _reads.Enqueue(r => State(Notepad, Before));
        _reads.Enqueue(r => State(Notepad, Before, saveAs));
        _reads.Enqueue(r => State(0x4444, "w2e1 Window 'Save As' @0,0 400x300", saveAs));

        var result = await CreateInputSut().SendKeys("^+s", windowHandle: Notepad, observe: ObserveMode.Changes);

        _order.Should().Equal($"read {Notepad}", "keys", $"read {Notepad}", "read ");
        var changes = result.Payload<SendKeysResult>().Changes!;
        changes.Foreground.Should().Be(saveAs);
        changes.WindowHandle.Should().Be(0x4444);
        changes.WindowWas.Should().Be(Notepad);
        changes.Added.Should().Be("w2e1 Window 'Save As' @0,0 400x300");
    }

    [Fact]
    public async Task AFailedInput_IsStillCompared_AndStaysAnError()
    {
        _input.Setup(s => s.MouseClick(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<MouseButton>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<MouseModifier>>(), It.IsAny<InputTarget>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(new ClickResult(false, 100, 200, "left", "Covered.", InputErrorCode.TargetOccluded));

        var result = await CreateInputSut().MouseClick(100, 200, windowHandle: Notepad, observe: ObserveMode.Changes);

        result.IsError.Should().BeTrue();
        result.Payload<ClickResult>().Changes.Should().NotBeNull();
    }

    [Fact]
    public async Task RespondToDialog_PressThatClosedTheDialog_ComparesWithTheWindowInFront()
    {
        _reads.Enqueue(r => State(Dialog, "w3e1 Button 'OK' @0,0 10x10"));
        _windows.Setup(w => w.IsValidWindow(Dialog)).Returns(false);

        var result = await CreateDialogSut().RespondToDialog("ok", handle: Dialog, observe: ObserveMode.Changes);

        _order.Should().Equal($"read {Dialog}", "answer", "read ");
        var changes = result.Payload<DialogResponseResult>().Changes!;
        changes.WindowClosed.Should().BeTrue();
        changes.WindowHandle.Should().Be(InFront);
    }

    [Fact]
    public async Task RespondToDialog_ReadOnly_IsNotCompared()
    {
        var result = await CreateDialogSut().RespondToDialog(handle: Dialog, observe: ObserveMode.Changes);

        _order.Should().Equal("answer");
        result.Payload<DialogResponseResult>().Changes.Should().BeNull();
    }

    [Fact]
    public async Task ObserveChanges_IsRefusedBeforeAnythingIsSent_WhenGetDesktopStateIsNotServed()
    {
        _desktopState.Setup(s => s.StateUnavailable()).Returns("observe returns get_desktop_state's observation.");

        await FluentActions.Awaiting(() => CreateInputSut().MouseClick(100, 200, windowHandle: Notepad, observe: ObserveMode.Changes))
            .Should().ThrowAsync<ToolErrorException>();

        _input.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task BothReads_AreComparisonReads_UpToTheMostElements()
    {
        _reads.Enqueue(r => State(r.Window ?? InFront, Before));

        await CreateInputSut().MouseClick(100, 200, windowHandle: Notepad, observe: ObserveMode.Changes);

        _requests.Should().HaveCount(2);
        _requests.Should().OnlyContain(r => r.ForComparison && r.MaxElements == 500 && r.InteractableOnly);
    }

    [Fact]
    public async Task TheReadBefore_HasAShortDeadline()
    {
        _reads.Enqueue(r => State(r.Window ?? InFront, Before));

        await CreateInputSut().MouseClick(100, 200, windowHandle: Notepad, observe: ObserveMode.Changes);

        _requests[0].Timeout.Should().Be(TimeSpan.FromMilliseconds(1500), "a hung window must not hold up the action");
    }

    [Theory]
    [InlineData(400, 200)]
    [InlineData(1_000, 500)]
    [InlineData(2_000, 1_000)]
    [InlineData(5_000, 1_500)]
    public async Task TheReadBefore_NeverTakesMoreThanHalfOfWhatTheCallHasLeft(int remainingMs, int readMs)
    {
        // The other half is the act's (or run_steps' steps'): a slow read must not leave them no time
        var before = await ActionObservation.BeforeAsync(ObserveMode.Changes, Notepad, _desktopState.Object, CancellationToken.None,
            remaining: TimeSpan.FromMilliseconds(remainingMs));

        before!.State.Should().NotBeNull();
        _requests.Should().ContainSingle().Which.Timeout.Should().Be(TimeSpan.FromMilliseconds(readMs));
    }

    [Fact]
    public async Task TheReadBefore_IsNotMade_WhenTheCallHasNoTimeLeft()
    {
        var before = await ActionObservation.BeforeAsync(ObserveMode.Changes, Notepad, _desktopState.Object, CancellationToken.None,
            remaining: TimeSpan.Zero);

        before!.State.Should().BeNull();
        before.Warning.Should().Contain("not made");
        _requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AReadBeforeThatTimedOut_ActsOnce_AndTheReadAfterIsAPlainStateRead()
    {
        _reads.Enqueue(r => State(r.Window ?? InFront, Before) with
        {
            Elements = new DesktopElements(Before, 2, true, UIElementTruncationReason.Timeout, ElementSearchScope.Window)
        });

        var result = await CreateInputSut().MouseClick(100, 200, windowHandle: Notepad, observe: ObserveMode.Changes);

        _order.Count(o => o == "click").Should().Be(1);
        var payload = result.Payload<ClickResult>();
        payload.Changes!.Changed.Should().BeNull();
        payload.Observed.Should().NotBeNull();
        _requests[1].ForComparison.Should().BeFalse("with nothing to compare, the read is the 'state' observation's own");
        _requests[1].MaxElements.Should().Be(80);
    }

    [Theory]
    [InlineData(InputErrorCode.PausedByUser)]
    [InlineData(InputErrorCode.BlockedByModal)]
    [InlineData(InputErrorCode.TargetElevated)]
    [InlineData(InputErrorCode.TargetDeniedByPolicy)]
    [InlineData(InputErrorCode.TargetIsAgentHost)]
    public async Task AnActionRefusedBeforeItWasSent_HasNoChanges_AndNoReadAfter(InputErrorCode refusal)
    {
        _reads.Enqueue(r => State(r.Window ?? InFront, Before));
        _input.Setup(s => s.MouseClick(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<MouseButton>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<MouseModifier>>(), It.IsAny<InputTarget>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => _order.Add("click"))
            .Returns(new ClickResult(false, 100, 200, "left", "Refused.", refusal));

        var result = await CreateInputSut().MouseClick(100, 200, windowHandle: Notepad, observe: ObserveMode.Changes);

        result.IsError.Should().BeTrue();
        _order.Should().Equal($"read {Notepad}", "click");
        var payload = result.Payload<ClickResult>();
        payload.Changes.Should().BeNull("a refused action changed nothing");
        payload.Observed.Should().BeNull();
    }

    [Fact]
    public async Task TheClientsCancellationAfterTheAct_CancelsTheReadAfter()
    {
        using var cancellation = new CancellationTokenSource();
        _input.Setup(s => s.MouseClick(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<MouseButton>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<MouseModifier>>(), It.IsAny<InputTarget>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                _order.Add("click");
                cancellation.Cancel();
            })
            .Returns(new ClickResult(true, 100, 200, "left"));
        _desktopState.SetupSequence(s => s.GetStateAsync(It.IsAny<DesktopStateRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DesktopStateSnapshot(State(Notepad, Before), null))
            .ThrowsAsync(new OperationCanceledException(cancellation.Token));

        await FluentActions.Awaiting(() => CreateInputSut().MouseClick(100, 200, windowHandle: Notepad, observe: ObserveMode.Changes,
                cancellationToken: cancellation.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        _order.Should().ContainSingle(o => o == "click");
    }

    [Fact]
    public async Task TheChangesResult_SerializesWithoutTheFocusValue()
    {
        _reads.Enqueue(r => State(Notepad, After) with
        {
            Focus = new DesktopFocus("w1e2", "Edit", "Name", null, null, Notepad, "notepad") { ValueStamp = 1 }
        });
        _reads.Enqueue(r => State(Notepad, After) with
        {
            Focus = new DesktopFocus("w1e2", "Edit", "Name", null, null, Notepad, "notepad") { ValueStamp = 2 }
        });

        var result = await CreateInputSut().TypeText("x", windowHandle: Notepad, observe: ObserveMode.Changes);

        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        text.Should().Contain("\"focusValueChanged\":true").And.NotContain("valueStamp", "the hash is never returned");
    }
}
