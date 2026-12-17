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
        "as observed; 'screenshot' also a capture of it as image content; 'changes' only what the action changed, as changes. " +
        "Default: 'none'.";

    /// <summary>
    /// Why observe cannot be honoured (checked before anything is done), or null: the observation is get_desktop_state's
    /// read, so it follows get_desktop_state being served, as the screenshot follows capture_window.
    /// </summary>
    /// <exception cref="InvalidOperationException">observe without the desktop state service, which the server always registers.</exception>
    public static string? Error(IDesktopStateService? desktopState, ObserveMode observe) => observe switch
    {
        ObserveMode.None => null,
        _ when desktopState == null => throw new InvalidOperationException("observe needs the desktop state service; the server always registers it."),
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

    /// <summary>True for an error code that refuses the action for its window: TargetDeniedByPolicy or TargetIsAgentHost.</summary>
    public static bool RefusesWindow(string? errorCode) =>
        errorCode is nameof(InputErrorCode.TargetDeniedByPolicy) or nameof(InputErrorCode.TargetIsAgentHost);

    /// <summary>
    /// observe 'changes': get_desktop_state's read of the window about to be acted on (<paramref name="window"/>, else the
    /// window in front), with the same request as the read after the action; null for any other observe. Take it after every
    /// check and confirmation, just before the action, and only when the action will be attempted.
    /// </summary>
    /// <remarks>
    /// A read that fails, cannot read the window or its elements, or runs out of time leaves the baseline without a state:
    /// the action goes ahead, and the result then carries a warning and the 'state' observation instead of the comparison.
    /// Only the caller's cancellation is thrown; nothing has been sent then.
    /// </remarks>
    public static async Task<ObservationBaseline?> BeforeAsync(
        ObserveMode observe, nint? window, IDesktopStateService? desktopState, CancellationToken cancellationToken)
    {
        if (observe != ObserveMode.Changes || desktopState == null)
        {
            return null;
        }

        try
        {
            var snapshot = await desktopState.GetStateAsync(DesktopStateTools.Request(window, DesktopStateRequest.DefaultInclude),
                cancellationToken).ConfigureAwait(false);
            return DesktopStateChanges.Unusable(snapshot.State) is { } why
                ? new ObservationBaseline(null, $"The read before the action {why}.")
                : new ObservationBaseline(snapshot.State, null);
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
    /// action was for or the window in front; and when another window than before came to the front, that window.
    /// </summary>
    internal static async Task<T> ChangesAsync<T>(
        T result, long window, bool refusedWindow, ObservationBaseline before, Func<T, DesktopState, T> withObserved,
        Func<T, ObservedChanges, T> withChanges, IDesktopStateService desktopState, IWindowService? windows,
        CancellationToken cancellationToken)
    {
        var baseline = before.State;
        var gone = baseline != null && windows?.IsValidWindow((nint)baseline.WindowHandle) == false;
        nint? read = baseline != null && !gone && !refusedWindow ? (nint)baseline.WindowHandle : Observed(window, refusedWindow, windows);
        var after = await ReadAsync(read, desktopState, cancellationToken).ConfigureAwait(false);
        if (after.State == null)
        {
            return withChanges(result, new ObservedChanges(null, Warning: after.Warning));
        }

        if (baseline == null)
        {
            return withChanges(withObserved(result, after.State), new ObservedChanges(null, after.State.WindowHandle,
                after.State.WindowTitle, Warning: before.Warning + " Observed is the read after it."));
        }

        if (DesktopStateChanges.Unusable(after.State) is { } why)
        {
            return withChanges(withObserved(result, after.State), new ObservedChanges(null, after.State.WindowHandle,
                after.State.WindowTitle, Warning: $"The read after the action {why}; observed is that read."));
        }

        // A window that came to the front (a dialog, another app) is what the agent acts on next: its lines, not the old ones
        if (read != null && after.State.Foreground is { } front && front.Handle != baseline.Foreground?.Handle &&
            front.Handle != after.State.WindowHandle && after.State.Popups?.Any(p => p.Handle == front.Handle) != true)
        {
            var frontRead = await ReadAsync(null, desktopState, cancellationToken).ConfigureAwait(false);
            if (frontRead.State is { } frontState && DesktopStateChanges.Unusable(frontState) == null &&
                frontState.WindowHandle != baseline.WindowHandle)
            {
                return withChanges(result, DesktopStateChanges.Compare(baseline, frontState, gone));
            }
        }

        return withChanges(result, DesktopStateChanges.Compare(baseline, after.State, gone));
    }

    /// <summary>get_desktop_state's read of <paramref name="window"/> (null: the window in front), or why there is none.</summary>
    private static async Task<(DesktopState? State, string? Warning)> ReadAsync(
        nint? window, IDesktopStateService desktopState, CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await desktopState.GetStateAsync(DesktopStateTools.Request(window, DesktopStateRequest.DefaultInclude),
                cancellationToken).ConfigureAwait(false);
            return (snapshot.State, null);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (null, $"The read after the action failed ({e.GetType().Name}).");
        }
    }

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
public sealed record ObservationBaseline(DesktopState? State, string? Warning);
