namespace Helmsman.Tests.Unit.Services;

/// <summary>
/// The window in front changes between the keys of one keyboard call (roadmap M7.14): a key that closes the dialog that
/// receives the keys (Esc, Enter) must not be followed by keys into the window behind it, with a result that names the
/// dialog. Seen on Word: press_keys "esc a" with Find and Replace in front of the named document closed the box and typed
/// "a" into the document. The real input service and the real guard run over mocked windows, <see cref="FakeInputWrapper"/>
/// and a clock that only the test moves, so nothing reaches the desktop and no test sleeps.
/// </summary>
public class InputSimulationServiceReceiverChangeTests
{
    private const uint GwOwner = 4;
    private const uint KeyUp = 0x0002;
    private const ushort VkEscape = 0x1B, VkReturn = 0x0D, VkControl = 0x11, VkLControl = 0xA2, VkShift = 0x10;

    private static readonly nint Document = 0x200;      // the window the calls name
    private static readonly nint GoTo = 0x210;          // a modeless dialog the document owns
    private static readonly nint HiddenOwner = 0x280;   // a hidden window of the application that owns its dialogs
    private static readonly nint FindBox = 0x290;       // Find and Replace: owned by HiddenOwner, not by the document
    private static readonly nint Calculator = 0x700;    // another application
    private const int WordPid = 2001;
    private const int CalculatorPid = 7001;

    private readonly Mock<INativeWindowWrapper> _windows = new();
    private readonly Mock<IWindowService> _windowService = new();
    private readonly Mock<IForegroundService> _foreground = new();
    private readonly Mock<IProcessSecurityProbe> _security = new();
    private readonly Mock<INativeThreadInputWrapper> _threads = new();
    private readonly FakeInputWrapper _input = new();
    private readonly FakeKeyboardLayoutWrapper _layouts = new();
    private readonly ManualClock _clock = new();
    private readonly List<TimeSpan> _delays = [];
    private readonly InputSession _session;
    private nint _inFront;

    /// <summary>What the application does once it has had <see cref="_closesAfter"/> to act on the key; null when nothing.</summary>
    private Action? _pending;
    private TimeSpan _closesAfter;

    public InputSimulationServiceReceiverChangeTests()
    {
        _session = new InputSession(_input);
        _threads.Setup(t => t.GetGuiThreadInfo(It.IsAny<uint>())).Returns(new GuiThreadInfo(0, 0, 0, 0, 0));

        Window(Document, WordPid, "winword", "Report - Word");
        Window(GoTo, WordPid, "winword", "Go To", owner: Document);
        Window(HiddenOwner, WordPid, "winword", "", visible: false);
        Window(FindBox, WordPid, "winword", "Find and Replace", owner: HiddenOwner);
        Window(Calculator, CalculatorPid, "CalculatorApp", "Calculator");

        var medium = new ProcessIntegrity(0, IntegrityLevel.Medium, ProcessIntegrity.MediumRid, false, null);
        _security.Setup(s => s.ServerIntegrity).Returns(medium);
        _security.Setup(s => s.GetIntegrity(It.IsAny<int>())).Returns(medium);
        _security.Setup(s => s.IsInputDesktopAvailable()).Returns(true);

        _windows.Setup(w => w.GetForegroundWindow()).Returns(() => _inFront);

        // As the real service: a window the target owns counts as the target in front, and is left there
        _foreground.Setup(f => f.IsInFront(It.IsAny<nint>())).Returns((nint handle) => InFrontOf(handle));
        _foreground.Setup(f => f.EnsureForeground(It.IsAny<nint>(), It.IsAny<int>()))
            .Returns((nint handle, int _) =>
            {
                var already = InFrontOf(handle);
                _inFront = already ? _inFront : handle;
                return new FocusOutcome
                {
                    Target = handle,
                    IsForeground = true,
                    Method = already ? FocusMethod.Already : FocusMethod.SetForeground,
                    ForegroundHandle = _inFront
                };
            });
    }

    private bool InFrontOf(nint handle) => _inFront != 0 && WindowOwnerChain.IsOwnedBy(_windows.Object, _inFront, handle);

    private void Window(nint handle, int processId, string processName, string title, nint owner = 0, bool visible = true)
    {
        _windows.Setup(w => w.IsWindow(handle)).Returns(true);
        _windows.Setup(w => w.IsWindowVisible(handle)).Returns(visible);
        _windows.Setup(w => w.GetAncestor(handle, It.IsAny<WindowAncestor>())).Returns(handle);
        _windows.Setup(w => w.GetWindow(handle, GwOwner)).Returns(owner);
        _windows.Setup(w => w.GetWindowThreadProcessId(handle)).Returns((uint)processId);
        _windows.Setup(w => w.GetWindowThreadId(handle)).Returns((uint)processId + 1);
        _windows.Setup(w => w.GetWindowLongPtr(handle, -16)).Returns(new nint(visible ? 0x10CF0000 : 0x00CF0000));
        _threads.Setup(t => t.GetWindowThreadId(handle)).Returns((uint)processId + 1);
        _windowService.Setup(s => s.GetWindowInfo(handle))
            .Returns(TestDataFactory.CreateWindowInfo((int)handle, title, processName, processId));
    }

    private InputSimulationService CreateSut()
    {
        var guard = new InputTargetGuard(
            _windows.Object, new Mock<INativeHitTestWrapper>().Object, _threads.Object, new Mock<INativeProcessWrapper>().Object,
            _windowService.Object, _foreground.Object, _security.Object, new Mock<IHostGuard>().Object,
            new TargetPolicy(TargetPolicySettings.Default, Permissive.Windows), InputGuardOptions.Default);
        return new InputSimulationService(TestDataFactory.CreateMockMonitorService().Object, _input, guard, _session,
            Permissive.PasteGuard, Permissive.Takeover, keyboardLayout: _layouts)
        {
            Clock = _clock,
            Delay = (wait, _) =>
            {
                // No sleep: the test's clock moves, and the application gets that much time to act on the last key
                _delays.Add(wait);
                _clock.Advance(wait);
                _closesAfter -= wait;
                if (_pending != null && _closesAfter <= TimeSpan.Zero)
                {
                    _pending();
                    _pending = null;
                }

                return Task.CompletedTask;
            }
        };
    }

    /// <summary>
    /// The application acts on a press of <paramref name="virtualKey"/> by bringing <paramref name="next"/> to the front
    /// (the window that received the key closed), <paramref name="after"/> SendInput took the key: at once with zero.
    /// Several keys can each have their window.
    /// </summary>
    private void OnKey(ushort virtualKey, nint next, TimeSpan after = default)
    {
        var others = _input.BeforeSend;
        _input.BeforeSend = batch =>
        {
            others?.Invoke(batch);
            if (_inFront == next || !batch.Any(e => e.Code == virtualKey && (e.Flags & KeyUp) == 0))
            {
                return;
            }

            if (after == TimeSpan.Zero)
            {
                _inFront = next;
            }
            else
            {
                _closesAfter = after;
                _pending = () => _inFront = next;
            }
        };
    }

    private IEnumerable<ushort> KeysPressed() => _input.Events.Where(e => (e.Flags & KeyUp) == 0).Select(e => e.Code);

    private void VerifyNothingIsDown()
    {
        _session.ServerHeld.Should().BeEmpty();
        foreach (var key in new ushort[] { VkControl, VkLControl, VkShift, 0xA0, VkEscape, VkReturn, (ushort)'A', (ushort)'T' })
        {
            _input.IsKeyDown(key).Should().BeFalse($"key 0x{key:X2} must not stay down");
        }
    }

    private static InputTarget To(nint window) => InputTarget.Window(window);

    /// <summary>True when the result carries the warning of a dialog of the application that kept the front (M7.11).</summary>
    private static bool SaysItWentToTheDialogInFront(SendKeysResult result) =>
        result.Warnings?.Any(w => w.StartsWith(KeyWarnings.SentToDialogInFront + ":", StringComparison.Ordinal)) == true;

    #region press_keys: the dialog that gets the keys closes

    [Theory]
    [InlineData(0)]
    [InlineData(40)]
    public async Task PressKeys_EscThenAKey_TheDialogOfTheApplicationClosesOnEsc_StopsBeforeTheNextKey(int closesAfterMs)
    {
        // Arrange - Find and Replace is in front of the named document; Esc closes it, at once or a little later
        _inFront = FindBox;
        OnKey(VkEscape, Document, TimeSpan.FromMilliseconds(closesAfterMs));

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("esc a"), 1, 0, 0, To(Document));

        // Assert - "a" is not sent into the document; the result says how far the call got and where the rest would go
        KeysPressed().Should().Equal(VkEscape);
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(InputErrorCode.TargetLostFocus);
        result.KeysSent.Should().Be(1);
        result.ReceivingWindow!.Handle.Should().Be(FindBox, "the window that got the key that was sent");
        result.ForegroundAfter!.Handle.Should().Be(Document, "the window the rest would have gone to");
        SaysItWentToTheDialogInFront(result).Should().BeTrue();
        result.Error.Should().StartWith("Sending stopped after 1 of 2 keys, which went to 'Find and Replace'")
            .And.Contain("'Report - Word'").And.Contain("is in front now")
            .And.Contain("Nothing more was sent.").And.Contain("in a new call").And.Contain("windowHandle");
        _delays.Sum(d => d.TotalMilliseconds).Should().Be(closesAfterMs, "the wait ends as soon as the dialog is gone");
        VerifyNothingIsDown();
    }

    [Fact]
    public async Task PressKeys_EscThenAKey_TheDialogStaysOpen_SendsEveryKey_AfterTheBoundedWait()
    {
        // Arrange - this dialog does not close on Esc
        _inFront = FindBox;

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("esc a"), 1, 0, 0, To(Document));

        // Assert - as before the fix, but for the one wait after Esc
        result.Success.Should().BeTrue(result.Error);
        result.KeysSent.Should().Be(2);
        KeysPressed().Should().Equal(VkEscape, (ushort)'A');
        result.ReceivingWindow!.Handle.Should().Be(FindBox);
        SaysItWentToTheDialogInFront(result).Should().BeTrue();
        TimeSpan.FromMilliseconds(_delays.Sum(d => d.TotalMilliseconds)).Should().Be(InputSimulationService.ReceiverCloseWait);
        _delays.Should().OnlyContain(d => d == InputSimulationService.ReceiverClosePoll);
    }

    [Fact]
    public async Task PressKeys_EscAsTheLastKey_DoesNotWait()
    {
        // Arrange - nothing follows the key that closes the dialog, so there is nothing to protect
        _inFront = FindBox;
        OnKey(VkEscape, Document, TimeSpan.FromMilliseconds(40));

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("a esc"), 1, 0, 0, To(Document));

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.KeysSent.Should().Be(2);
        _delays.Should().BeEmpty();
    }

    [Fact]
    public async Task PressKeys_ADialogTheTargetOwns_ClosesOnEsc_StopsBeforeTheNextKey_ThoughTheTargetComesToTheFront()
    {
        // Arrange - without the rule for a dialog of the application: the document's own dialog is in front and gets the keys
        _inFront = GoTo;
        OnKey(VkEscape, Document, TimeSpan.FromMilliseconds(20));

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("esc a"), 1, 0, 0, To(Document));

        // Assert - the result names one receiving window, so "a" does not go on into the document
        KeysPressed().Should().Equal(VkEscape);
        result.ErrorCode.Should().Be(InputErrorCode.TargetLostFocus);
        result.KeysSent.Should().Be(1);
        result.ReceivingWindow!.Handle.Should().Be(GoTo);
        result.ForegroundAfter!.Handle.Should().Be(Document);
        SaysItWentToTheDialogInFront(result).Should().BeFalse("that warning is about a dialog the target does not own");
    }

    [Fact]
    public async Task PressKeys_TheNamedTargetIsADialog_ThatClosesOnEnter_StopsBeforeTheNextKey()
    {
        // Arrange - the call names the dialog itself
        _inFront = GoTo;
        OnKey(VkReturn, Document, TimeSpan.FromMilliseconds(20));

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("enter a"), 1, 0, 0, To(GoTo));

        // Assert
        KeysPressed().Should().Equal(VkReturn);
        result.ErrorCode.Should().Be(InputErrorCode.TargetLostFocus);
        result.KeysSent.Should().Be(1);
        result.ReceivingWindow!.Handle.Should().Be(GoTo);
        result.ForegroundAfter!.Handle.Should().Be(Document);
    }

    [Fact]
    public async Task PressKeys_NoTarget_TheDialogInFrontClosesOnEsc_StopsBeforeTheNextKey()
    {
        // Arrange - no window named: the keys go to the window in front, a dialog
        _inFront = FindBox;
        OnKey(VkEscape, Document, TimeSpan.FromMilliseconds(20));

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("esc a"), 1, 0, 0, InputTarget.None);

        // Assert
        KeysPressed().Should().Equal(VkEscape);
        result.ErrorCode.Should().Be(InputErrorCode.TargetLostFocus);
        result.KeysSent.Should().Be(1);
        result.ReceivingWindow!.Handle.Should().Be(FindBox);
    }

    [Fact]
    public async Task PressKeys_AChordThatClosesTheDialog_LeavesNoModifierDown()
    {
        // Arrange - Ctrl+Enter sends the message and closes the window
        _inFront = FindBox;
        OnKey(VkReturn, Document, TimeSpan.FromMilliseconds(20));

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("ctrl+enter ctrl+shift+t"), 1, 0, 0, To(Document));

        // Assert
        result.ErrorCode.Should().Be(InputErrorCode.TargetLostFocus);
        result.KeysSent.Should().Be(1);
        KeysPressed().Should().NotContain((ushort)'T');
        VerifyNothingIsDown();
    }

    [Fact]
    public async Task PressKeys_ShiftEnter_ALineBreakInADialog_DoesNotWait()
    {
        // Arrange
        _inFront = FindBox;

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("shift+enter a"), 1, 0, 0, To(Document));

        // Assert
        result.Success.Should().BeTrue(result.Error);
        _delays.Should().BeEmpty();
    }

    [Fact]
    public async Task PressKeys_ManyEntersInADialogThatStaysOpen_WaitNoLongerThanTheBudgetInAll()
    {
        // Arrange - Enter is "Find next": the dialog stays
        _inFront = FindBox;

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("enter*60"), 1, 0, 0, To(Document));

        // Assert - the input gate is held meanwhile, so the waits have an end
        result.Success.Should().BeTrue(result.Error);
        result.KeysSent.Should().Be(60);
        TimeSpan.FromMilliseconds(_delays.Sum(d => d.TotalMilliseconds)).Should().Be(InputSimulationService.ReceiverCloseWaitBudget);
    }

    [Fact]
    public async Task PressKeys_WithDelayBetweenMs_TheDelayCountsAsPartOfTheWait()
    {
        // Arrange - the call already waits 100 ms after every press
        _inFront = FindBox;

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("esc a"), 1, 0, 100, To(Document));

        // Assert - 50 ms in polls, then the call's own 100 ms
        result.Success.Should().BeTrue(result.Error);
        TimeSpan.FromMilliseconds(_delays.Sum(d => d.TotalMilliseconds)).Should().Be(InputSimulationService.ReceiverCloseWait);
        _delays[^1].Should().Be(TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public async Task PressKeys_WithDelayBetweenMs_TheDialogClosesDuringTheDelay_StopsBeforeTheNextKey()
    {
        // Arrange - a delay longer than the wait: the check after it sees the change
        _inFront = FindBox;
        OnKey(VkEscape, Document, TimeSpan.FromMilliseconds(180));

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("esc a"), 1, 0, 200, To(Document));

        // Assert
        KeysPressed().Should().Equal(VkEscape);
        result.ErrorCode.Should().Be(InputErrorCode.TargetLostFocus);
        _delays.Should().Equal(TimeSpan.FromMilliseconds(200));
    }

    #endregion

    #region press_keys: the named target stays in front, or another application comes to the front

    [Fact]
    public async Task PressKeys_IntoTheNamedTarget_NothingChanges_SendsEveryKeyWithoutAnyWait()
    {
        // Arrange - an ordinary window that nothing owns: Enter and Esc get no wait there
        _inFront = Calculator;

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("tab*3 enter esc a"), 1, 0, 0, To(Document));

        // Assert - the result is what it was before the fix
        result.Success.Should().BeTrue(result.Error);
        result.KeysSent.Should().Be(6);
        result.ErrorCode.Should().Be(InputErrorCode.None);
        result.Error.Should().BeNull();
        result.ReceivingWindow!.Handle.Should().Be(Document);
        result.ForegroundAfter!.Handle.Should().Be(Document);
        SaysItWentToTheDialogInFront(result).Should().BeFalse();
        result.Warnings.Should().BeNullOrEmpty();
        _delays.Should().BeEmpty("no key waits when the receiving window is not an owned window");
        _clock.GetTimestamp().Should().Be(0);
    }

    [Fact]
    public async Task PressKeys_WithoutWaits_EveryPressIsABatchOfItsOwn_CheckedBeforeIt()
    {
        // Arrange
        _inFront = Document;

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("ctrl+a tab*2"), 1, 0, 0, To(Document));

        // Assert - a chord is never split
        result.Success.Should().BeTrue(result.Error);
        _input.Batches.Select(b => b.Count).Should().Equal(4, 2, 2);
    }

    [Fact]
    public async Task PressKeys_AnotherApplicationComesToTheFrontMidSequence_StopsBeforeTheNextKey()
    {
        // Arrange - Calculator takes the foreground while "b" is sent
        _inFront = Document;
        OnKey('B', Calculator);

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("a b c"), 1, 0, 0, To(Document));

        // Assert - "c" does not go to Calculator
        KeysPressed().Should().Equal((ushort)'A', (ushort)'B');
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(InputErrorCode.TargetLostFocus);
        result.KeysSent.Should().Be(2);
        result.ReceivingWindow!.Handle.Should().Be(Document);
        result.ForegroundAfter!.Handle.Should().Be(Calculator);
        result.Error.Should().StartWith("Sending stopped after 2 of 3 keys, which went to 'Report - Word'").And.Contain("'Calculator'");
        _delays.Should().BeEmpty();
        VerifyNothingIsDown();
    }

    [Fact]
    public async Task PressKeys_TheTargetOpensADialogMidSequence_GoesOnIntoIt_AsBefore()
    {
        // Arrange - Ctrl+G opens the document's Go To box, and the digits are for it
        _inFront = Document;
        OnKey('G', GoTo);

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("ctrl+g 4 2"), 1, 0, 0, To(Document));

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.KeysSent.Should().Be(3);
        result.ReceivingWindow!.Handle.Should().Be(GoTo);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task PressKeys_TheTargetOpensADialog_ThatEnterClosesAgain_GoesOnInTheTarget(int closesAfterMs)
    {
        // Arrange - Ctrl+G opens the document's Go To box, which the check before "4" sees; Enter closes it again
        _inFront = Document;
        OnKey('G', GoTo);
        OnKey(VkReturn, Document, TimeSpan.FromMilliseconds(closesAfterMs));

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("ctrl+g 4 2 enter x"), 1, 0, 0, To(Document));

        // Assert - back in the window that got the first key is not another window: "x" is sent
        result.Success.Should().BeTrue(result.Error);
        result.ErrorCode.Should().Be(InputErrorCode.None);
        result.KeysSent.Should().Be(5);
        KeysPressed().Where(key => key is not (VkControl or VkLControl))
            .Should().Equal((ushort)'G', (ushort)'4', (ushort)'2', VkReturn, (ushort)'X');
        result.ReceivingWindow!.Handle.Should().Be(Document, "the window the last key went to");
        result.ForegroundAfter!.Handle.Should().Be(Document);
        _delays.Sum(d => d.TotalMilliseconds).Should().Be(closesAfterMs, "after Enter the call waits for Go To, the window that got it");
        VerifyNothingIsDown();
    }

    [Fact]
    public async Task PressKeys_TheTargetOpensADialogThatNoCheckSees_EndsAsWhenAChecksSawIt()
    {
        // Arrange - the same keys, but Go To opened and closed between two checks: the document is in front at each
        _inFront = Document;

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("ctrl+g 4 2 enter x"), 1, 0, 0, To(Document));

        // Assert - the same result as in the test above
        result.Success.Should().BeTrue(result.Error);
        result.ErrorCode.Should().Be(InputErrorCode.None);
        result.KeysSent.Should().Be(5);
        KeysPressed().Where(key => key is not (VkControl or VkLControl))
            .Should().Equal((ushort)'G', (ushort)'4', (ushort)'2', VkReturn, (ushort)'X');
        result.ReceivingWindow!.Handle.Should().Be(Document);
        result.ForegroundAfter!.Handle.Should().Be(Document);
        _delays.Should().BeEmpty();
    }

    [Fact]
    public async Task PressKeys_TheDialogTheTargetOpenedIsSeenOnlyAfterEnter_GoesOnIntoIt()
    {
        // Arrange - a slow application: Go To comes to the front only while Enter is sent
        _inFront = Document;
        OnKey(VkReturn, GoTo);

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("ctrl+g 4 2 enter x"), 1, 0, 0, To(Document));

        // Assert - a window the first receiver owns
        result.Success.Should().BeTrue(result.Error);
        result.KeysSent.Should().Be(5);
        result.ReceivingWindow!.Handle.Should().Be(GoTo);
    }

    [Fact]
    public async Task PressKeys_AnotherApplicationComesToTheFrontOverTheDialogTheTargetOpened_TheErrorNamesTheFirstReceiver()
    {
        // Arrange - Ctrl+G opened Go To, then Calculator took the foreground while "4" was sent
        _inFront = Document;
        OnKey('G', GoTo);
        OnKey('4', Calculator);

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("ctrl+g 4 2"), 1, 0, 0, To(Document));

        // Assert - receivingWindow is the window the last key went to; the rule is about the window the call started in
        result.ErrorCode.Should().Be(InputErrorCode.TargetLostFocus);
        result.KeysSent.Should().Be(2);
        result.ReceivingWindow!.Handle.Should().Be(GoTo);
        result.ForegroundAfter!.Handle.Should().Be(Calculator);
        result.Error.Should().Be(
            "Sending stopped after 2 of 3 keys, which went to 'Go To' (winword). The foreground window changed: 'Calculator' " +
            $"(CalculatorApp, handle {Calculator}) is in front now, not 'Report - Word' (winword, handle {Document}) or a window " +
            "it owns. Nothing more was sent. Check which window you mean, then send what is left in a new call with its " +
            "windowHandle.");
    }

    [Fact]
    public async Task PressKeys_TheDialogTheTargetOpenedClosesOnEsc_AndTheKeysWentToItFirst_StillStops()
    {
        // Arrange - Go To was in front when the call started, so it is the first receiver: the document behind it is not
        _inFront = GoTo;
        OnKey(VkEscape, Document);

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("4 2 esc x"), 1, 0, 0, To(Document));

        // Assert
        result.ErrorCode.Should().Be(InputErrorCode.TargetLostFocus);
        result.KeysSent.Should().Be(3);
        KeysPressed().Should().NotContain((ushort)'X');
        result.Error.Should().Contain("is in front now, not 'Go To'");
    }

    #endregion

    #region A modifier read right after a chord

    // Every press is a batch of its own (roadmap M7.14), so the modifier keys are read between two presses, right after the
    // chord before: the key-up of its own modifier may not show in the key state yet.

    [Fact]
    public async Task PressKeys_TheModifierOfTheChordBeforeStillReadsAsDown_IsReadAgain_AndTheCallGoesOn()
    {
        // Arrange - Ctrl reads as down for a moment after Ctrl+A, then the key state follows
        _inFront = Document;
        _input.AfterSend = _ =>
        {
            if (_input.Batches.Count == 1)
            {
                _input.Press(VkLControl);
                _closesAfter = InputSimulationService.ModifierSettlePoll;
                _pending = () => _input.Lift(VkLControl);
            }
        };

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("ctrl+a ctrl+b"), 1, 0, 0, To(Document));

        // Assert - one more read, 10 ms later
        result.Success.Should().BeTrue(result.Error);
        result.ErrorCode.Should().Be(InputErrorCode.None);
        result.KeysSent.Should().Be(2);
        result.HeldModifiers.Should().BeNullOrEmpty();
        KeysPressed().Should().Contain((ushort)'B');
        _delays.Should().Equal(InputSimulationService.ModifierSettlePoll);
        VerifyNothingIsDown();
    }

    [Fact]
    public async Task PressKeys_TheUserHoldsAModifierAfterTheFirstPress_IsModifiersHeld_AfterTheBoundedReads()
    {
        // Arrange - the user's own Ctrl: it stays down
        _inFront = Document;
        _input.AfterSend = _ => _input.Press(VkLControl);

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("ctrl+a ctrl+b"), 1, 0, 0, To(Document));

        // Assert - refused as before, with the keys sent so far
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(InputErrorCode.ModifiersHeld);
        result.KeysSent.Should().Be(1);
        result.HeldModifiers.Should().ContainSingle();
        result.Error.Should().StartWith("Sending stopped after 1 of 2 keys, which went to 'Report - Word'");
        KeysPressed().Should().NotContain((ushort)'B');
        _input.Batches.Should().HaveCount(1);
        TimeSpan.FromMilliseconds(_delays.Sum(d => d.TotalMilliseconds)).Should().Be(InputSimulationService.ModifierSettleWait);
        _delays.Should().OnlyContain(d => d == InputSimulationService.ModifierSettlePoll);
        _session.ServerHeld.Should().BeEmpty();
    }

    [Fact]
    public async Task PressKeys_ChordsOneAfterTheOther_NoModifierReadsAsDown_WaitsForNothing()
    {
        // Arrange
        _inFront = Document;

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("ctrl+a ctrl+b ctrl+shift+t"), 1, 0, 0, To(Document));

        // Assert - the usual case costs nothing
        result.Success.Should().BeTrue(result.Error);
        result.KeysSent.Should().Be(3);
        _delays.Should().BeEmpty();
        _clock.GetTimestamp().Should().Be(0);
    }

    [Fact]
    public async Task PressKeys_AModifierHeldBeforeTheFirstPress_IsRefusedAtOnce_WithoutTheReads()
    {
        // Arrange - before the first batch nothing of the call's own can be down
        _inFront = Document;
        _input.Press(VkLControl);

        // Act
        var result = await CreateSut().PressKeysAsync(KeyList.Of("ctrl+a ctrl+b"), 1, 0, 0, To(Document));

        // Assert
        result.ErrorCode.Should().Be(InputErrorCode.ModifiersHeld);
        result.Error.Should().NotStartWith("Sending stopped");
        _input.Batches.Should().BeEmpty();
        _delays.Should().BeEmpty();
    }

    [Fact]
    public async Task SendKeys_TheModifierOfTheChordBeforeStillReadsAsDown_IsReadAgain_AndTheCallGoesOn()
    {
        // Arrange - send_keys has a batch boundary after a key that can close a dialog: Ctrl+Enter in Find and Replace
        _inFront = FindBox;
        _input.AfterSend = _ =>
        {
            if (_input.Batches.Count == 1)
            {
                _input.Press(VkLControl);
                _closesAfter = InputSimulationService.ModifierSettlePoll;
                _pending = () => _input.Lift(VkLControl);
            }
        };

        // Act
        var result = await CreateSut().SendKeysAsync("^{ENTER}a", To(Document), false, 0, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.KeysSent.Should().Be(2);
        KeysPressed().Should().Contain((ushort)'A');
    }

    #endregion

    #region send_keys and type_text

    [Fact]
    public async Task SendKeys_EscThenAKey_TheDialogClosesOnEsc_StopsBeforeTheNextKey()
    {
        // Arrange
        _inFront = FindBox;
        OnKey(VkEscape, Document, TimeSpan.FromMilliseconds(30));

        // Act
        var result = await CreateSut().SendKeysAsync("x{ESC}ab", To(Document), false, 0, CancellationToken.None);

        // Assert - the batch ends with the key that closes the dialog
        KeysPressed().Should().Equal((ushort)'X', VkEscape);
        result.ErrorCode.Should().Be(InputErrorCode.TargetLostFocus);
        result.KeysSent.Should().Be(2);
        result.ReceivingWindow!.Handle.Should().Be(FindBox);
        result.ForegroundAfter!.Handle.Should().Be(Document);
        result.Error.Should().StartWith("Sending stopped after 2 of 4 keys");
        VerifyNothingIsDown();
    }

    [Fact]
    public async Task SendKeys_AModifierHeldAcrossTheKeyThatClosesTheDialog_IsReleasedWhenTheCallStops()
    {
        // Arrange - Ctrl stays down over Enter and the key after it
        _inFront = FindBox;
        OnKey(VkReturn, Document, TimeSpan.FromMilliseconds(30));

        // Act
        var result = await CreateSut().SendKeysAsync("{CTRL down}{ENTER}t{CTRL up}", To(Document), false, 0, CancellationToken.None);

        // Assert
        result.ErrorCode.Should().Be(InputErrorCode.TargetLostFocus);
        KeysPressed().Should().NotContain((ushort)'T');
        _input.Events.Should().Contain(e => (e.Code == VkControl || e.Code == VkLControl) && (e.Flags & KeyUp) != 0);
        VerifyNothingIsDown();
    }

    [Fact]
    public async Task SendKeys_IntoTheNamedTarget_NothingChanges_SendsEveryKeyWithoutAnyWait()
    {
        // Arrange
        _inFront = Document;

        // Act
        var result = await CreateSut().SendKeysAsync("ab{ENTER}cd{ESC}e", To(Document), false, 0, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.KeysSent.Should().Be(7);
        _delays.Should().BeEmpty();
    }

    [Fact]
    public async Task TypeText_ALineBreakPressedAsEnter_ClosesTheDialog_StopsBeforeTheRestOfTheText()
    {
        // Arrange
        _inFront = FindBox;
        OnKey(VkReturn, Document, TimeSpan.FromMilliseconds(30));

        // Act
        var result = await CreateSut().TypeTextAsync("a\nbc", 0, To(Document), false, TextControlChars.Keys, TextInputMethod.Unicode,
            CancellationToken.None);

        // Assert - "bc" is not typed into the document
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(InputErrorCode.TargetLostFocus);
        result.CharactersTyped.Should().Be(2);
        result.ReceivingWindow!.Handle.Should().Be(FindBox);
        result.ForegroundAfter!.Handle.Should().Be(Document);
        _input.Events.Count(e => (e.Flags & KeyUp) == 0).Should().Be(2);
    }

    [Fact]
    public async Task TypeText_IntoTheNamedTarget_LineBreaksPressedAsEnter_TypesEverythingWithoutAnyWait()
    {
        // Arrange
        _inFront = Document;

        // Act
        var result = await CreateSut().TypeTextAsync("a\nb\nc", 0, To(Document), false, TextControlChars.Keys, TextInputMethod.Unicode,
            CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue(result.Error);
        result.CharactersTyped.Should().Be(5);
        _delays.Should().BeEmpty();
    }

    #endregion
}
