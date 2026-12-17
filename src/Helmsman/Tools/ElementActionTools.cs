using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Helmsman.Infrastructure;
using Helmsman.Models;
using Helmsman.Services;
using Helmsman.Services.Interfaces;

namespace Helmsman.Tools;

/// <summary>element_action (roadmap M3.6): pattern-first actions on a UI element, with its state before and after.</summary>
[McpServerToolType]
public partial class ElementActionTools
{
    private const int MinTimeoutMs = 1000;
    private const int MaxTimeoutMs = 30000;
    private const int DefaultTimeoutMs = 5000;

    /// <summary>The least time left in the call for ElementNotFound's candidates to be looked for.</summary>
    private static readonly TimeSpan MinCandidatesTime = TimeSpan.FromMilliseconds(250);

    /// <summary>The most elements each of the two reads for ElementNotFound's candidates returns (the element search's own limit).</summary>
    private const int CandidatesRead = 100;

    /// <summary>The most time the look for ElementNotFound's candidates takes.</summary>
    private static readonly TimeSpan MaxCandidatesTime = TimeSpan.FromSeconds(2);

    private readonly IElementActionService _actions;
    private readonly IElementSearchService _search;
    private readonly IElementRegistry _registry;
    private readonly IHostTargetConfirmation _hostConfirmation;
    private readonly IWindowService? _windowService;
    private readonly IDesktopStateService? _desktopState;
    private readonly IMenuPathService? _menuPaths;

    /// <param name="actions">Acts on the element.</param>
    /// <param name="search">Resolves window and element criteria to one element, as find_ui_elements searches.</param>
    /// <param name="registry">Tells which window a ref belongs to.</param>
    /// <param name="hostConfirmation">Asks the user before allowHostTarget acts on the agent's own host window.</param>
    /// <param name="windowService">Resolves the window selector; the server always passes it.</param>
    /// <param name="desktopState">get_desktop_state's observation, for observe (roadmap M3.12); the server always passes it.</param>
    /// <param name="menuPaths">Carries out menu_path (roadmap M3.5); the server always passes it.</param>
    public ElementActionTools(
        IElementActionService actions, IElementSearchService search, IElementRegistry registry, IHostTargetConfirmation hostConfirmation,
        IWindowService? windowService = null, IDesktopStateService? desktopState = null, IMenuPathService? menuPaths = null)
    {
        _actions = actions;
        _search = search;
        _registry = registry;
        _hostConfirmation = hostConfirmation ?? throw new ArgumentNullException(nameof(hostConfirmation));
        _windowService = windowService;
        _desktopState = desktopState;
        _menuPaths = menuPaths;
    }

    [McpServerTool(Name = "element_action", Title = "Act on UI Element", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Act on one UI element through UI Automation patterns, without moving the mouse or needing the window in front: " +
                 "invoke, click, toggle, set_value, append_text, select, add_to_selection, remove_from_selection, expand, collapse, " +
                 "scroll_into_view, scroll, set_range_value, realize, focus; double_click and right_click are guarded mouse clicks; " +
                 "window_close, window_minimize and window_maximize are for windows inside an application (a top-level window: " +
                 "close_window, set_window_state); menu_path opens the menu path in value, such as 'File>Save As' (each item " +
                 "expanded, the last invoked, through the submenus they open), from the window or a menu bar's or open menu's ref. " +
                 "Name the element by ref (from find_ui_elements or get_ui_elements), or by handle " +
                 "or window plus name, automationId, controlType or className (in its open menus and dialogs too while its app is " +
                 "in front: scope), which must match exactly one element (else AmbiguousElement or ElementNotFound; OperationTimedOut " +
                 "when the search did not finish). Returns method, before and after (value, toggle, expand and selection " +
                 "state, name, enabled), outcomeVerified and openedPopup (a window of the app that appeared). A disabled or " +
                 "offscreen element is refused (ElementNotEnabled, ElementOffscreen: use scroll_into_view); an element without the " +
                 "pattern is PatternNotSupported unless fallback mouse allows a guarded click. An action that waits for a dialog it " +
                 "opened returns status InvokedPendingModal with openedPopup: answer the dialog. realize makes an item of a virtualized " +
                 "list real and scrolls it into view; by criteria it also finds items the list has not realized (maxScrolls: by " +
                 "scrolling the list). A password field's value is never " +
                 "read or returned. Refused, with nothing done, for apps the user's policy denies, also their elements inside another " +
                 "app's window (TargetDeniedByPolicy), the " +
                 "agent's own host window (TargetIsAgentHost), elevated apps (TargetElevated), a window a modal dialog blocks " +
                 "(BlockedByModal), and while input is paused (PausedByUser: stop and ask the user, never try to resume). " +
                 "observe 'state' adds get_desktop_state's observation of the window after the action (observed), 'screenshot' " +
                 "also a capture of it as image content, 'changes' only what changed (changes).")]
    [ToolResultPayload(typeof(ElementActionResult))]
    public async Task<CallToolResult> ElementAction(
        [Description("What to do; the tool description says what each action does.")]
        ElementActionKind action,
        [Description("The element: a ref from an earlier read, such as 'w4120035e17'. A ref moved to a re-created element " +
                     "(refMoved) is refused with ElementStale until find_ui_elements returns that element again. Or leave it out and " +
                     "pass handle or window with element criteria (menu_path: or with none, to start from the window).")]
        string? @ref = null,
        [Description("Window handle (as integer) whose element the criteria name. Pass handle or window, with criteria, instead of ref.")]
        long? handle = null,
        [Description(WindowTargeting.WindowDescription)]
        WindowSelector? window = null,
        [Description("Element criteria, as find_ui_elements: the element's name, compared as nameMatch says. Logged as its " +
                     "length only.")]
        string? name = null,
        [Description("How name is compared: 'exact' (default), 'contains' or 'regex', as find_ui_elements.")]
        ElementNameMatch nameMatch = ElementNameMatch.Exact,
        [Description("Element criteria: the element's AutomationId.")]
        string? automationId = null,
        [Description("Element criteria: control type, or several separated by commas, e.g. 'Button' or 'Edit,ComboBox'.")]
        string? controlType = null,
        [Description("Element criteria: the element's class name.")]
        string? className = null,
        [Description(UIElementTools.CriteriaScopeDescription)]
        ElementSearchScope? scope = null,
        [Description("set_value and append_text: the text. set_range_value: the number (e.g. '42'). toggle: the state to reach, " +
                     "'on', 'off' or 'indeterminate' (up to two toggles); leave it out to toggle once. menu_path: the menu items " +
                     "separated by '>', e.g. 'File>Save As' (names ignore case and a trailing '...'). Logged as its length only; a password " +
                     "field's value is never read or returned.")]
        string? value = null,
        [Description("set_value and append_text: 'value' (default: the Value pattern, no keyboard input), 'type' (text fields " +
                     "only: focus the field, select all or go to the end, type the text, with every input check; for web and React " +
                     "inputs that ignore the Value pattern) or 'paste' (as type, but pasted from the clipboard, which it replaces; " +
                     "not for password fields).")]
        ElementValueMode mode = ElementValueMode.Value,
        [Description("scroll: which way. The element's Scroll pattern, or its nearest scrollable ancestor's, is used; the " +
                     "result's scroll has the percent and atEnd.")]
        ElementScrollDirection? direction = null,
        [Description("scroll: 'page' (default) or 'line'.")]
        ElementScrollAmount amount = ElementScrollAmount.Page,
        [Description("When no pattern does invoke, click or select: 'none' (default: PatternNotSupported, nothing is done) or " +
                     "'mouse' (bring the window to the front and send a guarded click at the element's click point; it moves " +
                     "the pointer and takes the foreground).")]
        ElementActionFallback fallback = ElementActionFallback.None,
        [Description("Allow acting on the agent's own host window (its terminal, editor or chat app). Works only with ref or " +
                     "handle (or window.handle); the server asks the user first, showing value whole (ConfirmationDeclined, " +
                     "ConfirmationRequired; over 300 characters: TextTooLong; mode paste: PasteNotAllowed). Use only when the user asked for it. Default: false")]
        bool allowHostTarget = false,
        [Description(MaxScrollsDescription)]
        int maxScrolls = 0,
        [Description(ListRefDescription)]
        string? listRef = null,
        [Description("How long the action may block, for example on a dialog it opened, and the bound of each read, in " +
                     "milliseconds (default: 5000, clamped to 1000-30000). realize with maxScrolls: the whole search.")]
        int timeoutMs = DefaultTimeoutMs,
        [Description("What to return about the desktop after the action: 'none' (default), 'state' (get_desktop_state's default " +
                     "observation of the element's window, or of the window in front once that closed, as observed; needs " +
                     "get_desktop_state to be served) or 'screenshot' (as state, plus a capture of that window as image content with " +
                     "a captureId; needs capture_window to be served too) or 'changes' (only what the action changed, as changes; changed false: nothing in the window changed shortly after).")]
        ObserveMode observe = ObserveMode.None,
        McpServer? server = null,
        CancellationToken cancellationToken = default)
    {
        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, MinTimeoutMs, MaxTimeoutMs));

        // The read before the action (observe 'changes') gets only what is left of the call's timeout
        var called = Stopwatch.StartNew();

        // The user's yes to acting on the agent's own host window, asked once the window is known (allowHostTarget)
        HostTargetApproval? confirmedHost = null;
        Task<HostTargetApproval?> ConfirmAsync(nint window, string? element) =>
            ConfirmHostAsync(server, window, allowHostTarget, action, mode, element, value, cancellationToken);

        // The request once its element is named by a ref: the one passed, or the one the criteria found
        ElementActionRequest RequestFor(string elementRef) =>
            new(elementRef, action, value, mode, direction, amount, fallback, allowHostTarget, timeout) { ConfirmedHost = confirmedHost };

        if (ElementActionService.ArgumentError(action, value, mode, direction, fallback) is { } argumentError)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode, argumentError + " Nothing was done.");
        }

        if (maxScrolls != 0 && (action != ElementActionKind.Realize || @ref != null))
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                "maxScrolls is for realize with element criteria (it scrolls the list to find the item), not for " +
                $"{(@ref != null ? "a ref, which names its element already" : ToolEnum<ElementActionKind>.Name(action))}. Nothing was done.");
        }

        string? scrollListRef = null;
        if (listRef != null)
        {
            if (maxScrolls <= 0)
            {
                throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                    "listRef names the list that realize scrolls with maxScrolls; pass maxScrolls too. Nothing was done.");
            }

            scrollListRef = ElementRefs.Require(listRef, "listRef", "Nothing was done.",
                "(find_ui_elements' virtualized.containers lists the window's lists)");
        }

        if (ObserveError(observe) is { } observeError)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode, observeError + " Nothing was done.");
        }

        var controlTypes = UIElementTools.ParseControlTypes(controlType);
        var hasCriteria = !string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(automationId) || controlTypes != null ||
                          !string.IsNullOrEmpty(className);
        if (UIElementTools.CriteriaScopeError(scope, @ref != null, hasWithinRef: false) is { } scopeError)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode, scopeError + " Nothing was done.");
        }

        if (@ref != null)
        {
            if (hasCriteria || handle != null || window != null)
            {
                throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                    "Pass either ref, or handle or window with element criteria (name, automationId, controlType, className), not " +
                    "both. Nothing was done.");
            }

            var normalized = ElementRefs.Require(@ref, "ref", "Nothing was done.");
            var lookup = _registry.Lookup(normalized);
            NoteWindow(lookup.WindowHandle);
            ObservationBaseline? before = null;
            if (lookup.Success)
            {
                confirmedHost = await ConfirmAsync(lookup.WindowHandle, Element(lookup)).ConfigureAwait(false);
                before = await ActionObservation.BeforeAsync(observe, lookup.WindowHandle, _desktopState, cancellationToken,
                    timeout - called.Elapsed).ConfigureAwait(false);
            }

            if (action == ElementActionKind.MenuPath)
            {
                // The ref's own window holds the path's first item; a ref the registry no longer knows names no window
                return await ObserveAsync(lookup.Success
                    ? await MenuPathAsync(lookup.WindowHandle, normalized, value, allowHostTarget, confirmedHost, timeout, scope: null, cancellationToken)
                        .ConfigureAwait(false)
                    : new ElementActionResult(false, "menu_path", normalized, Error: lookup.Error, ErrorCode: lookup.ErrorCode.ToString()),
                    observe, cancellationToken, before).ConfigureAwait(false);
            }

            return await ObserveAsync(await _actions.ActAsync(RequestFor(normalized), cancellationToken).ConfigureAwait(false),
                observe, cancellationToken, before, oneAct: true).ConfigureAwait(false);
        }

        var menuFromWindow = action == ElementActionKind.MenuPath && !hasCriteria && (handle != null || window != null);
        if (!hasCriteria && !menuFromWindow)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                "Name the element: pass ref, or handle or window with at least one of name, automationId, controlType and " +
                "className" + (action == ElementActionKind.MenuPath ? " (menu_path: or handle or window alone)" : string.Empty) +
                ". Nothing was done.");
        }

        if (allowHostTarget && handle == null && window is not { Handle: not null })
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                "allowHostTarget lifts the guard on the agent's own terminal or chat window only for a window named by its handle " +
                "(handle, or window.handle) or an element ref, not for a selector that finds windows by name. Nothing was done.");
        }

        if (menuFromWindow)
        {
            var menuWindow = WindowTargeting.Require(_windowService, handle, window);
            NoteWindow(menuWindow);
            confirmedHost = await ConfirmAsync(menuWindow, element: null).ConfigureAwait(false);
            var menuBefore = await ActionObservation.BeforeAsync(observe, menuWindow, _desktopState, cancellationToken,
                timeout - called.Elapsed).ConfigureAwait(false);
            return await ObserveAsync(
                await MenuPathAsync(menuWindow, startRef: null, value, allowHostTarget, confirmedHost, timeout, scope, cancellationToken)
                    .ConfigureAwait(false),
                observe, cancellationToken, menuBefore).ConfigureAwait(false);
        }

        if (nameMatch == ElementNameMatch.Regex && !string.IsNullOrEmpty(name) &&
            ElementCriteria.CompileNameRegex(name, out var regexError) == null)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode, regexError + " Nothing was done.");
        }

        var windowHandle = WindowTargeting.Require(_windowService, handle, window);
        if (scrollListRef != null && _registry.Lookup(scrollListRef) is { Success: true } listLookup && listLookup.WindowHandle != windowHandle)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                $"listRef {scrollListRef} is an element of another window ({listLookup.WindowHandle}), not of window {windowHandle} " +
                "that the criteria search. Nothing was done.");
        }

        var query = new ElementQuery(
            WindowHandle: windowHandle,
            Name: name,
            NameMatch: nameMatch,
            AutomationId: automationId,
            ControlTypes: controlTypes,
            ClassName: className,
            // An offscreen or disabled element is found, so the action can say what is wrong with it (or scroll it into view)
            VisibleOnly: false,
            EnabledOnly: false,
            MaxResults: 2,
            Detail: ElementDetail.Minimal,
            Timeout: timeout,
            Scope: scope)
        {
            // realize (roadmap M3.10): items the list has not realized are found too, through its ItemContainer pattern
            SearchVirtualized = action == ElementActionKind.Realize && FitsVirtualizedSearch(name, nameMatch, automationId),
            // The input guard checks the found element's window, and allowHostTarget may name the host's own popups
            IncludeHostPopups = true
        };
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var found = await FindOneAsync(query, action, cancellationToken).ConfigureAwait(false);
        if (found.Failure is { ErrorCode: nameof(UIElementErrorCode.ElementNotFound) } && action == ElementActionKind.Realize && maxScrolls > 0)
        {
            NoteWindow(windowHandle);
            confirmedHost = await ConfirmAsync(windowHandle, element: null).ConfigureAwait(false);
            var listBefore = await ActionObservation.BeforeAsync(observe, windowHandle, _desktopState, cancellationToken,
                timeout - stopwatch.Elapsed).ConfigureAwait(false);
            return await ObserveAsync(
                await RealizeByScrollingAsync(query, RequestFor, timeout, allowHostTarget, confirmedHost, Math.Min(maxScrolls, MaxScrollsLimit), scrollListRef,
                        stopwatch, found.Failure, cancellationToken)
                    .ConfigureAwait(false),
                observe, cancellationToken, listBefore).ConfigureAwait(false);
        }

        if (found.Failure is { } failure)
        {
            if (failure.ErrorCode == nameof(UIElementErrorCode.ElementNotFound))
            {
                failure = await WithCandidatesAsync(failure, query, timeout - stopwatch.Elapsed, cancellationToken).ConfigureAwait(false);
            }

            return await ObserveAsync(failure, observe, cancellationToken).ConfigureAwait(false);
        }

        NoteWindow(windowHandle);

        // The element the criteria found is in its own window (the one searched, or a popup of it)
        var foundLookup = _registry.Lookup(found.Ref!);
        var foundWindow = foundLookup.WindowHandle != nint.Zero ? foundLookup.WindowHandle : windowHandle;
        confirmedHost = await ConfirmAsync(foundWindow, Element(foundLookup)).ConfigureAwait(false);
        var foundBefore = await ActionObservation.BeforeAsync(observe, foundWindow, _desktopState, cancellationToken,
            timeout - stopwatch.Elapsed).ConfigureAwait(false);
        if (action == ElementActionKind.MenuPath)
        {
            // The element the criteria found holds the path's first item (a menu bar, an open menu), in its own window
            return await ObserveAsync(
                await MenuPathAsync(foundWindow, found.Ref, value, allowHostTarget, confirmedHost, timeout,
                        scope: null, cancellationToken)
                    .ConfigureAwait(false),
                observe, cancellationToken, foundBefore).ConfigureAwait(false);
        }

        return await ObserveAsync(await _actions.ActAsync(RequestFor(found.Ref!), cancellationToken).ConfigureAwait(false),
            observe, cancellationToken, foundBefore, oneAct: true).ConfigureAwait(false);
    }

    /// <summary>
    /// ElementNotFound with the window's nearest interactable elements as candidates (<see cref="ElementCandidates"/>), read
    /// by the element search under the target policy within the time the call has left; with too little left, a warning says
    /// that they were skipped. Nothing is acted on either way.
    /// </summary>
    private async Task<ElementActionResult> WithCandidatesAsync(
        ElementActionResult notFound, ElementQuery query, TimeSpan left, CancellationToken cancellationToken)
    {
        if (left < MinCandidatesTime)
        {
            return notFound with { Warnings = [.. notFound.Warnings ?? [], "No candidates: the call had no time left to look for them."] };
        }

        // Two reads within one bound: the elements whose name has a word of the name asked for, anywhere in the window, and
        // the window's elements in tree order, for names that are alike without sharing a word
        var bound = Stopwatch.StartNew();
        var limit = left < MaxCandidatesTime ? left : MaxCandidatesTime;
        var byWords = ElementCandidates.WordsPattern(query.Name);
        var reads = byWords == null
            ? new[] { (Name: (string?)null, Types: string.IsNullOrEmpty(query.AutomationId) ? query.ControlTypes : null) }
            : [(byWords, null), (null, null)];
        var elements = new List<FoundElement>();
        foreach (var (name, types) in reads)
        {
            var rest = limit - bound.Elapsed;
            if (rest < MinCandidatesTime / 2)
            {
                break;
            }

            try
            {
                var read = await _search.FindAsync(new ElementQuery(query.WindowHandle, Name: name,
                    NameMatch: name == null ? ElementNameMatch.Exact : ElementNameMatch.Regex, ControlTypes: types,
                    VisibleOnly: true, EnabledOnly: true, MaxResults: CandidatesRead, Detail: ElementDetail.Minimal,
                    Timeout: rest, Scope: query.Scope), cancellationToken).ConfigureAwait(false);
                if (read is { Success: true, Elements: { } found })
                {
                    elements.AddRange(found);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // A read that failed lists nothing; the other read's elements are still ranked
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var candidates = ElementCandidates.Rank(elements, !string.IsNullOrEmpty(query.Name) ? query.Name : query.AutomationId,
            query.ControlTypes);
        return candidates.Count == 0
            ? notFound
            : notFound with { Error = $"{notFound.Error} Candidates lists the nearest interactable elements.", Candidates = candidates };
    }

    /// <summary>Why observe cannot be honoured (checked before anything is done), or null (<see cref="ActionObservation.Error"/>).</summary>
    private string? ObserveError(ObserveMode observe) => ActionObservation.Error(_desktopState, observe);

    /// <summary>
    /// The tool result: the action's result, with observe (roadmap M3.12) get_desktop_state's observation of the element's window
    /// (of the window in front once that closed) after the action, and with 'screenshot' its capture as image content first;
    /// with 'changes' what changed since <paramref name="before"/>, the read just before the action (none: nothing was done).
    /// </summary>
    /// <param name="oneAct">The result of one act on one element (not a menu path or a realize that scrolled, which may have
    /// opened menus or scrolled before they stopped): an element code that refuses the act then means nothing was done.</param>
    private Task<CallToolResult> ObserveAsync(ElementActionResult result, ObserveMode observe, CancellationToken cancellationToken,
        ObservationBaseline? before = null, bool oneAct = false) =>
        ActionObservation.ResultAsync(result, result.Success, result.WindowHandle, ActionObservation.RefusesWindow(result.ErrorCode), observe,
            (acted, observed) => acted with { Observed = observed }, _desktopState, _windowService, cancellationToken,
            oneAct && RefusedBeforeActing(result.ErrorCode) ? null
                : oneAct && ActionObservation.Attempted(before, result.ErrorCode) is { } attempted ? attempted with { ActedOn = result.Ref }
                : ActionObservation.Attempted(before, result.ErrorCode),
            (acted, changes) => acted with { Changes = changes });

    /// <summary>
    /// True for an element code with which one act refuses before it acts: the element is disabled or read-only, or its
    /// window does not respond (or could not be brought to the front). Nothing was done, so nothing is read after it.
    /// ElementOffscreen is not one: a click can find no point on screen after it brought the window to the front.
    /// </summary>
    private static bool RefusedBeforeActing(string? errorCode) => errorCode is nameof(UIElementErrorCode.ElementNotEnabled) or
        nameof(UIElementErrorCode.ElementReadOnly) or nameof(UIElementErrorCode.NotResponding);

    /// <summary>
    /// menu_path (roadmap M3.5): the path's items (<paramref name="path"/>, the value argument), each acted on through
    /// element_action by the menu path service.
    /// </summary>
    private async Task<ElementActionResult> MenuPathAsync(
        nint window, string? startRef, string? path, bool allowHostTarget, HostTargetApproval? confirmedHost, TimeSpan timeout,
        ElementSearchScope? scope, CancellationToken cancellationToken)
    {
        if (_menuPaths == null)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode, "menu_path is not available in this server. Nothing was done.");
        }

        var items = MenuPaths.Parse(path, out var error) ??
                    throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode, error + " Nothing was done.");
        return await _menuPaths.RunAsync(new MenuPathRequest(window, startRef, items, scope, allowHostTarget, timeout) { ConfirmedHost = confirmedHost },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the user before allowHostTarget acts on the agent's own host window <paramref name="window"/> (nothing is asked for
    /// another window, or without allowHostTarget), before any action takes the input gate; the approval for the request.
    /// </summary>
    /// <exception cref="ToolErrorException">TextTooLong, ConfirmationRequired or ConfirmationDeclined: nothing is done.</exception>
    private async Task<HostTargetApproval?> ConfirmHostAsync(McpServer? server, nint window, bool allowHostTarget, ElementActionKind action,
        ElementValueMode mode, string? element, string? value, CancellationToken cancellationToken)
    {
        if (!allowHostTarget || window == nint.Zero)
        {
            return null;
        }

        // The value is shown whole, as typed text is: set_value and append_text put it in the element (mode type and paste send
        // it as input), and the other actions' value says what they do (a toggle state, a number, a menu path)
        var how = action switch
        {
            // Mode type sends keys the server chooses before the text: Ctrl+A (and Delete for an empty value), or Ctrl+End
            ElementActionKind.SetValue => mode switch
            {
                ElementValueMode.Type => value is { Length: 0 } ? "select all (Ctrl+A) and delete it (Delete), typing" : "select all (Ctrl+A), then type",
                ElementValueMode.Paste => "paste",
                _ => "set the value directly (UI Automation: no key is pressed, nothing is submitted) to"
            },
            ElementActionKind.AppendText => mode switch
            {
                ElementValueMode.Type => "go to the end (Ctrl+End), then type", ElementValueMode.Paste => "paste at the end",
                _ => "append directly (UI Automation: no key is pressed, nothing is submitted)"
            },
            _ => "use the value"
        };
        var input = new HostInput("element_action",
            $"{ToolEnum<ElementActionKind>.Name(action)}{(element == null ? string.Empty : $" on {element}")}",
            value == null ? null : () => InputPreview.OfText(value, $"{how} these {value.Length} characters"),
            // right_click is always a secondary-button click, which pastes in a terminal
            Pastes: action == ElementActionKind.RightClick ||
                    (mode == ElementValueMode.Paste && action is ElementActionKind.SetValue or ElementActionKind.AppendText));
        var confirmed = await _hostConfirmation.ConfirmAsync(server, [InputTarget.Window(window, allowHostTarget: true)], input, cancellationToken)
            .ConfigureAwait(false);
        return confirmed.For(window);
    }

    /// <summary>The element as the user's question names it: "the Button 'Allow'"; null when the registry has no record of it.</summary>
    private static string? Element(ElementLookup lookup) =>
        lookup.Fingerprint is { } element
            ? $"the {element.ControlType}{(string.IsNullOrEmpty(element.Name) ? string.Empty : " " + UserConfirmation.Quote(element.Name))}"
            : null;

    /// <summary>
    /// The ref of the one element the query matches, or the failure: none, several, matches of an app the target policy
    /// refuses (<see cref="FindElementsResult.PolicyLeftOut"/>), or a search that did not finish.
    /// </summary>
    private async Task<(string? Ref, ElementActionResult? Failure)> FindOneAsync(ElementQuery query, ElementActionKind action, CancellationToken cancellationToken)
    {
        var actionName = ToolEnum<ElementActionKind>.Name(action);
        ElementActionResult Fail(string code, string error) =>
            new(false, actionName, WindowHandle: (long)query.WindowHandle, Error: error, ErrorCode: code);

        FindElementsResult result;
        try
        {
            result = await _search.FindAsync(query, cancellationToken).ConfigureAwait(false);
        }
        catch (RegexMatchTimeoutException)
        {
            throw new ToolErrorException(ToolErrorReporting.InvalidArgumentsErrorCode,
                $"name '{query.Name}' (nameMatch regex) took longer than {ElementCriteria.RegexTimeout.TotalMilliseconds:0} ms on an " +
                "element's name, so the search was stopped. Nothing was done. Use a simpler pattern, or nameMatch contains.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Success)
        {
            return (null, Fail(result.ErrorCode.ToString(), $"{result.Error} Nothing was done."));
        }

        // Several matches are ambiguous even when the search did not finish (more search cannot make them one), as for
        // read_element_text; a search that did not finish proves neither one match nor none
        var unfinished = result.TruncationReason is ElementSearchTruncation.Timeout or ElementSearchTruncation.SearchLimit or
            ElementSearchTruncation.PartsSkipped or ElementSearchTruncation.WindowLimit;
        if (result.MatchCount > 1 && result.Elements is { Count: > 0 } several)
        {
            var refs = string.Join(", ", several.Select(e => $"{e.Ref} {e.ControlType} '{e.Name}'"));
            return (null, Fail(nameof(UIElementErrorCode.AmbiguousElement),
                $"{(unfinished ? "At least " : string.Empty)}{result.MatchCount} elements match the criteria (first: {refs}), so none " +
                "was acted on. Narrow the criteria (automationId, controlType), or find them with find_ui_elements and pass the ref " +
                "of the one you mean."));
        }

        // Matches of an app the target policy refuses, shown inside the window, were left out unread: when they are the only
        // ones, the policy refuses the action; next to another match, one of them may be the one meant
        if (result.PolicyLeftOut is { OtherwiseComplete: true } leftOut)
        {
            return result.MatchCount == 0 || result.Elements is not { Count: > 0 } allowed
                ? (null, Fail(nameof(UIElementErrorCode.TargetDeniedByPolicy),
                    $"The criteria match only {(leftOut.Count == 1 ? "an element" : $"{leftOut.Count} elements")} of an app the " +
                    $"server's target policy refuses, so nothing was done. {leftOut.Warning}"))
                : (null, Fail(nameof(UIElementErrorCode.AmbiguousElement),
                    $"{result.MatchCount + leftOut.Count} elements match the criteria, {leftOut.Count} of them of an app the " +
                    $"server's target policy refuses (the others: {string.Join(", ", allowed.Select(e => $"{e.Ref} {e.ControlType} '{e.Name}'"))}), " +
                    "so none was acted on. Narrow the criteria (automationId, controlType), or pass the ref of the one you mean. " +
                    leftOut.Warning));
        }

        if (unfinished)
        {
            return (null, Fail(nameof(UIElementErrorCode.OperationTimedOut),
                $"The search for the element did not cover {Covered(result)} ({result.TruncationReason}), so it is not known that " +
                $"only one element matches ({result.MatchCount} found so far). Nothing was done. Narrow the criteria (automationId, " +
                "controlType), or find the element with find_ui_elements and pass its ref." +
                (result.PolicyLeftOut is { } partlyLeftOut ? $" {partlyLeftOut.Warning}" : string.Empty)));
        }

        if (result.MatchCount == 0 || result.Elements is not { Count: > 0 } elements)
        {
            return (null, Fail(nameof(UIElementErrorCode.ElementNotFound),
                $"No element of {Searched(result)} matches the criteria (offscreen and disabled elements included). Nothing was done. " +
                "Check them with find_ui_elements, or get_ui_elements format text."));
        }

        var element = elements[0];
        return element.Ref is { } elementRef
            ? (elementRef, null)
            : (null, Fail(nameof(UIElementErrorCode.ElementAccessFailed),
                "The element has no runtime id, so it cannot be named for the action. Nothing was done."));
    }

    /// <summary>What the search had to cover: the window, or with a wider scope the windows of that scope.</summary>
    private static string Covered(FindElementsResult result) =>
        result.Scope is ElementSearchScope.WindowAndPopups or ElementSearchScope.Desktop ? "every window of its scope" : "the whole window";

    /// <summary>What was searched, for a search that found nothing.</summary>
    private static string Searched(FindElementsResult result) => result.Scope switch
    {
        ElementSearchScope.WindowAndPopups => "the window or its open popups",
        ElementSearchScope.Desktop => "the windows searched",
        _ => "the window"
    };

    /// <summary>Notes the element's window for the audit log line, as it is before the action.</summary>
    private void NoteWindow(nint handle)
    {
        if (handle != nint.Zero && _windowService != null)
        {
            try
            {
                AuditScope.NoteWindow(_windowService.GetWindowInfo(handle));
            }
            catch (Exception)
            {
                // Only the audit line's title and process depend on it
            }
        }
    }
}
