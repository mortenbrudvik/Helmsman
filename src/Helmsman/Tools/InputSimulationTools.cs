using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Helmsman.Infrastructure;
using Helmsman.Models;
using Helmsman.Services;
using Helmsman.Services.Interfaces;

namespace Helmsman.Tools;

/// <summary>
/// MCP tools for simulating mouse and keyboard input.
/// </summary>
[McpServerToolType]
public class InputSimulationTools
{
    private const string XDescription =
        "X coordinate: physical virtual-desktop pixels (negative left of the primary monitor), or as space says";

    private const string YDescription =
        "Y coordinate: physical virtual-desktop pixels (negative above the primary monitor), or as space says";

    internal const string MouseWindowHandleDescription =
        "The window the input is for (handle from find_windows). Strongly recommended: the input is sent only if the point is on " +
        "this window or a popup or dialog of it (otherwise errorCode TargetOccluded) and the window is not disabled by a modal " +
        "dialog (BlockedByModal). A child window's handle stands for its top-level window. Default: none";

    internal const string KeyboardWindowHandleDescription =
        "The window the input is for (handle from find_windows). Strongly recommended: the server brings it to the foreground " +
        "first and sends the keys only while it, or a dialog it owns, is the foreground window (otherwise errorCode " +
        "TargetNotForeground, or BlockedByModal when a modal dialog disables it). A dialog of its application that is already " +
        "in front (Word's Find and Replace) stays in front and gets the keys, with a warning; a chord that closes, quits or " +
        "locks is refused there. A child window's handle stands for its " +
        "top-level window; click the field first to put the caret in it. Default: none";

    internal const string AllowHostTargetDescription =
        "Allow input to the agent's own host window (its terminal, editor or chat app), named by windowHandle or window.handle. The " +
        "server asks the user first, showing the whole input; nothing is sent without their yes (ConfirmationDeclined) or when the " +
        "client cannot ask (ConfirmationRequired). Only text, Enter, Tab, Backspace, navigation keys and Ctrl+A/C/D/J/M/U/Z go " +
        "there, up to 300 characters, and primary clicks, moves and scrolls without modifiers (else InvalidArguments, " +
        "TextTooLong); pastes, drags, right/middle clicks: PasteNotAllowed. Use only when the user asked for it. Default: false";

    internal const string ReleaseHeldModifiersDescription =
        "Release modifier keys (Shift, Ctrl, Alt, Windows) that are down before the input is sent, instead of refusing with " +
        "ModifiersHeld. Set it only when nobody is pressing them (a stuck key) or the user asked. Nothing is released while a " +
        "modifier of the user's pause hotkey is down. Default: false";

    internal const string SpaceDescription =
        "What x and y are measured in: 'screen' (physical virtual-desktop pixels), 'window' (from the top-left corner of the " +
        "windowHandle window's rectangle, find_windows' bounds), 'client' (from the top-left corner of its client area) or " +
        "'image' (pixels of the image a capture returned, with captureId). The server converts the point; the result's x and y " +
        "are the screen point and requested echoes what was given. Default: 'image' with captureId, else 'screen'";

    internal const string CaptureIdDescription =
        "The captureId of a take_screenshot, capture_region, capture_window or capture_with_elements result: x and y are then " +
        "pixels of that image as returned, converted through its imageToScreen. A window capture's window is the input's target " +
        "(another windowHandle is refused). Nothing is sent when the captured window moved or resized by more than 2 pixels, " +
        "closed or was minimized since, or the monitors changed (StaleCapture), or when the id is unknown, older than 10 " +
        "minutes or not among the last 32 captures (CaptureNotFound): capture again. Default: none";

    private const string ClickTargetNote =
        " Pass windowHandle with the window you mean. Without it the click goes to whatever window is at that point (check it with get_foreground_window and get_element_at_point first), " +
        "and is refused when that is the agent's own host (terminal, editor or chat app; TargetIsAgentHost), or in the cases below." +
        " To act on an element, element_action with its ref needs no point; to click one, take find_ui_elements' clickPoint, the centre of its get_ui_elements box (@x,y wxh), or its capture_with_elements legend centre with that capture's captureId (any point you see on a capture works so: the server converts it)." +
        " The button is pressed exactly at the checked point; if the pointer does not stay there (it is confined to a window, or the user is moving the mouse), nothing is clicked (CursorNotAtPoint)." +
        " If it is elsewhere right after, the click was sent but may have landed there (CursorClamped)." +
        " Refused while a mouse button is held down or another window has captured the mouse (MouseInUse): the press would go there. " +
        "MouseInUse also when the capture cannot be read (a window just closed): retry." +
        GuardNote;

    private const string KeyboardTargetNote =
        " Pass windowHandle with the window you mean. Without it the keys go to the current foreground window, whichever it is, so call get_foreground_window immediately before and check its handle;" +
        " the keys are refused when that window is the agent's own host (terminal, editor or chat app; TargetIsAgentHost)." +
        GuardNote;

    private const string GuardNote =
        " Refused, with nothing sent, for windows of apps running as administrator (TargetElevated), apps the user's policy denies (TargetDeniedByPolicy), " +
        "a locked session (SessionLocked) or a UAC prompt (DesktopUnavailable). The result reports receivingWindow (where the input went) and foregroundAfter." +
        SessionNote;

    private const string SessionNote =
        " While input is paused, nothing is sent (PausedByUser): stop and ask the user, and never try to resume." +
        " Refused while a modifier key is held down (ModifiersHeld) unless releaseHeldModifiers is true, and after waiting 30 s for another call (InputBusy).";

    /// <summary>What takeover detection (roadmap M7.4) does to the operations it watches: type_text and drag (run_steps says it itself).</summary>
    private const string TakeoverNote =
        " Takeover detection, when on, stops it on the user's own input (stop: UserInterrupted) or warns (warn); a warning also " +
        "says when detection did not work.";

    private const string NothingSent = "Nothing was sent.";

    private const string ModifiersDescription = "Modifier keys held down around the mouse events. Default: none";

    private const string ScrollModifiersDescription = "Modifier keys held down around the wheel: ctrl zooms, shift scrolls sideways. Default: none";

    private readonly IInputSimulationService _inputService;
    private readonly IWindowService? _windowService;
    private readonly ICoordinateSpaceResolver _coordinates;
    private readonly IHostTargetConfirmation _hostConfirmation;
    private readonly IDesktopStateService? _desktopState;

    /// <param name="inputService">The guarded input.</param>
    /// <param name="coordinates">Converts window, client and image points to screen points (roadmap M3.11).</param>
    /// <param name="hostConfirmation">Asks the user before allowHostTarget sends input to the agent's own host window.</param>
    /// <param name="windowService">Resolves the window selector (roadmap M2.4); the server always passes it.</param>
    /// <param name="desktopState">get_desktop_state's observation, for observe (roadmap M3.F32); the server always passes it.</param>
    public InputSimulationTools(IInputSimulationService inputService, ICoordinateSpaceResolver coordinates,
        IHostTargetConfirmation hostConfirmation, IWindowService? windowService = null, IDesktopStateService? desktopState = null)
    {
        _inputService = inputService;
        _windowService = windowService;
        _coordinates = coordinates ?? throw new ArgumentNullException(nameof(coordinates));
        _hostConfirmation = hostConfirmation ?? throw new ArgumentNullException(nameof(hostConfirmation));
        _desktopState = desktopState;
    }

    [McpServerTool(Name = "mouse_click", Title = "Mouse Click", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Click any mouse button 1-3 times at a point, or at a point of a capture's image (space), with modifier keys held " +
                 "if asked: ctrl+click, shift+click, a right or middle click, a double click, a triple click (selects a line), x1/x2 " +
                 "(Back/Forward). The modifier key-downs, the move, the clicks and the key-ups go in one batch, so nothing stays held. " +
                 "A right or middle click in a terminal (console, Windows Terminal, PuTTY, and anywhere in VS Code) pastes, so there it " +
                 "follows send_keys' paste rule (PasteNotAllowed)." + ClickTargetNote +
                 " windowHandle adds TargetOccluded and BlockedByModal (see windowHandle).")]
    [ToolResultPayload(typeof(ClickResult))]
    public async Task<CallToolResult> MouseClick(
        [Description(XDescription)]
        int x,
        [Description(YDescription)]
        int y,
        [Description("The button; primary is the user's main one (left unless swapped). Default: 'primary'")]
        MouseButton button = MouseButton.Primary,
        [Description("1, 2 (double click) or 3 (triple click), in one batch within the double-click time. Default: 1")]
        int clickCount = 1,
        [Description(ModifiersDescription)]
        MouseModifier[]? modifiers = null,
        [Description(MouseWindowHandleDescription)]
        long? windowHandle = null,
        [Description(WindowTargeting.InputWindowDescription)]
        WindowSelector? window = null,
        [Description(AllowHostTargetDescription)]
        bool allowHostTarget = false,
        [Description(ReleaseHeldModifiersDescription)]
        bool releaseHeldModifiers = false,
        [Description(SpaceDescription)]
        CoordinateSpace? space = null,
        [Description(CaptureIdDescription)]
        string? captureId = null,
        [Description(ActionObservation.ObserveDescription)]
        ObserveMode observe = ObserveMode.None,
        McpServer? server = null,
        CancellationToken cancellationToken = default)
    {
        if (clickCount is < 1 or > InputBatchBuilder.MaxClicks)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                $"clickCount must be 1, 2 or 3 (got {clickCount}). {NothingSent}");
        }

        ActionObservation.Check(_desktopState, observe, NothingSent);
        var point = Point(x, y, space, captureId, windowHandle, window, allowHostTarget);
        if (point.Failure is { } failure)
        {
            return await ObserveAsync(new ClickResult(false, x, y, ToolEnum<MouseButton>.Name(button), failure.Error, failure.ErrorCode)
            {
                Requested = point.Requested
            }, point.Target, observe, cancellationToken).ConfigureAwait(false);
        }

        var confirmed = await ConfirmAsync(server, [point.Target],
            new HostInput("mouse_click",
                $"{ClickName(button, clickCount)} at ({point.X}, {point.Y}) on the window{With(modifiers)}; a click presses whatever is at that " +
                "point, which can be a button or menu item such as Allow or Paste",
                Pastes: button is MouseButton.Secondary or MouseButton.Middle,
                NotAllowed: HeldAround(modifiers, "the click") ?? ShownInput.HostButtonRefusal(button)), cancellationToken).ConfigureAwait(false);
        var target = confirmed.Apply(point.Target);
        var before = await ActionObservation.BeforeAsync(observe, target.WindowHandle, _desktopState, cancellationToken).ConfigureAwait(false);
        return await ObserveAsync(Echo(_inputService.MouseClick(point.X, point.Y, button, clickCount, modifiers ?? [], target,
            releaseHeldModifiers, cancellationToken), point.Requested), target, observe, cancellationToken, before).ConfigureAwait(false);
    }

    [McpServerTool(Name = "drag", Title = "Drag", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Press a mouse button at one point, move to another and release it there: drag and drop (files, list items, " +
                 "text), sliders, selections. The button goes down at from, waits holdBeforeMoveMs, moves in steps (the first beyond " +
                 "Windows' drag threshold) with stepDelayMs after each, and comes up at to; modifiers stay held throughout (ctrl+drag " +
                 "copies in Explorer). Both points take space and captureId as mouse_click's x and y. Pass windowHandle: from must be on " +
                 "it, and to as well unless toWindowHandle names the drop's window; both are checked as a click's point before the " +
                 "press (TargetOccluded, BlockedByModal, TargetIsAgentHost, MouseInUse), and to again right before the drop. A drag " +
                 "stopped after the press (to refused then, the pointer kept off it, a cancelled request) goes back to from and " +
                 "releases there; a pause releases where the pointer is. pressed says whether anything was sent; nothing " +
                 "stays held after the call." + TakeoverNote + GuardNote)]
    [ToolResultPayload(typeof(DragResult))]
    public async Task<CallToolResult> Drag(
        [Description("Where the button goes down: x as mouse_click's (screen pixels, or as space says)")]
        int fromX,
        [Description("Where the button goes down: y")]
        int fromY,
        [Description("Where it comes up (the drop): x")]
        int toX,
        [Description("Where it comes up: y")]
        int toY,
        [Description("The button held; primary is the user's main one. Default: 'primary'")]
        MouseButton button = MouseButton.Primary,
        [Description(ModifiersDescription)]
        MouseModifier[]? modifiers = null,
        [Description("Moves from the press to the drop, 1-100. Default: 10")]
        int steps = DragRequest.DefaultSteps,
        [Description("Wait after each move, 0-1000 ms. Default: 20")]
        int stepDelayMs = DragRequest.DefaultStepDelayMs,
        [Description("Wait between the press and the first move, 0-2000 ms. steps x stepDelayMs + holdBeforeMoveMs is at most 10000. Default: 100")]
        int holdBeforeMoveMs = DragRequest.DefaultHoldBeforeMoveMs,
        [Description(MouseWindowHandleDescription)]
        long? windowHandle = null,
        [Description(WindowTargeting.InputWindowDescription)]
        WindowSelector? window = null,
        [Description("The window the drop is for, when not windowHandle's (from File Explorer into an app): to must be on it, " +
                     "checked as windowHandle is; window and client points of to are measured from it. Default: windowHandle")]
        long? toWindowHandle = null,
        [Description(AllowHostTargetDescription)]
        bool allowHostTarget = false,
        [Description(ReleaseHeldModifiersDescription)]
        bool releaseHeldModifiers = false,
        [Description(SpaceDescription)]
        CoordinateSpace? space = null,
        [Description(CaptureIdDescription)]
        string? captureId = null,
        [Description(ActionObservation.ObserveDescription)]
        ObserveMode observe = ObserveMode.None,
        McpServer? server = null,
        CancellationToken cancellationToken = default)
    {
        var request = new DragRequest(fromX, fromY, toX, toY, button, modifiers ?? [], steps, stepDelayMs, holdBeforeMoveMs);
        if (request.Invalid() is { } invalid)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode, $"{invalid} {NothingSent}");
        }

        ActionObservation.Check(_desktopState, observe, NothingSent);

        // The window is resolved once; each point is converted against its own window (to against toWindowHandle when given)
        var effective = EffectiveSpace(space, captureId);
        var target = Target(windowHandle, window, allowHostTarget);
        var from = Point(fromX, fromY, effective, captureId, target);
        var to = Point(toX, toY, effective, captureId, toWindowHandle is { } dropHandle ? Target(dropHandle, null, allowHostTarget) : target);

        DragResult result;
        ObservationBaseline? before = null;
        if ((from.Failure ?? to.Failure) is { } failure)
        {
            result = new DragResult(false, from.X, from.Y, to.X, to.Y,
                $"The {(from.Failure != null ? "from" : "to")} point: {failure.Error}", failure.ErrorCode)
            {
                Button = ToolEnum<MouseButton>.Name(button),
                Modifiers = modifiers is { Length: > 0 } ? modifiers.Distinct().Select(ToolEnum<MouseModifier>.Name).ToList() : null
            };
        }
        else
        {
            // One question for both points' windows
            var confirmed = await ConfirmAsync(server, [from.Target, to.Target],
                new HostInput("drag", $"press the {ToolEnum<MouseButton>.Name(button)} button at ({from.X}, {from.Y}) and release it at ({to.X}, {to.Y}){With(modifiers)}",
                    Pastes: true),
                cancellationToken).ConfigureAwait(false);
            (@from, to) = (@from with { Target = confirmed.Apply(@from.Target) }, to with { Target = confirmed.Apply(to.Target) });
            before = await ActionObservation.BeforeAsync(observe, to.Target.WindowHandle ?? from.Target.WindowHandle, _desktopState,
                cancellationToken).ConfigureAwait(false);
            result = await _inputService.DragAsync(request with { FromX = from.X, FromY = from.Y, ToX = to.X, ToY = to.Y }, from.Target,
                to.Target, releaseHeldModifiers, cancellationToken).ConfigureAwait(false);
        }

        result = result with { RequestedFrom = from.Requested, RequestedTo = to.Requested };
        return await ActionObservation.ResultAsync(result, result.Success, Acted(to.Target, result.DropWindow ?? result.ReceivingWindow),
            ActionObservation.RefusesWindow(result.ErrorCode.ToString()), observe, (dragged, observed) => dragged with { Observed = observed },
            _desktopState, _windowService, cancellationToken, ActionObservation.Attempted(before, result.ErrorCode.ToString()), (dragged, changes) => dragged with { Changes = changes }).ConfigureAwait(false);
    }

    [McpServerTool(Name = "mouse_move", Title = "Move Mouse Pointer", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Move the mouse cursor to the specified screen coordinates, or to a point of a capture's image with its captureId, without clicking. Useful for hovering over elements to trigger tooltips or hover states." +
                 " Pass windowHandle with the window you mean; the same checks as for mouse_click apply (TargetOccluded, BlockedByModal, TargetIsAgentHost, MouseInUse); a pointer that does not get to the point is CursorClamped." + GuardNote)]
    public async Task<MouseMoveResult> MouseMove(
        [Description(XDescription)]
        int x,
        [Description(YDescription)]
        int y,
        [Description(MouseWindowHandleDescription)]
        long? windowHandle = null,
        [Description(WindowTargeting.InputWindowDescription)]
        WindowSelector? window = null,
        [Description(AllowHostTargetDescription)]
        bool allowHostTarget = false,
        [Description(ReleaseHeldModifiersDescription)]
        bool releaseHeldModifiers = false,
        [Description(SpaceDescription)]
        CoordinateSpace? space = null,
        [Description(CaptureIdDescription)]
        string? captureId = null,
        McpServer? server = null,
        CancellationToken cancellationToken = default)
    {
        var point = Point(x, y, space, captureId, windowHandle, window, allowHostTarget);
        if (point.Failure is { } failure)
        {
            return new MouseMoveResult(false, x, y, failure.Error, failure.ErrorCode) { Requested = point.Requested };
        }

        var confirmed = await ConfirmAsync(server, [point.Target], new HostInput("mouse_move", $"move the pointer to ({point.X}, {point.Y})"), cancellationToken)
            .ConfigureAwait(false);
        return Echo(_inputService.MoveMouse(point.X, point.Y, confirmed.Apply(point.Target), releaseHeldModifiers, cancellationToken),
            point.Requested);
    }

    [McpServerTool(Name = "scroll", Title = "Scroll", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Turn the mouse wheel over a window to scroll it: deltaY notches down (negative: up) and deltaX notches right " +
                 "(negative: left); one notch usually scrolls 3 lines. Pass windowHandle. Without x and y the wheel turns at the " +
                 "centre of that window's client area; to scroll one list or pane, pass a point inside it (the centre of its bounds " +
                 "from get_ui_elements). The pointer moves to the point and the notches are sent with it in one batch. Windows " +
                 "sends the wheel to the window under the pointer; when the user turned 'Scroll inactive windows' off it goes to " +
                 "the focused window, so scroll is then refused unless the window at the point is in front (WheelFollowsFocus): " +
                 "call focus_window first; even then the wheel reaches the control with the keyboard focus, not the one at the " +
                 "point, so click into the content first. The wheel over a combo box, slider or number box changes its value, so point at the " +
                 "content, not at such a control. To see whether the content moved, read it again (get_ui_elements, a capture)." +
                 " The same checks as for mouse_click apply (TargetOccluded, BlockedByModal, TargetIsAgentHost, CursorNotAtPoint, MouseInUse, CursorClamped)." +
                 GuardNote)]
    public async Task<ScrollResult> Scroll(
        [Description(MouseWindowHandleDescription)]
        long? windowHandle = null,
        [Description(WindowTargeting.InputWindowDescription)]
        WindowSelector? window = null,
        [Description(XDescription + ", together with y. Default: the centre of windowHandle's client area")]
        int? x = null,
        [Description(YDescription + ", together with x. Default: the centre of windowHandle's client area")]
        int? y = null,
        [Description("Vertical wheel notches: positive scrolls down, negative scrolls up, at most 100 either way. Default: 0")]
        int deltaY = 0,
        [Description("Horizontal wheel notches: positive scrolls right, negative scrolls left, at most 100 either way. Default: 0")]
        int deltaX = 0,
        [Description(ScrollModifiersDescription)]
        MouseModifier[]? modifiers = null,
        [Description(AllowHostTargetDescription)]
        bool allowHostTarget = false,
        [Description(ReleaseHeldModifiersDescription)]
        bool releaseHeldModifiers = false,
        [Description(SpaceDescription)]
        CoordinateSpace? space = null,
        [Description(CaptureIdDescription)]
        string? captureId = null,
        McpServer? server = null,
        CancellationToken cancellationToken = default)
    {
        if (x.HasValue != y.HasValue)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                "Pass both x and y, or neither (then the wheel turns at the centre of windowHandle's client area). Nothing was scrolled.");
        }

        const int Max = InputSimulationService.MaxScrollNotches;
        if ((deltaY == 0 && deltaX == 0) || deltaY is < -Max or > Max || deltaX is < -Max or > Max)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                $"deltaY and deltaX must be between -{InputSimulationService.MaxScrollNotches} and {InputSimulationService.MaxScrollNotches}, " +
                $"and not both 0 (got deltaY {deltaY}, deltaX {deltaX}). Nothing was scrolled.");
        }

        if (x is { } pointX && y is { } pointY)
        {
            var point = Point(pointX, pointY, space, captureId, windowHandle, window, allowHostTarget);
            if (point.Failure is { } failure)
            {
                return new ScrollResult(false, pointX, pointY, deltaY, deltaX, failure.Error, failure.ErrorCode) { Requested = point.Requested };
            }

            var confirmedAtPoint = await ConfirmAsync(server, [point.Target],
                new HostInput("scroll", $"{Notches(deltaY, deltaX)} at ({point.X}, {point.Y}){With(modifiers)}",
                    NotAllowed: HeldAround(modifiers, "the wheel")), cancellationToken).ConfigureAwait(false);
            return Echo(_inputService.Scroll(point.X, point.Y, deltaY, deltaX, modifiers ?? [], confirmedAtPoint.Apply(point.Target),
                releaseHeldModifiers, cancellationToken), point.Requested);
        }

        if ((space != null && space != CoordinateSpace.Screen) || captureId != null)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                "space and captureId convert a point: pass x and y with them, or leave them out to scroll at the centre of " +
                "windowHandle's client area. Nothing was scrolled.");
        }

        // Without a point the wheel turns at the centre of a named window; a bare {"foreground": true} names none
        var target = Target(windowHandle, window, allowHostTarget);
        if (!target.HasWindow)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                "Pass windowHandle or a window selector that names a window (the wheel turns at the centre of its client area), or " +
                "x and y. {\"foreground\": true} alone names no window here. Nothing was scrolled.");
        }

        var confirmed = await ConfirmAsync(server, [target], new HostInput("scroll", $"{Notches(deltaY, deltaX)} at the centre of the window{With(modifiers)}",
                NotAllowed: HeldAround(modifiers, "the wheel")),
            cancellationToken).ConfigureAwait(false);
        return _inputService.Scroll(null, null, deltaY, deltaX, modifiers ?? [], confirmed.Apply(target), releaseHeldModifiers, cancellationToken);
    }

    [McpServerTool(Name = "type_text", Title = "Type Text", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Type text by simulating Unicode keyboard input (any language), or paste it (method)." + KeyboardTargetNote +
                 " The foreground window is checked again every 64 characters: if another window comes to the front, typing stops with " +
                 "TargetLostFocus and charactersTyped says how much was typed. Refused while a menu is open (TargetInMenuMode)." +
                 " Cancelling the request, or a pause, stops typing between batches. Typing takes at most 5000 characters, " +
                 "a paste 1,000,000 (TextTooLong). The result has the text's length, never the text." + TakeoverNote)]
    [ToolResultPayload(typeof(TypeTextResult))]
    public async Task<CallToolResult> TypeText(
        [Description("The text to type")]
        string text,
        [Description("Delay between keystrokes in milliseconds (clamped to 0-100, default 0). Use for visible typing effect.")]
        int delayMs = 0,
        [Description("What line breaks and tabs do when typed; required when typed text has any. 'unicode': typed as characters, no " +
                     "Enter or Tab key (editors insert them). 'keys': Enter and Tab (can send a chat message or submit a " +
                     "form). 'shiftEnter': Shift+Enter (a new line in chat apps), tabs as characters. A paste pastes them as " +
                     "they are. Default: none")]
        TextControlChars? controlChars = null,
        [Description("'unicode': type Unicode characters. 'keys': type with the keys of the window's keyboard layout, for " +
                     "remote desktops and VMs that drop Unicode. 'paste': put the text on the clipboard, press Ctrl+V and put " +
                     "the clipboard's text back (fast, no autocomplete; never into terminals; ClipboardUnavailable when the " +
                     "clipboard holds more than plain text). 'auto': paste text over 200 characters when it can, else type " +
                     "unicode. Default: 'auto'")]
        TextInputMethod method = TextInputMethod.Auto,
        [Description(KeyboardWindowHandleDescription)]
        long? windowHandle = null,
        [Description(WindowTargeting.InputWindowDescription)]
        WindowSelector? window = null,
        [Description(AllowHostTargetDescription)]
        bool allowHostTarget = false,
        [Description(ReleaseHeldModifiersDescription)]
        bool releaseHeldModifiers = false,
        [Description(ActionObservation.ObserveDescription)]
        ObserveMode observe = ObserveMode.None,
        McpServer? server = null,
        CancellationToken cancellationToken = default)
    {
        ActionObservation.Check(_desktopState, observe, NothingSent);
        delayMs = Math.Clamp(delayMs, 0, 100);
        var target = Target(windowHandle, window, allowHostTarget);
        target = (await ConfirmAsync(server, [target], 
            new HostInput("type_text", Content: () => _inputService.PreviewText(text, delayMs, controlChars, HostMethod(method), target)),
            cancellationToken).ConfigureAwait(false)).Apply(target);

        // Text to the agent's host is typed, never pasted: the question shows what is typed, and a paste could put in other text
        if (target.ConfirmedHost != null)
        {
            method = HostMethod(method);
        }
        var before = await ActionObservation.BeforeAsync(observe, target.WindowHandle, _desktopState, cancellationToken).ConfigureAwait(false);
        var result = await _inputService.TypeTextAsync(text, delayMs, target, releaseHeldModifiers, controlChars, method, cancellationToken)
            .ConfigureAwait(false);
        NoteDialog(result.ReceivingWindow, result.SentToDialogInFront);
        return await ActionObservation.ResultAsync(result, result.Success, Acted(target, result.ReceivingWindow, result.SentToDialogInFront),
            ActionObservation.RefusesWindow(result.ErrorCode.ToString()), observe, (typed, observed) => typed with { Observed = observed },
            _desktopState, _windowService, cancellationToken, Attempted(before, result.ErrorCode.ToString(), result.SentToDialogInFront), (typed, changes) => typed with { Changes = changes }).ConfigureAwait(false);
    }

    [McpServerTool(Name = "send_keys", Title = "Send Keys", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Send keys and key combinations (syntax under keys). Examples: '^c' (Ctrl+C), '{TAB}', '{DOWN 3}{ENTER}'." + KeyboardTargetNote +
                 " At most 5000 keys (TextTooLong); the window is checked again every 64 key-downs." +
                 " Chords that close, quit or lock (closing a window or tab, quitting an app, Task Manager) are refused without windowHandle (DestructiveChordNeedsTarget)." +
                 " Win+R and Win+X (Run, the power-user menu) are refused always (DestructiveChordNeedsTarget): start programs with launch_application." +
                 " A chord that hands the keyboard to another window (Alt+Tab, Alt+Esc, Ctrl+Esc, the Windows key, Alt+Space, or a closing chord) must be the last key: keys after it are refused (KeysAfterFocusChange), so send them in a new call." +
                 " Never send keys that close, quit, submit or delete to a window you have not targeted. To close a window, use close_window, not keys." +
                 " The user's pause hotkey chord is refused (PauseChordNotAllowed)." +
                 " A paste (^v, +{INSERT}) is sent only when the clipboard holds what set_clipboard put there, your own copy, or content the user let get_clipboard read; otherwise, and for content marked private, it is refused (PasteNotAllowed)." +
                 " Keys that copy and then paste (^c^v) are refused too (PasteNotAllowed): send the copy and the paste in separate calls.")]
    [ToolResultPayload(typeof(SendKeysResult))]
    public async Task<CallToolResult> SendKeys(
        [Description("Keys to send. Characters type themselves on the window's keyboard layout. ^ Ctrl, % Alt, + Shift, # Win " +
                     "hold for the next key or (group): '^s', '+(abc)'. {NAME} is a key (ENTER, TAB, ESC, BACKSPACE, DELETE, UP, " +
                     "DOWN, LEFT, RIGHT, HOME, END, PGUP, PGDN, F1-F24, NUMPAD0-9, WIN, APPS, VOLUME_MUTE...), {NAME n} presses it " +
                     "n times (1-100), {SHIFT down}...{SHIFT up} holds it. ~ is Enter. Type + ^ % # ~ ( ) { } as {+} {^} {%} {#} " +
                     "{~} {(} {)} {{} {}}: '100{%}'.")]
        string keys,
        [Description(KeyboardWindowHandleDescription)]
        long? windowHandle = null,
        [Description(WindowTargeting.InputWindowDescription)]
        WindowSelector? window = null,
        [Description(AllowHostTargetDescription)]
        bool allowHostTarget = false,
        [Description(ReleaseHeldModifiersDescription)]
        bool releaseHeldModifiers = false,
        [Description(ActionObservation.ObserveDescription)]
        ObserveMode observe = ObserveMode.None,
        [Description("Milliseconds between keys, each press of {NAME n} counting (clamped to 0-500, default 0; more than 10000 ms in all is InvalidArguments). " +
                     "For apps that drop fast keys.")]
        int delayMs = 0,
        McpServer? server = null,
        CancellationToken cancellationToken = default)
    {
        ActionObservation.Check(_desktopState, observe, NothingSent);
        delayMs = Math.Clamp(delayMs, 0, InputSimulationService.MaxSendKeysDelayMs);
        var target = Target(windowHandle, window, allowHostTarget);
        target = (await ConfirmAsync(server, [target], 
            new HostInput("send_keys", Content: () => _inputService.PreviewSendKeys(keys, target)), cancellationToken)
            .ConfigureAwait(false)).Apply(target);
        var before = await ActionObservation.BeforeAsync(observe, target.WindowHandle, _desktopState, cancellationToken).ConfigureAwait(false);
        var result = await _inputService.SendKeysAsync(keys, target, releaseHeldModifiers, delayMs, cancellationToken).ConfigureAwait(false);
        NoteDialog(result.ReceivingWindow, result.SentToDialogInFront);
        return await ActionObservation.ResultAsync(result, result.Success, Acted(target, result.ReceivingWindow, result.SentToDialogInFront),
            ActionObservation.RefusesWindow(result.ErrorCode.ToString()), observe, (sent, observed) => sent with { Observed = observed },
            _desktopState, _windowService, cancellationToken, Attempted(before, result.ErrorCode.ToString(), result.SentToDialogInFront), (sent, changes) => sent with { Changes = changes }).ConfigureAwait(false);
    }

    [McpServerTool(Name = "press_keys", Title = "Press Keys", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Press keys by name: a chord such as 'ctrl+shift+t' (or ['ctrl','shift','t']), or a sequence such as 'tab*3 enter' " +
                 "or 'ctrl+a delete'. Every key is released before the call returns; holdMs keeps a chord down within the call." +
                 KeyboardTargetNote +
                 " As for send_keys: chords that close, quit or lock need windowHandle and win+r and win+x are refused (DestructiveChordNeedsTarget), a chord that " +
                 "hands the keyboard to another window (alt+tab, win, alt+space) must be the last (KeysAfterFocusChange), the " +
                 "user's pause hotkey is refused (PauseChordNotAllowed) and a paste follows the paste rule (PasteNotAllowed). To " +
                 "close a window, use close_window. Windows never lets injected keys press Ctrl+Alt+Del or lock the session.")]
    [ToolResultPayload(typeof(SendKeysResult))]
    public async Task<CallToolResult> PressKeys(
        [Description("A chord of names joined by '+' (modifiers ctrl, shift, alt, win, then one key), or chords separated by " +
                     "spaces, each optionally '*n' (n presses, 1-100); or an array: one chord (['ctrl','shift','t']) or a sequence " +
                     "(['ctrl+a','delete']). Keys: enter, tab, esc, space, backspace, delete, up, down, left, right, home, end, " +
                     "pgup, pgdn, f1-f24, oem_plus, oem_minus, oem_comma, oem_period, oem_1-oem_8, oem_102, abnt_c1, abnt_c2 (VK_OEM " +
                     "and ABNT keys, placed by the layout) and send_keys' " +
                     "other names, or one character (a letter or digit is its key, so 'ctrl+1' " +
                     "works on any layout); write + , * as plus, comma, star.")]
        KeyList keys,
        [Description("How often to press the whole sequence, 1-100 (at most 200 presses in all). Default: 1")]
        int repeat = 1,
        [Description("Milliseconds each chord's keys stay down before they are released, 0-5000. Default: 0")]
        int holdMs = 0,
        [Description("Milliseconds between presses, 0-1000 (default 0: one batch). presses x (holdMs + delayBetweenMs) is at most 10000")]
        int delayBetweenMs = 0,
        [Description(KeyboardWindowHandleDescription)]
        long? windowHandle = null,
        [Description(WindowTargeting.InputWindowDescription)]
        WindowSelector? window = null,
        [Description(AllowHostTargetDescription)]
        bool allowHostTarget = false,
        [Description(ReleaseHeldModifiersDescription)]
        bool releaseHeldModifiers = false,
        [Description(ActionObservation.ObserveDescription)]
        ObserveMode observe = ObserveMode.None,
        McpServer? server = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (repeat is < 1 or > PressKeysParser.MaxRepeat || holdMs is < 0 or > InputSimulationService.MaxPressKeysHoldMs ||
            delayBetweenMs is < 0 or > InputSimulationService.MaxPressKeysDelayMs)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                $"repeat must be 1 to {PressKeysParser.MaxRepeat}, holdMs 0 to {InputSimulationService.MaxPressKeysHoldMs} and " +
                $"delayBetweenMs 0 to {InputSimulationService.MaxPressKeysDelayMs} (got {repeat}, {holdMs}, {delayBetweenMs}). {NothingSent}");
        }

        ActionObservation.Check(_desktopState, observe, NothingSent);
        var target = Target(windowHandle, window, allowHostTarget);
        target = (await ConfirmAsync(server, [target],
            new HostInput("press_keys", Content: () => _inputService.PreviewPressKeys(keys, repeat, target)),
            cancellationToken).ConfigureAwait(false)).Apply(target);
        var before = await ActionObservation.BeforeAsync(observe, target.WindowHandle, _desktopState, cancellationToken).ConfigureAwait(false);
        SendKeysResult result;
        try
        {
            result = await _inputService.PressKeysAsync(keys, repeat, holdMs, delayBetweenMs, target, releaseHeldModifiers, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ArgumentException ex) when (ex is not ArgumentOutOfRangeException)
        {
            // The presses would take too long
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode, $"{ex.Message} {NothingSent}");
        }

        NoteDialog(result.ReceivingWindow, result.SentToDialogInFront);
        return await ActionObservation.ResultAsync(result, result.Success, Acted(target, result.ReceivingWindow, result.SentToDialogInFront),
            ActionObservation.RefusesWindow(result.ErrorCode.ToString()), observe, (pressed, observed) => pressed with { Observed = observed },
            _desktopState, _windowService, cancellationToken, Attempted(before, result.ErrorCode.ToString(), result.SentToDialogInFront), (pressed, changes) => pressed with { Changes = changes }).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the user before allowHostTarget sends <paramref name="input"/> to the agent's own host window among
    /// <paramref name="targets"/> (nothing is asked otherwise), before the input service takes the input gate.
    /// </summary>
    /// <exception cref="ToolErrorException">ConfirmationRequired or ConfirmationDeclined: nothing is sent.</exception>
    private Task<HostConfirmation> ConfirmAsync(McpServer? server, IReadOnlyList<InputTarget> targets, HostInput input,
        CancellationToken cancellationToken) =>
        _hostConfirmation.ConfirmAsync(server, targets, input, cancellationToken);

    /// <summary>
    /// type_text's method for the agent's host window: auto types there (it would paste long text), and an explicit paste is
    /// left as it is, so the question refuses it (PasteNotAllowed).
    /// </summary>
    private static TextInputMethod HostMethod(TextInputMethod method) => method == TextInputMethod.Auto ? TextInputMethod.Unicode : method;

    /// <summary>A click as the user's question names it: "a double primary click".</summary>
    private static string ClickName(MouseButton button, int clickCount) =>
        $"{clickCount switch { 2 => "a double", 3 => "a triple", _ => "a" }} {ToolEnum<MouseButton>.Name(button)} click";

    /// <summary>
    /// The modifier keys held around mouse input, as what of it may not go to the agent's host ("the modifier key ctrl held
    /// around the click"); null without any. A chord with a click or the wheel does things the question cannot explain.
    /// </summary>
    private static string? HeldAround(MouseModifier[]? modifiers, string what) =>
        modifiers is { Length: > 0 }
            ? $"the modifier key {string.Join("+", modifiers.Distinct().Select(ToolEnum<MouseModifier>.Name))} held around {what}"
            : null;

    /// <summary>The modifier keys held, for the question: " with ctrl+shift", or nothing.</summary>
    private static string With(MouseModifier[]? modifiers) =>
        modifiers is { Length: > 0 } ? $" with {string.Join("+", modifiers.Distinct().Select(ToolEnum<MouseModifier>.Name))}" : string.Empty;

    /// <summary>The wheel's turn, for the question: "3 notches down", "2 notches down and 1 notch left".</summary>
    private static string Notches(int deltaY, int deltaX)
    {
        static string Of(int count, string way) => $"{Math.Abs(count)} notch{(Math.Abs(count) == 1 ? string.Empty : "es")} {way}";
        var parts = new List<string>();
        if (deltaY != 0)
        {
            parts.Add(Of(deltaY, deltaY > 0 ? "down" : "up"));
        }

        if (deltaX != 0)
        {
            parts.Add(Of(deltaX, deltaX > 0 ? "right" : "left"));
        }

        return string.Join(" and ", parts);
    }

    /// <summary>
    /// The click's tool result, with observe (roadmap M3.F32) get_desktop_state's observation of the window it was for after
    /// it (<see cref="ActionObservation"/>).
    /// </summary>
    private Task<CallToolResult> ObserveAsync(ClickResult result, InputTarget target, ObserveMode observe, CancellationToken cancellationToken,
        ObservationBaseline? before = null) =>
        ActionObservation.ResultAsync(result, result.Success, Acted(target, result.ReceivingWindow),
            ActionObservation.RefusesWindow(result.ErrorCode.ToString()), observe, (clicked, observed) => clicked with { Observed = observed },
            _desktopState, _windowService, cancellationToken, ActionObservation.Attempted(before, result.ErrorCode.ToString()), (clicked, changes) => clicked with { Changes = changes });

    /// <summary>
    /// The window the input was for, to observe after it: the target window, else the window it went to (the window at the
    /// point, or the window in front for keys); zero when neither is known.
    /// </summary>
    private static long Acted(InputTarget target, WindowSummary? receiving) =>
        target.WindowHandle is { } named ? (long)named : receiving?.Handle ?? 0;

    /// <summary>
    /// The window keys were for, to observe after them: as <see cref="Acted(InputTarget, WindowSummary?)"/>, but the dialog of
    /// the target's application they went to when they did (<paramref name="sentToDialog"/>, roadmap M7.11): what the keys
    /// did is to be seen there, not in the target behind it.
    /// </summary>
    private static long Acted(InputTarget target, WindowSummary? receiving, bool sentToDialog) =>
        sentToDialog && receiving != null ? receiving.Handle : Acted(target, receiving);

    /// <summary>
    /// Tells the run_steps run this call is a step of, if any, that its input went to a dialog of the target's application
    /// in front of the target (<paramref name="sentToDialog"/>), so the run's own observe does not report the window behind
    /// the dialog as unchanged (roadmap M7.13).
    /// </summary>
    private static void NoteDialog(WindowSummary? receiving, bool sentToDialog)
    {
        if (sentToDialog)
        {
            DialogInputScope.Note(receiving);
        }
    }

    /// <summary>
    /// observe 'changes' after keys: <see cref="ActionObservation.Attempted"/>'s baseline, without its state when the keys
    /// went to a dialog of the target's application in front of the target (<paramref name="sentToDialog"/>). The read
    /// before the keys was of the target, so there is no comparison: changed is null and observed is the dialog after the
    /// keys, never a changed false from the window the keys did not go to.
    /// </summary>
    private static ObservationBaseline? Attempted(ObservationBaseline? before, string? errorCode, bool sentToDialog) =>
        ActionObservation.Attempted(before, errorCode) is { State: not null } && sentToDialog
            ? new ObservationBaseline(null, SentToDialogNotCompared)
            : ActionObservation.Attempted(before, errorCode);

    private const string SentToDialogNotCompared =
        "changed is null: the input went to a dialog of the same application that was in front of the window read before " +
        "the action (receivingWindow), so there is nothing to compare.";

    /// <summary>The result with the point as the call gave it, when that was not a screen point.</summary>
    private static ClickResult Echo(ClickResult result, RequestedPoint? requested) =>
        requested == null ? result : result with { Requested = requested };

    /// <inheritdoc cref="Echo(ClickResult, RequestedPoint?)"/>
    private static MouseMoveResult Echo(MouseMoveResult result, RequestedPoint? requested) =>
        requested == null ? result : result with { Requested = requested };

    /// <inheritdoc cref="Echo(ClickResult, RequestedPoint?)"/>
    private static ScrollResult Echo(ScrollResult result, RequestedPoint? requested) =>
        requested == null ? result : result with { Requested = requested };

    /// <summary>A mouse point converted to the screen with its target, or why it could not be converted.</summary>
    /// <param name="X">The screen point; the given point when it could not be converted.</param>
    /// <param name="Y">See <paramref name="X"/>.</param>
    /// <param name="Target">The input's target, with the point's recheck.</param>
    /// <param name="Requested">The point as given, when it was not a screen point.</param>
    /// <param name="Failure">Why it could not be converted (nothing is sent), or null.</param>
    private sealed record MousePoint(int X, int Y, InputTarget Target, RequestedPoint? Requested, PointResolution? Failure);

    /// <summary>
    /// The screen point and target of a mouse call (roadmap M3.11). A screen point is sent as given. A window or client
    /// point is converted from the target window's rectangle or client area. An image point is converted through its
    /// capture's imageToScreen, and a window capture's window becomes the target: the call's own target must be that
    /// window, and a target the capture supplied never lifts the host guard (allowHostTarget needs the window named by
    /// its handle, as always). The converted point carries a recheck the input guard runs inside the input gate, so it is
    /// checked exactly as a screen point is, and refused (StaleCapture) when what it was measured on changed meanwhile.
    /// </summary>
    /// <exception cref="ToolErrorException">
    /// InvalidArguments: image without captureId, a captureId with another space, window or client without a window, or an
    /// image point of one window with another window as target. Nothing is sent.
    /// </exception>
    private MousePoint Point(int x, int y, CoordinateSpace? space, string? captureId, long? windowHandle, WindowSelector? window,
        bool allowHostTarget)
    {
        var effective = EffectiveSpace(space, captureId);
        return Point(x, y, effective, captureId, Target(windowHandle, window, allowHostTarget));
    }

    /// <summary>The space x and y are in: <paramref name="space"/>, else image with a captureId, else screen.</summary>
    /// <exception cref="ToolErrorException">InvalidArguments: a captureId with another space, or image without a captureId.</exception>
    private static CoordinateSpace EffectiveSpace(CoordinateSpace? space, string? captureId)
    {
        var effective = space ?? (captureId != null ? CoordinateSpace.Image : CoordinateSpace.Screen);
        if (captureId != null && effective != CoordinateSpace.Image)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                $"captureId names an image, so x and y must be image pixels: pass space 'image' (or leave space out), not " +
                $"'{ToolEnum<CoordinateSpace>.Name(effective)}'. Nothing was sent.");
        }

        if (effective == CoordinateSpace.Image && string.IsNullOrWhiteSpace(captureId))
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                "space 'image' needs captureId: the captureId of the capture whose image x and y were measured on. Nothing was sent.");
        }

        return effective;
    }

    /// <summary>The point converted to the screen against an already resolved <paramref name="target"/> (see above).</summary>
    private MousePoint Point(int x, int y, CoordinateSpace effective, string? captureId, InputTarget target)
    {
        if (effective == CoordinateSpace.Screen)
        {
            return new MousePoint(x, y, target, null, null);
        }

        var spaceName = ToolEnum<CoordinateSpace>.Name(effective);
        var requested = new RequestedPoint(x, y, spaceName, effective == CoordinateSpace.Image ? captureId : null);
        var coordinates = _coordinates;

        PointResolution point;
        if (effective == CoordinateSpace.Image)
        {
            point = coordinates.FromImage(captureId!, x, y);
            if (point is { Resolved: true, CapturedWindow: { } captured })
            {
                if (target.HasWindow && target.WindowHandle != captured)
                {
                    throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                        $"Capture {captureId} is of window {(long)captured}, but the call names window {(long)target.WindowHandle!.Value}: " +
                        "a point of one window's image is never sent to another. Leave windowHandle and window out (the captured " +
                        "window is the target), or capture the window you mean. Nothing was sent.");
                }

                if (!target.HasWindow)
                {
                    target = InputTarget.Window(captured);
                }
            }
        }
        else
        {
            if (target.WindowHandle is not { } handle)
            {
                throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                    $"space '{spaceName}' is relative to a window: pass windowHandle, or a window selector that names one " +
                    "({\"foreground\": true} alone names none). Nothing was sent.");
            }

            point = coordinates.FromWindow(effective, handle, x, y);
        }

        return point.Resolved
            ? new MousePoint(point.X, point.Y, target with { PointRecheck = point.Recheck }, requested, null)
            : new MousePoint(x, y, target, requested, point);
    }

    /// <summary>
    /// The input's target: windowHandle, or the window selector resolved to one window (roadmap M2.4), before the input
    /// service takes the input gate. The resolved window is passed exactly as a windowHandle would be, so the input guard,
    /// the host guard and the target policy check it as they check any windowHandle.
    /// </summary>
    /// <remarks>
    /// The guard's rules for a window the caller chose do not take a selector that chose nothing: a bare
    /// <c>{"foreground": true}</c> is the implicit target (whatever is in front) under another name, so it is passed as no
    /// windowHandle, and destructive chords and the host rule still apply to it as without windowHandle. allowHostTarget
    /// lifts the host guard only for a window named by its handle (windowHandle or window.handle): a selector that finds
    /// windows by name could resolve to the agent's own terminal without the caller ever seeing it. A selector's window is
    /// checked against it again inside the input gate (<see cref="InputTarget.SelectorRecheck"/>), as the window tools do.
    /// </remarks>
    /// <exception cref="ToolErrorException">
    /// Both were given, allowHostTarget came with a selector that names no handle, or the selector names no single window;
    /// nothing is sent.
    /// </exception>
    private InputTarget Target(long? windowHandle, WindowSelector? window, bool allowHostTarget)
    {
        if (windowHandle == null && WindowTargeting.IsBareForeground(window))
            return new InputTarget(null, allowHostTarget);

        if (windowHandle == null && allowHostTarget && window is { Handle: null })
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                "allowHostTarget lifts the guard on the agent's own terminal or chat window only for a window named by its handle " +
                "(windowHandle, or window.handle), not for a selector that finds windows by name. Find the window with find_windows " +
                "and pass its handle, only when the user explicitly asked for input there. Nothing was sent.");
        }

        var handle = WindowTargeting.Optional(_windowService, windowHandle, window, "windowHandle");
        if (handle is not { } resolved || window == null || _windowService is not { } windows)
            return new InputTarget(handle, allowHostTarget);

        // The selector is checked again inside the gate, by the input guard, as the window tools check theirs
        return new InputTarget(handle, allowHostTarget)
        {
            SelectorRecheck = () => WindowTargeting.Recheck(windows, window, resolved) is { } refusal
                ? new SelectorRefusal(refusal.ErrorCode, refusal.Error)
                : null
        };
    }
}
