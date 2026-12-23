using Helmsman.Models;

namespace Helmsman.Services.Interfaces;

/// <summary>What keyboard input a call sends.</summary>
public enum KeyboardInputKind
{
    /// <summary>type_text: characters.</summary>
    Text,

    /// <summary>send_keys: keys and key chords.</summary>
    Keys
}

/// <summary>
/// Decides, inside the input gate and before every SendInput batch, whether input may be sent and where it
/// would land (roadmap M1.1, M1.5, M1.12). Every input tool goes through it, with or without a target. The
/// checks run in this order, and the first one that fails is reported (nothing is sent):
/// <list type="number">
/// <item>The request: send_keys with Win+R or Win+X, with or without a target, or with a destructive chord and no target
/// (DestructiveChordNeedsTarget).</item>
/// <item>Desktop probes: SessionLocked, DesktopUnavailable.</item>
/// <item>An explicit target: InvalidHandle; then its probes, policy and host checks (TargetElevated,
/// TargetDeniedByPolicy, TargetIsAgentHost unless allowHostTarget with the user's yes for the call (InputTarget.ConfirmedHost),
/// and always for a window of the server's own
/// process or one such a window owns: a prompt Windows showed for the server, which only the user answers); then
/// BlockedByModal when a modal dialog disables it.</item>
/// <item>The receiving window (keys: the foreground window, after EnsureForeground brought the target to
/// the front; mouse: the top-level window at the point; no window there is TargetOccluded). With a target it
/// must belong to the target first (TargetNotForeground, TargetOccluded). Then the same probes, policy and
/// host checks as for a target; allowHostTarget, with the user's yes, lifts the host check only for the target's top-level window
/// and the windows it owns. Keys never go to a modal dialog of the target (BlockedByModal).
/// Keys only: when a dialog of the target's application that the target does not own is the foreground window
/// (<c>WindowOwnerChain.IsApplicationDialogOf</c>: Word's Find and Replace over a document), the target is not brought to the
/// front: the keys go to that dialog, which passes the same checks, and the result says so (<see cref="InputGuardResult.Warning"/>).
/// A destructive chord is refused there (DestructiveChordNeedsTarget), after the dialog's own refusals: the caller named
/// the target, not the dialog. Only when nothing owns the target's top-level window and both windows are on screen (visible, not minimized,
/// not cloaked), and not for the agent's host as target or for keys meant for one element
/// (<see cref="InputTarget.FocusRecheck"/>): any other target is brought to the front, or refused, as before.</item>
/// <item>type_text only: TargetInMenuMode when a menu is active in the receiving window.</item>
/// <item>Mouse only: MouseInUse when another window has captured the mouse (on the foreground thread, or on the
/// thread of the window at the point), so the input would go there; a capture by the window at the point, or by a
/// window of its thread that passes the same rules (a menu's owner), is fine. A capture that cannot be read (the
/// thread or its GUI state is gone) fails closed with MouseInUse too.</item>
/// </list>
/// The later batches of a keyboard call stay with the window that received its first batch and the windows that
/// window owns (roadmap M7.14; a dialog it opens, and back to it when that dialog closes): when it closes and the window behind it comes to the front, the call stops
/// (TargetLostFocus), also when that window is the target, since keys written for a dialog are not keys for the
/// window behind it. The re-checks before later batches are cheap while the receiving window stays the same.
/// </summary>
/// <remarks>
/// Owned dialogs count as part of their owner by the owner chain (<c>WindowOwnerChain</c>), as in
/// <see cref="IForegroundService.IsInFront"/>. The activation input of
/// <see cref="IForegroundService.EnsureForeground"/> (one zero-distance mouse move, at most one Esc while the
/// target is verified in front) follows that service's own rules and is not checked here.
/// </remarks>
public interface IInputTargetGuard
{
    /// <summary>
    /// Checks keyboard input before its first batch. With a target window, brings it to the front first
    /// (EnsureForeground), unless a dialog of its application is in front (rule 4); this is the only check that changes
    /// anything.
    /// </summary>
    /// <param name="target">The target window, or none.</param>
    /// <param name="kind">Text (type_text) or keys (send_keys).</param>
    /// <param name="keys">For send_keys, the parsed events, checked for destructive chords; otherwise null.</param>
    InputGuardResult CheckKeyboard(InputTarget target, KeyboardInputKind kind, IReadOnlyList<InputEvent>? keys);

    /// <summary>
    /// Checks again right before every batch of the same call. Allowed while the foreground window is the one the call's
    /// first batch went to (<see cref="InputGuardResult.FirstReceivingWindow"/>), or a window of the anchor that this first
    /// window owns (a modeless dialog it opened, and a dialog of that dialog) and that passes the window checks. A modal
    /// dialog that opened over the anchor or over the window that got the keys is BlockedByModal; any other window is
    /// TargetLostFocus, the window behind a dialog that got the first keys and then closed included, also when that
    /// window is the target (roadmap M7.14): the keys after the change were not written for it. The first window decides,
    /// not the one the last re-check saw, so a call ends the same way whether or not a re-check saw a dialog that opened
    /// and closed meanwhile. Reads only.
    /// </summary>
    InputGuardResult RecheckKeyboard(InputGuardResult approved);

    /// <summary>
    /// True when another window than the one <paramref name="approved"/> named is the foreground window now; false while
    /// that window is in front, and while no window is (the moment between a window closing and the next one coming to
    /// the front). The input service asks this while it waits, for a short bounded time, after a key that commonly closes
    /// a dialog (roadmap M7.14): the application closes the dialog some time after SendInput returns, and the keys after
    /// it must not be sent before <see cref="RecheckKeyboard"/> can see the change. One foreground read; decides nothing.
    /// </summary>
    bool ReceiverLeftFront(InputGuardResult approved)
    {
        ArgumentNullException.ThrowIfNull(approved);
        return DescribeForeground() is { } front && (nint)front.Handle != approved.Receiving;
    }

    /// <summary>
    /// Checks mouse input at a screen point before the cursor moves. A point converted from image, window or client
    /// coordinates is also checked against what it was measured on (<see cref="InputTarget.PointRecheck"/>, roadmap
    /// M3.11): after the target's own checks, before the window at the point (StaleCapture). Reads only.
    /// </summary>
    InputGuardResult CheckMouse(int x, int y, InputTarget target);

    /// <summary>
    /// Checks again before a later batch at the same point (the click after the cursor move, the second
    /// click of a double click). A converted point is first checked again against what it was measured on
    /// (<see cref="InputTarget.PointRecheck"/>: StaleCapture), so before every press. Then allowed while the same
    /// window is at the point; otherwise the new window is checked in full. Reads only.
    /// </summary>
    InputGuardResult RecheckMouse(int x, int y, InputGuardResult approved);

    /// <summary>
    /// Checks a drag's drop point again right before the release (roadmap M4.3), as <see cref="RecheckMouse"/> does but
    /// without the mouse capture check: the drag's own button is down, so its source (or the drag-and-drop loop) has captured
    /// the mouse, as every drag does. A converted point is checked against what it was measured on (StaleCapture); then
    /// allowed while the same window is at the point, otherwise the new window is checked in full (TargetOccluded, policy,
    /// elevation, host). Reads only.
    /// </summary>
    InputGuardResult RecheckDrop(int x, int y, InputGuardResult approved);

    /// <summary>The foreground window now, for the results' ForegroundAfter; null when there is none.</summary>
    WindowSummary? DescribeForeground();

    /// <summary>
    /// Checks a window that is acted on without mouse or keyboard input (element_action's UI Automation pattern actions,
    /// roadmap M3.6): the desktop probes (SessionLocked, DesktopUnavailable), then the explicit target's checks as for any
    /// input (InvalidHandle, its selector's recheck, TargetElevated, TargetDeniedByPolicy, TargetIsAgentHost unless
    /// allowHostTarget, BlockedByModal: a pattern action on a window a modal dialog disables would act behind the dialog's
    /// back). There is no receiving window: a pattern acts on its element wherever it is. Reads only.
    /// </summary>
    /// <param name="target">The element's window; a target without a window is InvalidHandle.</param>
    InputGuardResult CheckTarget(InputTarget target);

    /// <summary>
    /// After <see cref="CheckTarget"/>, for an element of the target that belongs to another process than the target's window
    /// (a child window of another program, an owned window of another process): the probes, policy and host checks of the
    /// element's own window <paramref name="elementWindow"/> itself, not of its top-level window, so the deny list and the
    /// elevation check see the process that is acted on. allowHostTarget lifts the host check only for the target's top-level
    /// window and the windows it owns, as for input. Reads only.
    /// </summary>
    /// <param name="target">The call's target, as passed to <see cref="CheckTarget"/>.</param>
    /// <param name="elementWindow">The nearest window handle at or above the element; zero or not a window is InvalidHandle.</param>
    InputGuardResult CheckElementWindow(InputTarget target, nint elementWindow);

    /// <summary>
    /// The agent's host window the user must confirm before <paramref name="target"/> may get input, or null when there is
    /// nothing to ask: no allowHostTarget, no window, a handle that is no window, a top-level window that is not the host's
    /// (<see cref="IHostGuard.IsHostWindow"/>), or a window of the server's own process (refused whatever the user says).
    /// Reads only; called before the input gate, so the guard checks the window again, with the approval, inside it.
    /// </summary>
    HostWindowToConfirm? HostWindowToConfirm(InputTarget target);
}

/// <summary>An agent's host window a call asks to send input to (<see cref="IInputTargetGuard.HostWindowToConfirm"/>).</summary>
/// <param name="Window">The target's top-level window, as the input results describe it.</param>
/// <param name="OnlyWhileAncestorsUnknown">
/// True when it counts as the host's only because the server's ancestor processes cannot be read
/// (<see cref="IHostGuard.IsHostWindowOnlyWhileAncestorsUnknown"/>): the question calls it possibly the agent's own.
/// </param>
public sealed record HostWindowToConfirm(WindowSummary Window, bool OnlyWhileAncestorsUnknown)
{
    /// <summary>The approval of this window, once the user confirmed it.</summary>
    public HostTargetApproval Approval => new((nint)Window.Handle, Window.ProcessId);
}

/// <summary>
/// The decision of <see cref="IInputTargetGuard"/>: allowed, or the error code and message to report, with
/// the window the input goes to (or would have gone to).
/// </summary>
public sealed record InputGuardResult
{
    /// <summary>True when the input may be sent.</summary>
    public bool Allowed => ErrorCode == InputErrorCode.None;

    /// <summary><see cref="InputErrorCode.None"/> when allowed; otherwise why not.</summary>
    public InputErrorCode ErrorCode { get; init; }

    /// <summary>What was refused and how to recover; null when allowed.</summary>
    public string? Error { get; init; }

    /// <summary>The call's target.</summary>
    public InputTarget Target { get; init; }

    /// <summary>
    /// The window the input goes to: the foreground window (keys) or the top-level window at the point
    /// (mouse). Zero when there is none.
    /// </summary>
    public nint Receiving { get; init; }

    /// <summary><see cref="Receiving"/> described for the result; null when there is none.</summary>
    public WindowSummary? ReceivingWindow { get; init; }

    /// <summary>With BlockedByModal: the dialog that disables the target.</summary>
    public WindowSummary? BlockingWindow { get; init; }

    /// <summary>
    /// The window later batches must stay with: the target's top-level window, or the window the first batch went
    /// to when there is no target or when that window is a dialog of the target's application (<see cref="Warning"/>).
    /// </summary>
    public nint Anchor { get; init; }

    /// <summary>
    /// With a keyboard target that was not brought to the front: one sentence for the result that says the keys go to a
    /// dialog of the target's application that was in front of it (<c>WindowOwnerChain.IsApplicationDialogOf</c>), and how to
    /// reach the target itself. Kept by the re-checks of the same call. Null otherwise.
    /// </summary>
    public string? Warning { get; init; }

    /// <summary>
    /// Keyboard input only: true when another window owns <see cref="Receiving"/> (GW_OWNER), as it does a dialog: the
    /// Find and Replace of <see cref="Warning"/>, a dialog the target owns, or a target that is itself a dialog. A key such
    /// as Esc or Enter commonly closes such a window, and the keys after it would reach the window behind it, so the input
    /// service waits a short bounded time after such a key before it checks the window again (roadmap M7.14). False for an
    /// unowned window, which gets no such wait.
    /// </summary>
    public bool ReceivingIsOwned { get; init; }

    /// <summary>
    /// Keyboard input only: the window the call's first batch went to, set by the first check and kept by every re-check
    /// of the call, also when <see cref="Receiving"/> has moved on to a dialog that window opened (roadmap M7.14). The
    /// later batches stay with this window and the windows it owns. Null means <see cref="ReceivingWindow"/>: a result
    /// that no re-check has passed on yet.
    /// </summary>
    public WindowSummary? FirstReceivingWindow { get; init; }

    /// <summary>The input may be sent to <paramref name="receiving"/>.</summary>
    public static InputGuardResult Allow(InputTarget target, nint receiving, WindowSummary? receivingWindow, nint anchor) =>
        new() { Target = target, Receiving = receiving, ReceivingWindow = receivingWindow, Anchor = anchor };

    /// <summary>The input must not be sent.</summary>
    public static InputGuardResult Refuse(
        InputErrorCode errorCode, string error, InputTarget target, WindowSummary? receivingWindow = null,
        WindowSummary? blockingWindow = null) =>
        new()
        {
            ErrorCode = errorCode,
            Error = error,
            Target = target,
            Receiving = receivingWindow is { } window ? (nint)window.Handle : nint.Zero,
            ReceivingWindow = receivingWindow,
            BlockingWindow = blockingWindow
        };
}
