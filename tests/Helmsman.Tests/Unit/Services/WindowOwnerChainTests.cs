namespace Helmsman.Tests.Unit.Services;

/// <summary>
/// Unit tests for <see cref="WindowOwnerChain"/>, the one owner rule that the close guard, the host guard
/// (and so WindowInfo.IsAgentHost) and the input guard share. GA_ROOTOWNER walks the chain GetParent
/// returns, which follows the owner only for WS_POPUP windows, so an owned overlapped window (a WPF or
/// WinForms dialog) is linked to its owner only through GW_OWNER. The window wrapper is a mock.
/// </summary>
public class WindowOwnerChainTests
{
    private const uint GwOwner = 4;

    private static readonly nint Main = 0x100;
    private static readonly nint Win32Dialog = 0x110;   // WS_POPUP, owned by Main: GA_ROOTOWNER is Main
    private static readonly nint WpfDialog = 0x120;     // overlapped, owned by Main: GA_ROOTOWNER is itself
    private static readonly nint DialogOfDialog = 0x130; // overlapped, owned by WpfDialog
    private static readonly nint Child = 0x140;         // a child control of WpfDialog
    private static readonly nint Unrelated = 0x200;

    private readonly Mock<INativeWindowWrapper> _windows = new();

    public WindowOwnerChainTests()
    {
        Window(Main);
        Window(Win32Dialog, owner: Main, rootOwner: Main);
        Window(WpfDialog, owner: Main);
        Window(DialogOfDialog, owner: WpfDialog);
        Window(Unrelated);
        _windows.Setup(w => w.GetAncestor(Child, WindowAncestor.Root)).Returns(WpfDialog);
        _windows.Setup(w => w.GetAncestor(Child, WindowAncestor.RootOwner)).Returns(WpfDialog);
    }

    private void Window(nint handle, nint owner = 0, nint rootOwner = 0)
    {
        _windows.Setup(w => w.GetAncestor(handle, WindowAncestor.Root)).Returns(handle);
        _windows.Setup(w => w.GetAncestor(handle, WindowAncestor.RootOwner)).Returns(rootOwner == 0 ? handle : rootOwner);
        _windows.Setup(w => w.GetWindow(handle, GwOwner)).Returns(owner);
    }

    [Fact]
    public void SelfAndOwners_UnownedWindow_IsJustTheWindow()
    {
        WindowOwnerChain.SelfAndOwners(_windows.Object, Main).Should().Equal(Main);
    }

    [Fact]
    public void SelfAndOwners_Win32Dialog_ReachesItsOwner()
    {
        WindowOwnerChain.SelfAndOwners(_windows.Object, Win32Dialog).Should().Equal(Win32Dialog, Main);
    }

    [Fact]
    public void SelfAndOwners_OwnedOverlappedWindow_ReachesItsOwnerThroughGwOwner()
    {
        // GA_ROOTOWNER of the WPF dialog is the dialog itself; only GW_OWNER links it to Main
        WindowOwnerChain.SelfAndOwners(_windows.Object, WpfDialog).Should().Equal(WpfDialog, Main);
        WindowOwnerChain.SelfAndOwners(_windows.Object, DialogOfDialog).Should().Equal(DialogOfDialog, WpfDialog, Main);
    }

    [Fact]
    public void SelfAndOwners_ChildWindow_StartsAtTheChildThenItsTopLevelWindowAndItsOwners()
    {
        WindowOwnerChain.SelfAndOwners(_windows.Object, Child).Should().Equal(Child, WpfDialog, Main);
    }

    [Fact]
    public void SelfAndOwners_RootOwnerKnownButNoGwOwner_StillIncludesTheRootOwner()
    {
        // Some mocks and some windows answer GA_ROOTOWNER only; the chain continues from there
        var popup = new nint(0x150);
        _windows.Setup(w => w.GetAncestor(popup, WindowAncestor.Root)).Returns(popup);
        _windows.Setup(w => w.GetAncestor(popup, WindowAncestor.RootOwner)).Returns(WpfDialog);

        WindowOwnerChain.SelfAndOwners(_windows.Object, popup).Should().Equal(popup, WpfDialog, Main);
    }

    [Fact]
    public void SelfAndOwners_ZeroHandle_IsEmpty()
    {
        WindowOwnerChain.SelfAndOwners(_windows.Object, nint.Zero).Should().BeEmpty();
    }

    [Fact]
    public void SelfAndOwners_OwnerCycle_StopsWithoutRepeating()
    {
        // A corrupt chain must not loop
        var a = new nint(0x300);
        var b = new nint(0x310);
        Window(a, owner: b);
        Window(b, owner: a);

        WindowOwnerChain.SelfAndOwners(_windows.Object, a).Should().Equal(a, b);
    }

    [Fact]
    public void SelfAndOwners_EndlessChain_StopsAtTheLimit()
    {
        var first = new nint(0x10000);
        for (var i = 0; i < WindowOwnerChain.MaxOwners + 10; i++)
        {
            Window(first + i, owner: first + i + 1);
        }

        WindowOwnerChain.SelfAndOwners(_windows.Object, first).Should().HaveCount(WindowOwnerChain.MaxOwners + 1);
    }

    [Fact]
    public void IsOwnedBy_WindowItselfAndEveryOwner_IsTrue()
    {
        WindowOwnerChain.IsOwnedBy(_windows.Object, DialogOfDialog, DialogOfDialog).Should().BeTrue();
        WindowOwnerChain.IsOwnedBy(_windows.Object, DialogOfDialog, WpfDialog).Should().BeTrue();
        WindowOwnerChain.IsOwnedBy(_windows.Object, DialogOfDialog, Main).Should().BeTrue();
    }

    [Fact]
    public void IsOwnedBy_OwnedWindowsAndUnrelatedWindows_AreNotOwners()
    {
        // The walk goes up only: an owner is never owned by its dialog, and siblings are unrelated
        WindowOwnerChain.IsOwnedBy(_windows.Object, Main, WpfDialog).Should().BeFalse();
        WindowOwnerChain.IsOwnedBy(_windows.Object, Win32Dialog, WpfDialog).Should().BeFalse();
        WindowOwnerChain.IsOwnedBy(_windows.Object, Unrelated, Main).Should().BeFalse();
        WindowOwnerChain.IsOwnedBy(_windows.Object, Main, nint.Zero).Should().BeFalse();
    }

    [Fact]
    public void TopOwner_IsTheLastWindowOfTheChain()
    {
        WindowOwnerChain.TopOwner(_windows.Object, DialogOfDialog).Should().Be(Main);
        WindowOwnerChain.TopOwner(_windows.Object, Child).Should().Be(Main);
        WindowOwnerChain.TopOwner(_windows.Object, Unrelated).Should().Be(Unrelated);
    }

    private static readonly nint Hidden = 0x300;            // a hidden window of Main's process that owns its dialogs
    private static readonly nint AppDialog = 0x310;         // owned by Hidden: Word's Find and Replace
    private static readonly nint AppDialogOfDialog = 0x320; // owned by AppDialog

    /// <summary>
    /// One application on one UI thread: Main and its dialogs, a second main window (Unrelated), and a hidden window that
    /// owns the application's own dialogs.
    /// </summary>
    private void Application()
    {
        Window(Hidden);
        Window(AppDialog, owner: Hidden);
        Window(AppDialogOfDialog, owner: AppDialog);
        foreach (var window in new[] { Main, Win32Dialog, WpfDialog, DialogOfDialog, Child, Unrelated, Hidden, AppDialog, AppDialogOfDialog })
        {
            _windows.Setup(w => w.GetWindowThreadProcessId(window)).Returns(10u);
            _windows.Setup(w => w.GetWindowThreadId(window)).Returns(11u);
            _windows.Setup(w => w.IsWindowVisible(window)).Returns(window != Hidden);
        }
    }

    [Fact]
    public void IsApplicationDialogOf_DialogWhoseChainEndsAtAHiddenWindowOfTheProcess_IsTrue()
    {
        Application();

        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialog, Main).Should().BeTrue();
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialogOfDialog, Main).Should().BeTrue("a dialog of that dialog is one too");
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialog, Unrelated).Should().BeTrue("it is over every window of the application");
    }

    [Fact]
    public void IsApplicationDialogOf_WindowTheTargetOwns_OrThatNothingOwns_IsFalse()
    {
        Application();

        // IsOwnedBy is the rule for the target's own dialogs
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, WpfDialog, Main).Should().BeFalse();
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, DialogOfDialog, Main).Should().BeFalse();
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, Unrelated, Main).Should().BeFalse("another main window is no dialog");
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, Hidden, Main).Should().BeFalse();
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, Main, Main).Should().BeFalse();
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, nint.Zero, Main).Should().BeFalse();
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialog, nint.Zero).Should().BeFalse();
    }

    [Fact]
    public void IsApplicationDialogOf_DialogOfAnotherVisibleWindow_IsFalse()
    {
        // WpfDialog belongs to Main, a visible window: for Unrelated it is another document's dialog
        Application();

        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, WpfDialog, Unrelated).Should().BeFalse();
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, DialogOfDialog, Unrelated).Should().BeFalse();
    }

    [Fact]
    public void IsApplicationDialogOf_AnotherThreadOrProcess_IsFalse()
    {
        // Arrange & Act & Assert - the dialog on another UI thread of the process
        Application();
        _windows.Setup(w => w.GetWindowThreadId(AppDialog)).Returns(12u);
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialog, Main).Should().BeFalse();

        // The hidden owner in another process: the chain leaves the target's process
        Application();
        _windows.Setup(w => w.GetWindowThreadProcessId(Hidden)).Returns(20u);
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialog, Main).Should().BeFalse();

        // A target whose thread cannot be read
        Application();
        _windows.Setup(w => w.GetWindowThreadId(It.IsAny<nint>())).Returns(0u);
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialog, Main).Should().BeFalse();
    }

    [Fact]
    public void IsApplicationDialogOf_ChildControl_IsFalse()
    {
        // A control has no owner; one that reports one still is not a top-level window
        Application();
        _windows.Setup(w => w.GetWindow(Child, GwOwner)).Returns(Hidden);

        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, Child, Main).Should().BeFalse();
    }

    [Fact]
    public void IsApplicationDialogOf_TargetThatHasAnOwnerItself_IsFalse()
    {
        // Secondary windows of an application under one hidden owner are windows among equals: none is the other's
        // application window, so a call that names one is not answered by the sibling in front
        Application();
        nint sibling = 0x330;
        Window(sibling, owner: Hidden);
        _windows.Setup(w => w.GetWindowThreadProcessId(sibling)).Returns(10u);
        _windows.Setup(w => w.GetWindowThreadId(sibling)).Returns(11u);
        _windows.Setup(w => w.IsWindowVisible(sibling)).Returns(true);

        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialog, sibling).Should().BeFalse();
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, sibling, AppDialog).Should().BeFalse();
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialog, WpfDialog).Should().BeFalse("a dialog of Main is owned too");
    }

    [Theory]
    [InlineData("hidden")]
    [InlineData("minimized")]
    [InlineData("cloaked")]
    public void IsApplicationDialogOf_TargetOrDialogNotOnScreen_IsFalse(string state)
    {
        foreach (var window in new[] { Main, AppDialog })
        {
            // Arrange
            Application();
            _windows.Setup(w => w.IsIconic(It.IsAny<nint>())).Returns(false);
            _windows.Setup(w => w.IsCloaked(It.IsAny<nint>())).Returns(false);
            switch (state)
            {
                case "hidden":
                    _windows.Setup(w => w.IsWindowVisible(window)).Returns(false);
                    break;
                case "minimized":
                    _windows.Setup(w => w.IsIconic(window)).Returns(true);
                    break;
                default:
                    _windows.Setup(w => w.IsCloaked(window)).Returns(true);
                    break;
            }

            // Act & Assert
            WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialog, Main).Should()
                .BeFalse($"{(window == Main ? "the target" : "the dialog")} is {state}");
        }
    }

    [Theory]
    [InlineData(WindowOwnerChain.MaxOwners, true)]      // the whole chain was walked: it ends at a hidden window nothing owns
    [InlineData(WindowOwnerChain.MaxOwners + 1, false)] // the walk stopped at an owner that has an owner: its top is unknown
    [InlineData(WindowOwnerChain.MaxOwners + 5, false)]
    public void IsApplicationDialogOf_OwnerWalkCutAtTheLimit_IsFalse(int owners, bool expected)
    {
        // Arrange - a dialog under a chain of hidden owners
        Application();
        nint first = 0x1000;
        Window(AppDialog, owner: first);
        for (var i = 0; i < owners; i++)
        {
            var owner = first + i;
            Window(owner, owner: i + 1 < owners ? owner + 1 : 0);
            _windows.Setup(w => w.GetWindowThreadProcessId(owner)).Returns(10u);
            _windows.Setup(w => w.IsWindowVisible(owner)).Returns(false);
        }

        // Act & Assert
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialog, Main).Should().Be(expected);
    }

    [Fact]
    public void IsApplicationDialogOf_OwnersThatFormALoop_IsFalse()
    {
        // Arrange - two hidden windows that own each other: the chain has no top
        Application();
        nint other = 0x340;
        Window(Hidden, owner: other);
        Window(other, owner: Hidden);
        _windows.Setup(w => w.GetWindowThreadProcessId(other)).Returns(10u);
        _windows.Setup(w => w.IsWindowVisible(other)).Returns(false);

        // Act & Assert
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialog, Main).Should().BeFalse();

        // Not either when GA_ROOTOWNER names a hidden window nothing owns: the dialog's own owners still have no top
        nint named = 0x350;
        Window(named);
        _windows.Setup(w => w.GetAncestor(AppDialog, WindowAncestor.RootOwner)).Returns(named);
        _windows.Setup(w => w.GetWindowThreadProcessId(named)).Returns(10u);
        _windows.Setup(w => w.IsWindowVisible(named)).Returns(false);
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialog, Main).Should().BeFalse();
    }

    [Fact]
    public void IsApplicationDialogOf_ChainThatAlsoReachesAVisibleWindowNothingOwns_IsFalse()
    {
        // Arrange - the owners end at the hidden window, and GA_ROOTOWNER names a visible window of the application too
        Application();
        _windows.Setup(w => w.GetAncestor(AppDialog, WindowAncestor.RootOwner)).Returns(Unrelated);

        // Act & Assert - a dialog that may belong to a window on screen is not the application's own
        WindowOwnerChain.IsApplicationDialogOf(_windows.Object, AppDialog, Main).Should().BeFalse();
    }

    [Fact]
    public void Walk_OnlyReadsWindows()
    {
        // Arrange - a strict mock throws on anything but the reads set up here
        var strict = new Mock<INativeWindowWrapper>(MockBehavior.Strict);
        strict.Setup(w => w.GetAncestor(It.IsAny<nint>(), It.IsAny<WindowAncestor>())).Returns<nint, WindowAncestor>((h, _) => h);
        strict.Setup(w => w.GetWindow(It.IsAny<nint>(), GwOwner)).Returns(nint.Zero);

        // Act & Assert
        WindowOwnerChain.SelfAndOwners(strict.Object, Main).Should().Equal(Main);
    }
}
