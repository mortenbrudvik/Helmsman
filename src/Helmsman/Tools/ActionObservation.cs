using System.Diagnostics;
using ModelContextProtocol.Protocol;
using Helmsman.Infrastructure;
using Helmsman.Models;
using Helmsman.Services.Interfaces;

namespace Helmsman.Tools;

/// <summary>
/// observe on the action tools (roadmap M3.12, M3.F32): get_desktop_state's default observation of the desktop after the
/// action, returned as the result's <c>observed</c>, and with 'screenshot' a capture of the window as image content before
/// the JSON. element_action has it, and so do mouse_click, drag, type_text, send_keys,
/// press_keys and respond_to_dialog.
/// </summary>
/// <remarks>
/// The observation is get_desktop_state's read, so it follows get_desktop_state being served, as its screenshot follows
/// capture_window: a tool refuses an observe it cannot honour before it does anything (<see cref="Error"/>). It reads the
/// window the action was for while that is still a window, else the window in front, which is what the agent sees next. A
/// window the action was refused for (a denied app, the agent's own host) is never read by name: the agent asked for an
/// action there, not a read, so the observation follows the rules for the window in front.
/// </remarks>
public static class ActionObservation
{
    /// <summary>The observe parameter of the input and dialog tools: one text for all of them, so tools/list repeats a short one.</summary>
    public const string ObserveDescription =
        "'state' adds get_desktop_state's observation of the window acted on (else of the window in front) after the action, " +
        "as observed; 'screenshot' also a capture of it as image content; 'changes' only what the action changed, as changes " +
        "(changed false: nothing in the window changed shortly after). " +
        "Default: 'none'.";

    /// <summary>
    /// Why observe cannot be honoured (checked before anything is done), or null: the observation is get_desktop_state's
    /// read, so it follows get_desktop_state being served, as the screenshot follows capture_window.
    /// </summary>
    public static string? Error(IDesktopStateService? desktopState, ObserveMode observe) => observe switch
    {
        ObserveMode.None => null,
        _ when desktopState == null => "observe needs get_desktop_state's read, which this server was built without.",
        _ when desktopState.StateUnavailable() is { } stateUnavailable => stateUnavailable,
        ObserveMode.Screenshot => desktopState.ScreenshotUnavailable() is { } unavailable
            ? $"observe 'screenshot': {unavailable} Use observe 'state'."
            : null,
        _ => null
    };

    /// <summary>Refuses an observe that cannot be honoured (<see cref="Error"/>), before the tool does anything.</summary>
    /// <param name="nothingDone">The tool's own last sentence, such as "Nothing was sent."</param>
    /// <exception cref="ToolErrorException">InvalidArguments: get_desktop_state, or for a screenshot capture_window, is not served.</exception>
    public static void Check(IDesktopStateService? desktopState, ObserveMode observe, string nothingDone)
    {
        if (Error(desktopState, observe) is { } error)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode, $"{error} {nothingDone}");
        }
    }

    /// <summary>The longest wait for the read before the action, which delays the action: a hung window must not hold it up.</summary>
    public static readonly TimeSpan BeforeReadDeadline = TimeSpan.FromMilliseconds(1500);

    /// <summary>Less time than this left for the call: the read before the action (or the second look after it) is not made.</summary>
    private static readonly TimeSpan MinBeforeRead = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How long a comparison that found nothing changed waits before it looks a second time: an app that answers an act a
    /// moment later (a dialog that opens, a label that updates) is seen then, not reported as unchanged.
    /// </summary>
    private static readonly TimeSpan SecondLookDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>The longest second look's read: the read's own default timeout, so a call without a deadline never waits long.</summary>
    private static readonly TimeSpan SecondReadCap = TimeSpan.FromMilliseconds(DesktopStateTools.DefaultTimeoutMs);

    /// <summary>True for an error code that refuses the action for its window: TargetDeniedByPolicy or TargetIsAgentHost.</summary>
    public static bool RefusesWindow(string? errorCode) =>
        errorCode is nameof(InputErrorCode.TargetDeniedByPolicy) or nameof(InputErrorCode.TargetIsAgentHost);

    /// <summary>
    /// True for an error code that refuses the action before anything was sent: the input was paused, a modal dialog blocks
    /// the window, the window is elevated, denied or the agent's host, it is in menu mode or no window, the desktop cannot be
    /// reached, the session is locked, or a closing chord needs a target. No input was sent (some come after the window was
    /// brought to the front), and observe 'changes' makes no read after it.
    /// </summary>
    public static bool RefusedBeforeActing(string? errorCode) => errorCode is
        nameof(InputErrorCode.PausedByUser) or nameof(InputErrorCode.BlockedByModal) or nameof(InputErrorCode.TargetElevated) or
        nameof(InputErrorCode.TargetDeniedByPolicy) or nameof(InputErrorCode.TargetIsAgentHost) or
        nameof(InputErrorCode.TargetInMenuMode) or nameof(InputErrorCode.InvalidHandle) or
        nameof(InputErrorCode.DesktopUnavailable) or nameof(InputErrorCode.SessionLocked) or
        nameof(InputErrorCode.DestructiveChordNeedsTarget);

    /// <summary>
    /// <paramref name="before"/>, or null when the action was refused before anything was sent
    /// (<see cref="RefusedBeforeActing"/>): the result then carries no changes.
    /// </summary>
    public static ObservationBaseline? Attempted(ObservationBaseline? before, string? errorCode) =>
        RefusedBeforeActing(errorCode) ? null : before;

    /// <summary>
    /// The read observe 'changes' compares: get_desktop_state's default sections, up to the most elements it allows (the diff
    /// caps what is returned), with the disabled controls, the texts and each element's stamp
    /// (<see cref="DesktopStateRequest.ForComparison"/>).
    /// </summary>
    internal static DesktopStateRequest ComparisonRequest(nint? window, TimeSpan? timeout = null)
    {
        var request = DesktopStateTools.Request(window, DesktopStateRequest.DefaultInclude, DesktopStateTools.MaxElementsLimit) with
        {
            ForComparison = true
        };
        return timeout is { } deadline ? request with { Timeout = deadline } : request;
    }

    /// <summary>
    /// observe 'changes': get_desktop_state's read of the window about to be acted on (<paramref name="window"/>, else the
    /// window in front), with the same request as the read after the action; null for any other observe. Take it after every
    /// check and confirmation, just before the action, and only when the action will be attempted.
    /// </summary>
    /// <remarks>
    /// The read has <see cref="BeforeReadDeadline"/>, and never more than half of <paramref name="remaining"/>, the time the
    /// call has left: the other half is the action's, so a slow read never leaves it no time. A read that fails, cannot read the window or its elements, or runs out of time leaves the baseline without a
    /// state: the action goes ahead, and the result then carries a warning and the 'state' observation instead of the
    /// comparison. Only the caller's cancellation is thrown; nothing has been sent then.
    /// </remarks>
    public static async Task<ObservationBaseline?> BeforeAsync(
        ObserveMode observe, nint? window, IDesktopStateService? desktopState, CancellationToken cancellationToken,
        TimeSpan? remaining = null)
    {
        if (observe != ObserveMode.Changes || desktopState == null)
        {
            return null;
        }

        var deadline = remaining is { } left && left / 2 < BeforeReadDeadline ? left / 2 : BeforeReadDeadline;
        if (deadline < MinBeforeRead)
        {
            return new ObservationBaseline(null, "The read before the action was not made: the call had no time left for it.");
        }

        long? callEnds = remaining is { } callLeft ? Stopwatch.GetTimestamp() + (long)(callLeft.TotalSeconds * Stopwatch.Frequency) : null;
        try
        {
            var snapshot = await desktopState.GetStateAsync(ComparisonRequest(window, deadline), cancellationToken).ConfigureAwait(false);
            return DesktopStateChanges.Unusable(snapshot.State) is { } why
                ? new ObservationBaseline(null, $"The read before the action {why}.")
                : new ObservationBaseline(snapshot.State, null) { CallEnds = callEnds };
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new ObservationBaseline(null, $"The read before the action failed ({e.GetType().Name}).");
        }
    }

    /// <summary>
    /// The tool result: <paramref name="result"/> alone (isError when it failed), or with observe get_desktop_state's
    /// observation after the action, added by <paramref name="withObserved"/>, and with 'screenshot' its capture as image
    /// content first. The observation is of <paramref name="window"/> while it is still a window, else of the window in front;
    /// also of the window in front when the action was refused for that window (<paramref name="refusedWindow"/>). With
    /// 'changes' it is <paramref name="before"/> compared with the same read after the action, added by
    /// <paramref name="withChanges"/>; without a baseline nothing was attempted and the result is returned alone.
    /// </summary>
    /// <param name="window">The window the action was for (zero for none).</param>
    /// <remarks>An observation that fails never turns the action's result into an error: it becomes a warning in changes.</remarks>
    public static Task<CallToolResult> ResultAsync<T>(
        T result, bool success, long window, bool refusedWindow, ObserveMode observe, Func<T, DesktopState, T> withObserved,
        IDesktopStateService? desktopState, IWindowService? windows, CancellationToken cancellationToken) =>
        ResultAsync(result, success, window, refusedWindow, observe, withObserved, desktopState, windows, cancellationToken,
            before: null, withChanges: null);

    /// <inheritdoc cref="ResultAsync{T}(T, bool, long, bool, ObserveMode, Func{T, DesktopState, T}, IDesktopStateService?, IWindowService?, CancellationToken)"/>
    /// <param name="before">observe 'changes': the read before the action (<see cref="BeforeAsync"/>).</param>
    /// <param name="withChanges">observe 'changes': adds what changed to the result.</param>
    public static async Task<CallToolResult> ResultAsync<T>(
        T result, bool success, long window, bool refusedWindow, ObserveMode observe, Func<T, DesktopState, T> withObserved,
        IDesktopStateService? desktopState, IWindowService? windows, CancellationToken cancellationToken,
        ObservationBaseline? before, Func<T, ObservedChanges, T>? withChanges)
    {
        var (observed, image) = await ObserveAsync(result, window, refusedWindow, observe, withObserved, desktopState, windows,
            cancellationToken, before, withChanges).ConfigureAwait(false);
        return ToolImages.Create(observed, image, isError: !success, ToolJson.SerializerOptions);
    }

    /// <summary>
    /// <paramref name="result"/> with the observation <see cref="ResultAsync{T}"/> returns, and with 'screenshot' the capture
    /// apart, for a tool that shapes its own result (run_steps).
    /// </summary>
    internal static async Task<(T Result, EncodedImage? Image)> ObserveAsync<T>(
        T result, long window, bool refusedWindow, ObserveMode observe, Func<T, DesktopState, T> withObserved,
        IDesktopStateService? desktopState, IWindowService? windows, CancellationToken cancellationToken,
        ObservationBaseline? before = null, Func<T, ObservedChanges, T>? withChanges = null)
    {
        ArgumentNullException.ThrowIfNull(withObserved);
        if (observe == ObserveMode.None || desktopState == null || (observe == ObserveMode.Changes && (before == null || withChanges == null)))
        {
            return (result, null);
        }

        if (observe == ObserveMode.Changes)
        {
            return (await ChangesAsync(result, window, refusedWindow, before!, withObserved, withChanges!, desktopState,
                windows, cancellationToken).ConfigureAwait(false), null);
        }

        var include = observe == ObserveMode.Screenshot
            ? new HashSet<DesktopStateSection>(DesktopStateRequest.DefaultInclude) { DesktopStateSection.Screenshot }
            : DesktopStateRequest.DefaultInclude;
        var snapshot = await desktopState.GetStateAsync(DesktopStateTools.Request(Observed(window, refusedWindow, windows), include),
            cancellationToken).ConfigureAwait(false);
        return (withObserved(result, snapshot.State), snapshot.Image);
    }

    /// <summary>
    /// <paramref name="result"/> with what changed: the window read before while it is still a window, else the window the
    /// action was for or the window in front; and when another window than before came to the front, that window. When nothing
    /// differs it looks once more, <see cref="SecondLookDelay"/> later, and reports that comparison. Its reads get
    /// <see cref="BeforeReadDeadline"/>, or twice what the first comparison took when that is longer (a slow window still
    /// gets a real second read) up to <see cref="SecondReadCap"/>, and never more than the time the call has left. Without
    /// time for that look, or when it fails, changed is null.
    /// </summary>
    internal static async Task<T> ChangesAsync<T>(
        T result, long window, bool refusedWindow, ObservationBaseline before, Func<T, DesktopState, T> withObserved,
        Func<T, ObservedChanges, T> withChanges, IDesktopStateService desktopState, IWindowService? windows,
        CancellationToken cancellationToken)
    {
        var baseline = before.State;
        if (baseline == null)
        {
            // Nothing to compare with: the 'state' observation, read as observe 'state' reads it
            var plain = await ReadAsync(Observed(window, refusedWindow, windows), desktopState, comparison: false, cancellationToken)
                .ConfigureAwait(false);
            return plain.State == null
                ? withChanges(result, new ObservedChanges(null, Warning: $"{before.Warning} {plain.Warning}"))
                : withChanges(withObserved(result, plain.State), new ObservedChanges(null, plain.State.WindowHandle,
                    plain.State.WindowTitle, Warning: before.Warning + " Observed is the read after it."));
        }

        var started = Stopwatch.GetTimestamp();
        var first = await CompareAsync(result, window, refusedWindow, before, withObserved, desktopState, windows, null,
            cancellationToken).ConfigureAwait(false);
        var took = Stopwatch.GetElapsedTime(started);
        if (first.Changes.Changed != false)
        {
            return withChanges(first.Result, first.Changes);
        }

        // Nothing differs yet: look once more a moment later, within one budget, before saying nothing changed
        var read = took * 2 > BeforeReadDeadline ? took * 2 : BeforeReadDeadline;
        var budget = SecondLookDelay + (read < SecondReadCap ? read : SecondReadCap);
        var left = before.CallEnds is { } ends && Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), ends) is var callLeft &&
            callLeft < budget ? callLeft : budget;
        if (left - SecondLookDelay < MinBeforeRead)
        {
            return withChanges(first.Result, first.Changes with { Changed = null, Warning = NoSecondLook });
        }

        var lookEnds = Stopwatch.GetTimestamp() + (long)(left.TotalSeconds * Stopwatch.Frequency);
        await Task.Delay(SecondLookDelay, cancellationToken).ConfigureAwait(false);
        var second = await CompareAsync(result, window, refusedWindow, before, withObserved, desktopState, windows, lookEnds,
            cancellationToken).ConfigureAwait(false);
        return second.Compared
            ? withChanges(second.Result, second.Changes)
            : withChanges(first.Result, first.Changes with { Changed = null, Warning = $"{SecondLookFailed} {second.Changes.Warning}" });
    }

    private const string NoSecondLook =
        "changed is null: nothing differed right after the action, and the call had no time left to look again a moment later.";

    private const string SecondLookFailed = "changed is null: nothing differed right after the action, and the second look failed:";

    /// <summary>
    /// <paramref name="before"/>'s read compared with a comparison read after the action: of the window read before while it is
    /// still a window, else the window the action was for or the window in front; and when another window than before came to
    /// the front, of that window. Compared is false when there was no usable read to compare (the changes then say why).
    /// </summary>
    /// <param name="readsEnd">When the reads must have ended (a <see cref="Stopwatch"/> timestamp); null for the reads' own
    /// timeout. Each read gets what is left until then, and the read of the window in front is left out when too little is
    /// left for it.</param>
    private static async Task<(T Result, ObservedChanges Changes, bool Compared)> CompareAsync<T>(
        T result, long window, bool refusedWindow, ObservationBaseline before, Func<T, DesktopState, T> withObserved,
        IDesktopStateService desktopState, IWindowService? windows, long? readsEnd, CancellationToken cancellationToken)
    {
        var baseline = before.State!;
        var gone = windows?.IsValidWindow((nint)baseline.WindowHandle) == false;
        nint? read = !gone && !refusedWindow ? (nint)baseline.WindowHandle : Observed(window, refusedWindow, windows);
        var timeout = TimeLeft(readsEnd);
        if (timeout < MinBeforeRead)
        {
            return (result, new ObservedChanges(null, Warning: "The call had no time left for the read."), false);
        }

        var after = await ReadAsync(read, desktopState, comparison: true, cancellationToken, timeout).ConfigureAwait(false);
        if (after.State == null)
        {
            return (result, new ObservedChanges(null, Warning: after.Warning), false);
        }

        if (DesktopStateChanges.Unusable(after.State) is { } why)
        {
            return (withObserved(result, after.State), new ObservedChanges(null, after.State.WindowHandle,
                after.State.WindowTitle, Warning: $"The read after the action {why}; observed is that read."), false);
        }

        // A window that came to the front (a dialog, another app) is what the agent acts on next: its lines, not the old ones
        if (read != null && after.State.Foreground is { } front && front.Handle != baseline.Foreground?.Handle &&
            front.Handle != after.State.WindowHandle && after.State.Popups?.Any(p => p.Handle == front.Handle) != true &&
            TimeLeft(readsEnd) is var frontTimeout && !(frontTimeout < MinBeforeRead))
        {
            var frontRead = await ReadAsync(null, desktopState, comparison: true, cancellationToken, frontTimeout).ConfigureAwait(false);
            if (frontRead.State is { } frontState && DesktopStateChanges.Unusable(frontState) == null &&
                frontState.WindowHandle != baseline.WindowHandle)
            {
                return (result, DesktopStateChanges.Compare(baseline, frontState, gone, before.ActedOn), true);
            }
        }

        return (result, DesktopStateChanges.Compare(baseline, after.State, gone, before.ActedOn), true);
    }

    /// <summary>
    /// get_desktop_state's read of <paramref name="window"/> (null: the window in front), a comparison read
    /// (<see cref="ComparisonRequest"/>) or the default one, or why there is none.
    /// </summary>
    private static async Task<(DesktopState? State, string? Warning)> ReadAsync(
        nint? window, IDesktopStateService desktopState, bool comparison, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        try
        {
            var request = comparison
                ? ComparisonRequest(window, timeout)
                : DesktopStateTools.Request(window, DesktopStateRequest.DefaultInclude);
            var snapshot = await desktopState.GetStateAsync(request, cancellationToken).ConfigureAwait(false);
            return (snapshot.State, null);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (null, $"The read after the action failed ({e.GetType().Name}).");
        }
    }

    /// <summary>The time left until <paramref name="end"/>; null without an end.</summary>
    private static TimeSpan? TimeLeft(long? end) =>
        end is { } at ? Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), at) : null;

    /// <summary>The window to observe: the window acted on while it is a window and the action was not refused for it, else null (in front).</summary>
    private static nint? Observed(long window, bool refusedWindow, IWindowService? windows) =>
        !refusedWindow && window != 0 && windows?.IsValidWindow((nint)window) != false ? (nint)window : null;
}

/// <summary>
/// observe 'changes': get_desktop_state's read before the action (<see cref="ActionObservation.BeforeAsync"/>), or, when it
/// could not be used, why.
/// </summary>
/// <param name="State">The read; null when it failed or could not read the window's elements in full time.</param>
/// <param name="Warning">Why there is no state.</param>
public sealed record ObservationBaseline(DesktopState? State, string? Warning)
{
    /// <summary>
    /// When the call's time runs out (a <see cref="Stopwatch"/> timestamp), when the read was given the time the call had left;
    /// null for a call without a deadline of its own. The second look after an act that changed nothing stays within it.
    /// </summary>
    internal long? CallEnds { get; init; }

    /// <summary>
    /// The ref of the element the action was on (element_action), or null: a password field acted on cannot be seen to change.
    /// </summary>
    internal string? ActedOn { get; init; }
}
