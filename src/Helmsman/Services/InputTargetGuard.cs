using Helmsman.Models;
using Helmsman.Native;
using Helmsman.Services.Interfaces;

namespace Helmsman.Services;

/// <summary>
/// The input guard (see <see cref="IInputTargetGuard"/> for the rules and their order). It only reads
/// window, process and desktop state, except for bringing an explicit keyboard target to the front through
/// <see cref="IForegroundService.EnsureForeground"/>, which it leaves out when a dialog of the target's application is in
/// front (<see cref="WindowOwnerChain.IsApplicationDialogOf"/>).
/// </summary>
public sealed class InputTargetGuard : IInputTargetGuard
{
    /// <summary>WS_DISABLED: the window takes no input, usually because a modal dialog is open (IsWindowEnabled is false).</summary>
    private const long WsDisabled = 0x08000000;

    /// <summary>WS_CAPTION (WS_BORDER | WS_DLGFRAME): a title bar.</summary>
    private const long WsCaption = 0x00C00000;

    private const long WsVisible = 0x10000000;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExAppWindow = 0x00040000;

    private readonly INativeWindowWrapper _windows;
    private readonly INativeHitTestWrapper _hitTest;
    private readonly INativeThreadInputWrapper _threads;
    private readonly INativeProcessWrapper _processes;
    private readonly IWindowService _windowService;
    private readonly IForegroundService _foreground;
    private readonly IProcessSecurityProbe _security;
    private readonly IHostGuard _hostGuard;
    private readonly ITargetPolicy _policy;
    private readonly InputGuardOptions _options;

    public InputTargetGuard(
        INativeWindowWrapper windows,
        INativeHitTestWrapper hitTest,
        INativeThreadInputWrapper threads,
        INativeProcessWrapper processes,
        IWindowService windowService,
        IForegroundService foreground,
        IProcessSecurityProbe security,
        IHostGuard hostGuard,
        ITargetPolicy policy,
        InputGuardOptions options)
    {
        _windows = windows ?? throw new ArgumentNullException(nameof(windows));
        _hitTest = hitTest ?? throw new ArgumentNullException(nameof(hitTest));
        _threads = threads ?? throw new ArgumentNullException(nameof(threads));
        _processes = processes ?? throw new ArgumentNullException(nameof(processes));
        _windowService = windowService ?? throw new ArgumentNullException(nameof(windowService));
        _foreground = foreground ?? throw new ArgumentNullException(nameof(foreground));
        _security = security ?? throw new ArgumentNullException(nameof(security));
        _hostGuard = hostGuard ?? throw new ArgumentNullException(nameof(hostGuard));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public InputGuardResult CheckKeyboard(InputTarget target, KeyboardInputKind kind, IReadOnlyList<InputEvent>? keys)
    {
        // A read-only target lifts nothing for input
        target = target with { ReadOnly = false };

        // 0. Win+R and Win+X, with or without a target: they open a place where typed text runs as a command. The other ways to
        // a command line (Start search, Task Manager's Run new task, File Explorer's address bar, a terminal already open) are
        // not refused here; only the window rules below apply to them (InputGuardOptions.RefusedChords)
        if (kind == KeyboardInputKind.Keys && keys != null && InputGuardOptions.FindRefusedChord(keys) is { } refusedChord)
        {
            return InputGuardResult.Refuse(InputErrorCode.DestructiveChordNeedsTarget,
                $"The keys contain {refusedChord}, which opens {InputGuardOptions.RefusedChordOpens(refusedChord)}: what is typed " +
                "there next runs as a command, and this server does not run commands for the agent. Nothing was sent, and no " +
                "windowHandle changes that. To start a program, use launch_application; to open a Settings page, launch an " +
                "ms-settings: URI (such as ms-settings:display).",
                target, DescribeForeground());
        }

        // 1. The request itself: a chord that closes, quits or locks needs to know which window it is for
        if (!target.HasWindow && kind == KeyboardInputKind.Keys && keys != null &&
            _options.FindDestructiveChord(keys) is { } chord)
        {
            return InputGuardResult.Refuse(InputErrorCode.DestructiveChordNeedsTarget,
                $"The keys contain {chord.Spec}, a chord that can close, quit or lock the window it reaches. Without " +
                "windowHandle it would go to whatever window is in front, often the agent's own terminal. Nothing was sent. " +
                "Pass windowHandle with the window you mean. To close a window, use close_window with its handle.",
                target, DescribeForeground());
        }

        // Keys after a chord that hands the keyboard to another window would reach a window nobody checked
        if (kind == KeyboardInputKind.Keys && keys != null && _options.FindKeysAfterFocusChange(keys) is { } focusChord)
        {
            return InputGuardResult.Refuse(InputErrorCode.KeysAfterFocusChange,
                $"The keys go on after {focusChord}, which hands the keyboard to another window: it switches or closes the " +
                "window, or opens the Start menu, the window menu or another part of Windows. The keys after it would reach a " +
                $"window the guard never checked, such as the agent's own terminal. Nothing was sent. Make {focusChord} the last " +
                "key of one send_keys call, then send the rest in a new call (with windowHandle), which is checked again." +
                (focusChord.Contains('#') ? " # is the Windows key in send_keys: write the character # as {#}." : string.Empty),
                target, DescribeForeground());
        }

        // 2. Desktop probes
        if (DesktopRefusal(target) is { } desktop)
        {
            return desktop;
        }

        var action = kind == KeyboardInputKind.Text ? "typed" : "sent";
        if (target.HasWindow)
        {
            // 3. The target itself
            if (TargetRefusal(target, out var handle, out var targetRoot) is { } refused)
            {
                return refused;
            }

            // 4. The receiving window. A dialog of the target's application that the target does not own (Word's Find and
            // Replace over a document) keeps the front and gets the keys: bringing the target to the front would push the
            // dialog the caller opened behind it and send the keys into the target, with a result that says ok. Only over
            // an unowned target that is on screen: any other target is brought to the front, or refused, as always
            var foreground = _windows.GetForegroundWindow();
            var dialogInFront = target.ConfirmedHost == null && target.FocusRecheck == null &&
                                WindowOwnerChain.IsApplicationDialogOf(_windows, foreground, targetRoot);
            var inMenuMode = false;
            if (!dialogInFront)
            {
                // Bring the target to the front, then it must be in front
                var outcome = _foreground.EnsureForeground(handle);
                if (!outcome.IsForeground)
                {
                    if (outcome.ErrorCode == WindowErrorCode.InvalidHandle)
                    {
                        return InvalidHandle(target, handle);
                    }

                    var front = outcome.ForegroundHandle == nint.Zero ? null : Describe(outcome.ForegroundHandle);
                    return InputGuardResult.Refuse(InputErrorCode.TargetNotForeground,
                        $"Window {handle} could not be brought to the foreground ({outcome.ErrorCode}), so nothing was {action}; " +
                        $"{Name(front)} is in front. {outcome.Error} Call focus_window for details, or ask the user to bring the window to the front.",
                        target, front);
                }

                foreground = _windows.GetForegroundWindow();
                if (foreground == nint.Zero || !_foreground.IsInFront(handle))
                {
                    var front = foreground == nint.Zero ? null : Describe(foreground);
                    return InputGuardResult.Refuse(InputErrorCode.TargetNotForeground,
                        $"Window {handle} came to the foreground but lost it again; {Name(front)} is in front now. Nothing was {action}. Try again.",
                        target, front);
                }

                inMenuMode = outcome.InMenuMode;
            }

            var receiving = Read(foreground);
            if (foreground != targetRoot)
            {
                if (WindowRefusal(foreground, receiving, target, action, targetRoot) is { } receivingRefused)
                {
                    return receivingRefused;
                }

                // A modal dialog of a dialog the target owns: keys could answer it
                if (IsModalOver(foreground, targetRoot))
                {
                    return ModalRefusal(target, receiving, $"Nothing was {action}.");
                }
            }

            // The caller named the target, not the dialog of its application in front: a chord that closes or quits has no
            // verified window there. After the dialog's own refusals, so that the advice to pass its handle can be followed
            if (dialogInFront && kind == KeyboardInputKind.Keys && keys != null && _options.FindDestructiveChord(keys) is { } dialogChord)
            {
                return InputGuardResult.Refuse(InputErrorCode.DestructiveChordNeedsTarget,
                    $"The keys contain {dialogChord.Spec}, a chord that can close, quit or lock the window it reaches. " +
                    $"{Name(receiving.Summary)}, a dialog of the same application, is in front of window {handle}, so the keys " +
                    "would go to that dialog, which windowHandle does not name. Nothing was sent. Pass the dialog's handle as " +
                    $"windowHandle if the chord is for it, or bring window {handle} to the front with focus_window first. " +
                    "To close a window, use close_window with its handle.",
                    target, receiving.Summary);
            }

            // 5. Letters typed into an active menu select its items; to the agent's host, any key could (a menu's Paste)
            if ((kind == KeyboardInputKind.Text || target.ConfirmedHost != null) && (inMenuMode || IsInMenuMode(foreground)))
            {
                return MenuRefusal(target, receiving);
            }

            // 6. Keys meant for one element: focus must still be on it, now that its window is in front
            if (FocusRefusal(target, receiving.Summary) is { } focusMoved)
            {
                return focusMoved;
            }

            if (!dialogInFront)
            {
                return Approve(target, foreground, receiving.Summary, anchor: handle);
            }

            // Later batches stay with the dialog, so that all the keys of the call go to the window the result names: when it
            // closes and the target comes to the front, the call stops (TargetLostFocus)
            var what = kind == KeyboardInputKind.Text ? "text" : "keys";
            return Approve(target, foreground, receiving.Summary, anchor: foreground) with
            {
                Warning = $"{Name(receiving.Summary)}, a dialog of the same application, was in front of window {handle}, so the " +
                          $"{what} went to that dialog and window {handle} was not brought to the front. To send {what} to " +
                          $"window {handle} itself, bring it to the front with focus_window first."
            };
        }

        // No target: the keys go to the foreground window, whichever it is
        var current = _windows.GetForegroundWindow();
        if (current == nint.Zero)
        {
            return InputGuardResult.Refuse(InputErrorCode.TargetNotForeground,
                $"No window is in the foreground, so the keys have nowhere to go. Nothing was {action}. " +
                "Pass windowHandle with the window you mean; the server brings it to the front first.",
                target);
        }

        var window = Read(current);
        if (WindowRefusal(current, window, target, action, targetRoot: nint.Zero) is { } windowRefused)
        {
            return windowRefused;
        }

        if (kind == KeyboardInputKind.Text && IsInMenuMode(current))
        {
            return MenuRefusal(target, window);
        }

        return Approve(target, current, window.Summary, anchor: current);
    }

    /// <summary>
    /// Keys may go to <paramref name="receiving"/>, the foreground window. Says whether another window owns it
    /// (<see cref="InputGuardResult.ReceivingIsOwned"/>, roadmap M7.14): a dialog, which a key such as Esc or Enter can close.
    /// <paramref name="first"/> is the window the call's first batch went to, which a re-check carries on
    /// (<see cref="InputGuardResult.FirstReceivingWindow"/>); null at the first check, where it is this window.
    /// </summary>
    private InputGuardResult Approve(InputTarget target, nint receiving, WindowSummary receivingWindow, nint anchor,
        WindowSummary? first = null) =>
        InputGuardResult.Allow(target, receiving, receivingWindow, anchor) with
        {
            ReceivingIsOwned = _windows.GetWindow(receiving, NativeEnums.GW_OWNER) != nint.Zero,
            FirstReceivingWindow = first ?? receivingWindow
        };

    public InputGuardResult RecheckKeyboard(InputGuardResult approved)
    {
        ArgumentNullException.ThrowIfNull(approved);

        // What the first check said about where the keys went stays true for the whole call, also when it stops here
        var result = Recheck(approved);
        return approved.Warning == null || ReferenceEquals(result, approved) ? result : result with { Warning = approved.Warning };
    }

    public bool ReceiverLeftFront(InputGuardResult approved)
    {
        ArgumentNullException.ThrowIfNull(approved);

        // One read, no window described: this is asked every few milliseconds while the input service waits
        var foreground = _windows.GetForegroundWindow();
        return foreground != nint.Zero && foreground != approved.Receiving;
    }

    private InputGuardResult Recheck(InputGuardResult approved)
    {
        // Before the same-window shortcut: focus can move to another control without another window coming to the front
        if (FocusRefusal(approved.Target, approved.ReceivingWindow) is { } focusMoved)
        {
            return focusMoved;
        }

        var foreground = _windows.GetForegroundWindow();

        // Keys to the agent's host never go into a menu, which one key can drive to Paste; checked before every batch, since a
        // menu can open between them
        if (approved.Target.ConfirmedHost != null && IsInMenuMode(foreground))
        {
            return MenuRefusal(approved.Target, Read(foreground));
        }

        if (foreground != nint.Zero && foreground == approved.Receiving)
        {
            return approved;
        }

        // Another window is in front: carry on only while it is the window the call's first batch went to, or a window of
        // the same target that this first window owns (a dialog it opened, and back from it). Not into the window behind
        // the first one (roadmap M7.14): when the dialog that got the first keys closes, its owner comes to the front, and
        // that can be the target itself. The keys after a key that closed it (Esc, then a letter) were not written for the
        // window behind. The first window, not the one the last check saw: a dialog the first window opened may or may not
        // have been in front at a check, and the call must end the same way either way.
        var first = approved.FirstReceivingWindow ?? approved.ReceivingWindow;
        var firstReceiving = first is { } named ? (nint)named.Handle : approved.Receiving;
        if (foreground == nint.Zero || approved.Anchor == nint.Zero || !_foreground.IsInFront(approved.Anchor) ||
            !WindowOwnerChain.IsOwnedBy(_windows, foreground, firstReceiving))
        {
            var front = foreground == nint.Zero ? null : Describe(foreground);
            return InputGuardResult.Refuse(InputErrorCode.TargetLostFocus,
                $"The foreground window changed: {Name(front)} is in front now, not {Name(first)} " +
                "or a window it owns. Nothing more was sent. Check which window you mean, then send what is left in a new " +
                "call with its windowHandle.",
                approved.Target, approved.ReceivingWindow);
        }

        var window = Read(foreground);
        var anchorRoot = RootOf(approved.Anchor);
        if (WindowRefusal(foreground, window, approved.Target, "sent", approved.Target.HasWindow ? anchorRoot : nint.Zero) is { } refused)
        {
            return refused;
        }

        // A modal dialog opened while typing (a "Save changes?" prompt): letters and Enter could press its buttons
        if (IsModalOver(foreground, anchorRoot))
        {
            return ModalRefusal(approved.Target, window, "Nothing more was sent.");
        }

        return Approve(approved.Target, foreground, window.Summary, approved.Anchor, first);
    }

    public InputGuardResult CheckMouse(int x, int y, InputTarget target)
    {
        target = target with { ReadOnly = false };
        if (DesktopRefusal(target) is { } desktop)
        {
            return desktop;
        }

        var hit = RootAt(x, y);
        if (target.HasWindow)
        {
            if (TargetRefusal(target, out _, out var targetRoot) is { } refused)
            {
                return refused;
            }

            if (PointRefusal(target) is { } stale)
            {
                return stale;
            }

            return WithCaptureCheck(x, y, CheckHitForTarget(x, y, hit, target, targetRoot));
        }

        if (PointRefusal(target) is { } staleWithoutTarget)
        {
            return staleWithoutTarget;
        }

        return WithCaptureCheck(x, y, CheckHitWithoutTarget(x, y, hit, target));
    }

    /// <summary>
    /// The refusal of a converted point whose capture or window changed since it was converted
    /// (<see cref="InputTarget.PointRecheck"/>, roadmap M3.11), or null.
    /// </summary>
    private static InputGuardResult? PointRefusal(InputTarget target) =>
        target.PointRecheck?.Invoke() is { } changed
            ? InputGuardResult.Refuse(RecheckErrorCode(changed.ErrorCode), changed.Error, target)
            : null;

    /// <summary>
    /// The refusal of keys meant for one element whose keyboard focus moved off it (<see cref="InputTarget.FocusRecheck"/>,
    /// roadmap M3.F17), or null; <paramref name="receiving"/> is the window the keys went to so far.
    /// </summary>
    private static InputGuardResult? FocusRefusal(InputTarget target, WindowSummary? receiving) =>
        target.FocusRecheck?.Invoke() is { } moved
            ? InputGuardResult.Refuse(RecheckErrorCode(moved.ErrorCode), moved.Error, target, receiving)
            : null;

    public InputGuardResult RecheckMouse(int x, int y, InputGuardResult approved)
    {
        ArgumentNullException.ThrowIfNull(approved);

        // A converted point is checked against what it was measured on before every press: the window can move while the
        // same window stays at the point (the 10 ms before a click; a double click's presses go in one batch)
        if (PointRefusal(approved.Target) is { } stale)
        {
            return stale;
        }

        // The capture is read again even when the same window is at the point: it can start at any moment
        var hit = RootAt(x, y);
        if (hit == approved.Receiving)
        {
            return WithCaptureCheck(x, y, approved);
        }

        return WithCaptureCheck(x, y, approved.Target.HasWindow
            ? CheckHitForTarget(x, y, hit, approved.Target, approved.Anchor)
            : CheckHitWithoutTarget(x, y, hit, approved.Target));
    }

    public InputGuardResult RecheckDrop(int x, int y, InputGuardResult approved)
    {
        ArgumentNullException.ThrowIfNull(approved);
        if (PointRefusal(approved.Target) is { } stale)
        {
            return stale;
        }

        var hit = RootAt(x, y);
        if (hit == approved.Receiving)
        {
            return approved;
        }

        return approved.Target.HasWindow
            ? CheckHitForTarget(x, y, hit, approved.Target, approved.Anchor)
            : CheckHitWithoutTarget(x, y, hit, approved.Target);
    }

    /// <summary>
    /// <paramref name="result"/>, unless another window has captured the mouse (SetCapture) and the input would
    /// go there instead of to the approved window at the point: then <see cref="InputErrorCode.MouseInUse"/>.
    /// The foreground thread's capture takes mouse input wherever the pointer is (a selection or drag the user
    /// started, a menu that is open), and the capture of the thread of the window at the point takes it over that
    /// thread's windows. A capture by the window at the point is fine; so is one by another window of its thread
    /// that the input may reach by the same rules (a menu runs on its owner's thread and captures the mouse for
    /// it). A held mouse button, which also routes the mouse to the window it went down on, is refused by the
    /// input tools. Fails closed, as the guard does on its other unknowns: when the thread of the window at the
    /// point or of the foreground window, or its GUI state (GetGUIThreadInfo), cannot be read, it is not known where
    /// the input would go, so it is MouseInUse too.
    /// </summary>
    private InputGuardResult WithCaptureCheck(int x, int y, InputGuardResult result)
    {
        if (!result.Allowed)
        {
            return result;
        }

        var hit = result.Receiving;
        var hitThread = _threads.GetWindowThreadId(hit);
        var foreground = _windows.GetForegroundWindow();

        // No foreground window: no foreground thread whose capture could take the input
        var windows = foreground == nint.Zero
            ? new[] { (Window: hit, Thread: hitThread) }
            : new[] { (Window: foreground, Thread: _threads.GetWindowThreadId(foreground)), (Window: hit, Thread: hitThread) };
        foreach (var (window, thread) in windows.DistinctBy(w => w.Thread))
        {
            if (thread == 0 || _threads.GetGuiThreadInfo(thread) is not { } state)
            {
                return CaptureUnknown(x, y, window, result);
            }

            var capture = state.CaptureWindow;
            if (capture == nint.Zero)
            {
                continue;
            }

            var captureRoot = RootOf(capture);
            if (captureRoot == hit || (thread == hitThread && MayReceive(captureRoot, result)))
            {
                continue;
            }

            var captor = Describe(captureRoot);
            return InputGuardResult.Refuse(InputErrorCode.MouseInUse,
                $"{Name(captor)} has captured the mouse (a selection, drag or menu in progress), so input at ({x}, {y}) would go to " +
                $"it instead of {Name(result.ReceivingWindow)}. Nothing was sent. Wait until the user has finished, or close the " +
                "menu first, then try again.",
                result.Target, captor);
        }

        return result;
    }

    /// <summary>The refusal when the mouse capture of <paramref name="window"/>'s thread cannot be read.</summary>
    private InputGuardResult CaptureUnknown(int x, int y, nint window, InputGuardResult result)
    {
        var unread = Describe(window);
        return InputGuardResult.Refuse(InputErrorCode.MouseInUse,
            $"Whether a window has captured the mouse could not be read for the thread of {Name(unread)} (the window may just " +
            $"have closed), so it is not known whether input at ({x}, {y}) would go to {Name(result.ReceivingWindow)}. Nothing was " +
            "sent. Try again.",
            result.Target, unread);
    }

    /// <summary>
    /// True when the mouse input may reach <paramref name="window"/> by the rules that approved the window at the
    /// point: for an explicit target it must be the target's (<see cref="BelongsToTarget"/>), and the probes,
    /// policy and host checks must pass.
    /// </summary>
    private bool MayReceive(nint window, InputGuardResult approved)
    {
        var targetRoot = approved.Target.HasWindow ? approved.Anchor : nint.Zero;
        if (approved.Target.HasWindow && !BelongsToTarget(window, targetRoot))
        {
            return false;
        }

        return WindowRefusal(window, Read(window), approved.Target, "sent", targetRoot) == null;
    }

    public InputGuardResult CheckTarget(InputTarget target)
    {
        if (DesktopRefusal(target) is { } desktop)
        {
            return desktop;
        }

        if (TargetRefusal(target, out _, out var root) is { } refused)
        {
            return refused;
        }

        var window = Read(root);
        return InputGuardResult.Allow(target, root, window.Summary, anchor: root);
    }

    public InputGuardResult CheckElementWindow(InputTarget target, nint elementWindow)
    {
        if (elementWindow == nint.Zero || !_windows.IsWindow(elementWindow))
        {
            return InvalidHandle(target, elementWindow);
        }

        target = target with { ReadOnly = false };
        var targetRoot = target.WindowHandle is { } handle && handle != nint.Zero ? RootOf(handle) : nint.Zero;
        var window = Read(elementWindow);
        return WindowRefusal(elementWindow, window, target, "done", targetRoot)
               ?? InputGuardResult.Allow(target, elementWindow, window.Summary, anchor: targetRoot);
    }

    public HostWindowToConfirm? HostWindowToConfirm(InputTarget target)
    {
        if (!target.AllowHostTarget || target.WindowHandle is not { } handle || handle == nint.Zero || !_windows.IsWindow(handle))
        {
            return null;
        }

        // The top-level window, as the guard checks it; a window of the server's own process is refused whatever the user says
        var root = RootOf(handle);
        var window = Read(root);
        return IsServerWindow(root, window) || !_hostGuard.IsHostWindow(root)
            ? null
            : new HostWindowToConfirm(window.Summary, _hostGuard.IsHostWindowOnlyWhileAncestorsUnknown(root));
    }

    public WindowSummary? DescribeForeground()
    {
        var foreground = _windows.GetForegroundWindow();
        return foreground == nint.Zero ? null : Describe(foreground);
    }

    /// <summary>The window at the point must be the target's: its top-level window, a window it owns, or a popup of its process.</summary>
    private InputGuardResult CheckHitForTarget(int x, int y, nint hit, InputTarget target, nint targetRoot)
    {
        if (hit == nint.Zero || !BelongsToTarget(hit, targetRoot))
        {
            var covering = hit == nint.Zero ? null : Describe(hit);
            return InputGuardResult.Refuse(InputErrorCode.TargetOccluded,
                $"The point ({x}, {y}) is on {Name(covering)}, not on window {targetRoot} or a popup of it, so nothing was sent. " +
                "Bring the window to the front with focus_window, or take fresh coordinates from get_ui_elements, then try again.",
                target, covering);
        }

        var window = Read(hit);
        if (hit != targetRoot && WindowRefusal(hit, window, target, "sent", targetRoot) is { } refused)
        {
            return refused;
        }

        return InputGuardResult.Allow(target, hit, window.Summary, anchor: targetRoot);
    }

    private InputGuardResult CheckHitWithoutTarget(int x, int y, nint hit, InputTarget target)
    {
        if (hit == nint.Zero)
        {
            // Fails closed, as keys do when no window is in front
            return InputGuardResult.Refuse(InputErrorCode.TargetOccluded,
                $"No window could be found at ({x}, {y}), so it is not known where the input would go. Nothing was sent. " +
                "Take fresh coordinates from get_ui_elements or a screenshot, and pass windowHandle with the window you mean.",
                target);
        }

        var window = Read(hit);
        return WindowRefusal(hit, window, target, "sent", targetRoot: nint.Zero)
               ?? InputGuardResult.Allow(target, hit, window.Summary, anchor: hit);
    }

    /// <summary>
    /// True when the top-level window <paramref name="hit"/> at the point takes input for the target: it is
    /// the target's top-level window, a window the target owns (GW_OWNER chain), or a popup (no title bar,
    /// not an app window) of the target's process or of a program the target started itself (a direct
    /// child process). The last rule covers WebView2 and Chromium dropdowns and menus, which the WebView2
    /// browser process (msedgewebview2.exe, started by the app) creates unowned, and IME windows. It is
    /// limited to popups so that another main window of the same process (a second Notepad, Explorer or
    /// browser window, which share one process) still counts as covering the target. The desktop and the
    /// taskbars never count as a popup, and the child-process part never applies to the desktop shell
    /// (explorer.exe), which starts almost every program the user opens.
    /// </summary>
    private bool BelongsToTarget(nint hit, nint targetRoot)
    {
        if (hit == targetRoot || WindowOwnerChain.IsOwnedBy(_windows, hit, targetRoot))
        {
            return true;
        }

        if (!IsPopup(hit) || IsShellWindow(hit))
        {
            return false;
        }

        var hitProcess = (int)_windows.GetWindowThreadProcessId(hit);
        var targetProcess = (int)_windows.GetWindowThreadProcessId(targetRoot);
        if (hitProcess == 0 || targetProcess == 0)
        {
            return false;
        }

        if (hitProcess == targetProcess)
        {
            return true;
        }

        if (IsShellProcess(targetProcess))
        {
            return false;
        }

        var ancestors = _processes.GetAncestorsOf(hitProcess);
        return ancestors is { Count: > 0 } && ancestors[0] == targetProcess;
    }

    /// <summary>The desktop (the shell window, Progman, WorkerW) or a taskbar.</summary>
    private bool IsShellWindow(nint window)
    {
        var shellWindow = _windows.GetShellWindow();
        return (shellWindow != nint.Zero && window == shellWindow) ||
               WindowClassification.IsShellWindowClass(_windows.GetClassName(window));
    }

    /// <summary>
    /// The desktop shell's process (the shell window's, or the one the host guard recorded), or any other
    /// explorer.exe, which runs File Explorer windows in a separate process and starts what they open.
    /// </summary>
    private bool IsShellProcess(int processId)
    {
        var shellWindow = _windows.GetShellWindow();
        if ((shellWindow != nint.Zero && (int)_windows.GetWindowThreadProcessId(shellWindow) == processId) ||
            _hostGuard.Host?.ShellProcessId == processId)
        {
            return true;
        }

        var name = _windows.GetProcessName((uint)processId);
        return name != null &&
               string.Equals(ProcessNames.Normalize(name), "explorer", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A window without the look of an app window: no title bar (or a tool window), and not forced into
    /// the taskbar with WS_EX_APPWINDOW.
    /// </summary>
    private bool IsPopup(nint window)
    {
        var style = (long)_windows.GetWindowLongPtr(window, NativeEnums.GWL_STYLE);
        var exStyle = (long)_windows.GetWindowLongPtr(window, NativeEnums.GWL_EXSTYLE);
        var appWindow = ((style & WsCaption) == WsCaption && (exStyle & WsExToolWindow) == 0) || (exStyle & WsExAppWindow) != 0;
        return !appWindow;
    }

    /// <summary>
    /// The input error code of a selector recheck's refusal: the same name as the window tools' errorCode (HandleMismatch,
    /// or InvalidArguments for a titleRegex that timed out); HandleMismatch for a code the input tools do not have.
    /// </summary>
    internal static InputErrorCode RecheckErrorCode(string errorCode) =>
        errorCode != nameof(InputErrorCode.None) && Enum.GetNames<InputErrorCode>().Contains(errorCode, StringComparer.Ordinal)
            ? Enum.Parse<InputErrorCode>(errorCode)
            : InputErrorCode.HandleMismatch;

    /// <summary>The checks of an explicit target: a window; then probes, policy and host; then not disabled by a modal dialog.</summary>
    private InputGuardResult? TargetRefusal(InputTarget target, out nint handle, out nint root)
    {
        handle = target.WindowHandle ?? nint.Zero;
        root = nint.Zero;
        if (handle == nint.Zero || !_windows.IsWindow(handle))
        {
            return InvalidHandle(target, handle);
        }

        // A window a selector named must still match it: the selector was resolved before the call waited for the gate
        if (target.SelectorRecheck?.Invoke() is { } changed)
        {
            return InputGuardResult.Refuse(RecheckErrorCode(changed.ErrorCode), changed.Error, target);
        }

        root = RootOf(handle);
        var window = Read(root);
        if (WindowRefusal(root, window, target, "sent", root) is { } refused)
        {
            return refused;
        }

        if (IsDisabled(root))
        {
            var popup = BlockingPopupOf(root);
            var blocking = popup == nint.Zero ? null : Describe(popup);
            return InputGuardResult.Refuse(InputErrorCode.BlockedByModal,
                $"Window {root} is disabled by {(blocking == null ? "a modal dialog" : "its modal dialog " + Name(blocking))}: it takes no " +
                "input until the dialog closes, so nothing was sent. Deal with the dialog first (pass its handle as windowHandle), " +
                "or ask the user.",
                target, window.Summary, blocking);
        }

        return null;
    }

    /// <summary>
    /// The probes, policy and host checks of a window the input would reach. The host check is skipped only
    /// for an explicit target with allowHostTarget that the user confirmed for this call (InputTarget.ConfirmedHost: the
    /// agent sets the flag, only the server the approval), and only when the window is the target's top-level
    /// window <paramref name="targetRoot"/> or a window it owns: a popup that is accepted only because it
    /// belongs to the target's process or a child process is still checked. A window of the server's own process
    /// (or one it owns) is refused whatever allowHostTarget says.
    /// </summary>
    private InputGuardResult? WindowRefusal(nint hWnd, WindowRead window, InputTarget target, string action, nint targetRoot)
    {
        // Probes: UIPI drops input to a more privileged process without an error
        foreach (var processId in new[] { (int)_windows.GetWindowThreadProcessId(hWnd), window.Info?.ProcessId ?? 0 }
                     .Where(id => id > 0).Distinct())
        {
            var integrity = _security.GetIntegrity(processId);
            if (integrity.IsMorePrivilegedThan(_security.ServerIntegrity))
            {
                return InputGuardResult.Refuse(InputErrorCode.TargetElevated,
                    $"{Name(window.Summary)} runs at a higher integrity level ({integrity.Level}) than this server " +
                    $"({_security.ServerIntegrity.Level}), for example as administrator, so Windows would silently drop the input. " +
                    $"Nothing was {action}. Ask the user to do this step, or to run the server elevated.",
                    target, window.Summary);
            }
        }

        // Policy: set by the user in the server's environment. A window whose process cannot be named cannot be checked, so it
        // is refused while the policy denies anything, as the UI Automation reads refuse it. A security prompt that a shared
        // process shows is refused by its structure (roadmap M3.F5)
        var verdict = window.Info is { } info
            ? _policy.EvaluateFailClosed(info)
            : _policy.EvaluateFailClosed(hWnd, [window.Summary.ProcessName]);
        if (!verdict.Allowed)
        {
            return InputGuardResult.Refuse(InputErrorCode.TargetDeniedByPolicy,
                $"{Name(window.Summary)} is refused by the server's target policy: {verdict.Reason}. Nothing was {action}. " +
                "The policy is set by the user in the server's environment and no tool argument changes it; ask the user to do this step.",
                target, window.Summary);
        }

        // The server's own process, whatever allowHostTarget says: its one window of its own is the hidden clipboard owner,
        // so a window of it that input could reach is a prompt Windows showed in it, such as the security warning of a file
        // a launch opens (ShellExecuteEx runs that check in the calling process). Only the user answers those.
        if (IsServerWindow(hWnd, window))
        {
            return InputGuardResult.Refuse(InputErrorCode.TargetIsAgentHost,
                $"{Name(window.Summary)} belongs to this server's own process, or a window of it owns it: a prompt Windows " +
                $"showed for the server, such as the security warning of a file a launch opened. Only the user answers it. " +
                $"Nothing was {action}, and no tool argument changes that: ask the user to answer it.",
                target, window.Summary);
        }

        // Host: the agent's own terminal, editor or chat app. allowHostTarget is set by the agent, so it lifts the rule only
        // together with the user's yes for this call (ConfirmedHost, which only the server sets), for the window the user was
        // shown and the windows it owns
        var named = target.HasWindow && target.AllowHostTarget && targetRoot != nint.Zero &&
                    (hWnd == targetRoot || WindowOwnerChain.IsOwnedBy(_windows, hWnd, targetRoot));
        if (_hostGuard.IsHostWindow(hWnd) && !(named && (IsConfirmed(target, targetRoot) || target.ReadOnly)))
        {
            var hint = named
                ? ConfirmationHint(target, targetRoot)
                : target.HasWindow && target.AllowHostTarget
                ? "allowHostTarget lifts this only for the window named in windowHandle and the windows it owns, after the user " +
                  "confirms it, and this window is neither. Pass the host window's own handle as windowHandle, and only if the user asked for input to it."
                : target.HasWindow
                ? "It belongs to the agent's host, and allowHostTarget was not set. Pass allowHostTarget=true only if the user asked for input " +
                  "to that window: the server then asks the user to confirm it."
                :"Pass windowHandle with the window you mean; the server brings it to the front for keys and checks that the point is on it for clicks. " +
                  "To act on the host window itself, pass its handle as windowHandle with allowHostTarget=true, only if the user asked for it: " +
                  "the server then asks the user to confirm it." +
                  (target.AllowHostTarget ? " allowHostTarget has no effect without windowHandle." : string.Empty);
            // A window that counts as the host's only because the ancestors are unknown (HostGuard): the error says so
            var unknown = HostGuard.AncestorsUnknownNoteFor(_hostGuard, hWnd);
            return InputGuardResult.Refuse(InputErrorCode.TargetIsAgentHost,
                $"The input would reach {Name(window.Summary)}, the agent's own host: the terminal, editor or chat app this server " +
                $"was started from, or a window it owns.{unknown} Nothing was {action}. {hint}",
                target, window.Summary);
        }

        return null;
    }

    /// <summary>
    /// True when the user confirmed input to <paramref name="targetRoot"/> for this call: the approval names that window, or a
    /// window that owns it (a menu or dialog the confirmed window opened, which element_action's menu_path and the dialog tools
    /// name as their target), and the confirmed window still belongs to the process the user was shown (a handle reused by
    /// another window is not covered).
    /// </summary>
    private bool IsConfirmed(InputTarget target, nint targetRoot) =>
        target.ConfirmedHost is { } approved &&
        (approved.Window == targetRoot || WindowOwnerChain.IsOwnedBy(_windows, targetRoot, approved.Window)) &&
        _windows.IsWindow(approved.Window) && Read(approved.Window).Summary.ProcessId == approved.ProcessId;

    /// <summary>Why allowHostTarget did not lift the host rule for the window the call names, and what to do.</summary>
    private string ConfirmationHint(InputTarget target, nint targetRoot)
    {
        if (target.ConfirmedHost is not { } approved)
        {
            return "allowHostTarget lifts this only after the user confirms input to that window for this call, and the user did not " +
                   "confirm it. Call again only if the user asked for input there: the server asks the user first.";
        }

        var shown = approved.Window == targetRoot ? $"window {approved.Window} of process {approved.ProcessId}" : Name(Describe(approved.Window));
        return $"The user confirmed input to {shown}, and the window the call names is no longer that one (it closed and its handle " +
               "was reused, or it is another window). Call again only if the user asked for input there: the server asks the user again.";
    }

    /// <summary>Whether the window, or a window that owns it, belongs to this server's own process.</summary>
    private bool IsServerWindow(nint hWnd, WindowRead window)
    {
        var server = _hostGuard.Host?.ServerProcessId ?? 0;
        if (server <= 0)
        {
            return false;
        }

        return window.Info?.ProcessId == server ||
               WindowOwnerChain.SelfAndOwners(_windows, hWnd).Any(w => (int)_windows.GetWindowThreadProcessId(w) == server);
    }

    private InputGuardResult? DesktopRefusal(InputTarget target)
    {
        if (_security.IsSessionLocked())
        {
            return InputGuardResult.Refuse(InputErrorCode.SessionLocked,
                "The session is locked, so input cannot reach any window. Nothing was sent. Ask the user to unlock it, then try again.",
                target);
        }

        if (!_security.IsInputDesktopAvailable())
        {
            return InputGuardResult.Refuse(InputErrorCode.DesktopUnavailable,
                "The input desktop cannot be reached: a UAC prompt or the Ctrl+Alt+Del screen is shown, or the session is " +
                "disconnected. Nothing was sent. Wait until the user has dealt with it, then try again.",
                target);
        }

        return null;
    }

    private InputGuardResult MenuRefusal(InputTarget target, WindowRead window) =>
        InputGuardResult.Refuse(InputErrorCode.TargetInMenuMode,
            $"A menu is active in {Name(window.Summary)}, so typed letters would select menu items. Nothing was typed. " +
            "Close the menu first (send_keys {ESC} with windowHandle) or click into the text field, then type again.",
            target, window.Summary);

    private static InputGuardResult ModalRefusal(InputTarget target, WindowRead dialog, string sent) =>
        InputGuardResult.Refuse(InputErrorCode.BlockedByModal,
            $"{Name(dialog.Summary)} is a modal dialog: the window it belongs to is disabled until it closes, and keys could " +
            $"answer it (Enter, Esc or a letter can press its buttons). {sent} Deal with the dialog first (pass its handle as " +
            "windowHandle), or ask the user.",
            target, dialog.Summary, dialog.Summary);

    /// <summary>
    /// True when <paramref name="window"/> is a modal dialog within <paramref name="anchorRoot"/>'s windows: one
    /// of its owners, up to and including <paramref name="anchorRoot"/>, is disabled. A modeless dialog leaves
    /// its owner enabled. The anchor itself is never a modal dialog over itself, even when it is a modal
    /// dialog of another window (a target that is a Save As dialog).
    /// </summary>
    private bool IsModalOver(nint window, nint anchorRoot)
    {
        if (window == anchorRoot)
        {
            return false;
        }

        foreach (var owner in WindowOwnerChain.SelfAndOwners(_windows, window).Skip(1))
        {
            if (IsDisabled(owner))
            {
                return true;
            }

            if (owner == anchorRoot)
            {
                break;
            }
        }

        return false;
    }

    private InputGuardResult InvalidHandle(InputTarget target, nint handle) =>
        InputGuardResult.Refuse(InputErrorCode.InvalidHandle,
            $"windowHandle {handle} is not a window (it may have closed). Nothing was sent. Get a current handle from find_windows.",
            target);

    /// <summary>
    /// The enabled window that a disabled window's modal dialog is: GW_ENABLEDPOPUP, or else the first
    /// visible, enabled top-level window (in Z order) that the window owns through the owner chain, which
    /// also finds WPF and WinForms dialogs. Zero when there is none.
    /// </summary>
    private nint BlockingPopupOf(nint window)
    {
        var popup = _windows.GetWindow(window, NativeEnums.GW_ENABLEDPOPUP);
        if (popup != nint.Zero && popup != window)
        {
            return popup;
        }

        var candidates = new List<nint>();
        _windows.EnumWindows(hWnd =>
        {
            candidates.Add(hWnd);
            return true;
        });

        return candidates.FirstOrDefault(hWnd =>
            hWnd != window &&
            (_windows.GetWindowLongPtr(hWnd, NativeEnums.GWL_STYLE) & WsVisible) != 0 &&
            !IsDisabled(hWnd) &&
            WindowOwnerChain.IsOwnedBy(_windows, hWnd, window));
    }

    private bool IsDisabled(nint window) => (_windows.GetWindowLongPtr(window, NativeEnums.GWL_STYLE) & WsDisabled) != 0;

    private bool IsInMenuMode(nint window) =>
        window != nint.Zero && _threads.GetGuiThreadInfo(_threads.GetWindowThreadId(window)) is { IsInMenuMode: true };

    private nint RootOf(nint handle)
    {
        var root = _windows.GetAncestor(handle, WindowAncestor.Root);
        return root == nint.Zero ? handle : root;
    }

    /// <summary>The top-level window at a screen point (WindowFromPoint, then GA_ROOT), or zero.</summary>
    private nint RootAt(int x, int y)
    {
        var hit = _hitTest.WindowFromPoint(x, y);
        if (hit == nint.Zero)
        {
            return nint.Zero;
        }

        var root = _hitTest.GetRootWindow(hit);
        return root == nint.Zero ? hit : root;
    }

    private WindowSummary Describe(nint hWnd) => Read(hWnd).Summary;

    /// <summary>
    /// Reads a window as the window tools report it (for a UWP frame, the app's own process), or from the
    /// window wrapper when it cannot be read that way.
    /// </summary>
    private WindowRead Read(nint hWnd)
    {
        var info = _windowService.GetWindowInfo(hWnd);
        if (info != null)
        {
            return new WindowRead(info, new WindowSummary(hWnd, info.Title, info.ProcessName, info.ProcessId));
        }

        var processId = _windows.GetWindowThreadProcessId(hWnd);
        var processName = processId == 0 ? null : _windows.GetProcessName(processId);
        return new WindowRead(null, new WindowSummary(hWnd, _windows.GetWindowText(hWnd) ?? string.Empty,
            processName ?? WindowInfo.UnknownProcessName, (int)processId));
    }

    private static string Name(WindowSummary? window) => window switch
    {
        null => "no window",
        { Title.Length: > 0 } => $"'{window.Title}' ({window.ProcessName}, handle {window.Handle})",
        _ => $"an untitled window of {window.ProcessName} (handle {window.Handle})"
    };

    private sealed record WindowRead(WindowInfo? Info, WindowSummary Summary);
}
