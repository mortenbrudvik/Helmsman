using System.Text.Json.Serialization;
using Helmsman.Infrastructure;

namespace Helmsman.Models;

/// <summary>
/// A part of get_desktop_state's observation (roadmap M3.12) that the caller can leave out. The window in front, the session's
/// lock, the cursor, the held modifiers, Caps Lock and the pause are always read: they cost nothing.
/// </summary>
[ToolEnum(ToolErrorReporting.InvalidArgumentsErrorCode, "include value")]
public enum DesktopStateSection
{
    /// <summary>The user-facing windows, front first, as compact rows.</summary>
    [JsonStringEnumMemberName("windows")]
    Windows,

    /// <summary>The element that has keyboard focus, with its ref.</summary>
    [JsonStringEnumMemberName("focus")]
    Focus,

    /// <summary>The target window's interactive elements (and its open popups'), one text line each with refs.</summary>
    [JsonStringEnumMemberName("elements")]
    Elements,

    /// <summary>The target window's open menus, dropdowns, flyouts and dialogs, with refs.</summary>
    [JsonStringEnumMemberName("popups")]
    Popups,

    /// <summary>A capture of the target window as image content, with a captureId. Off by default.</summary>
    [JsonStringEnumMemberName("screenshot")]
    Screenshot
}

/// <summary>
/// get_desktop_state's scope (roadmap M3.12): the window alone, or with its popups. A subset of
/// <see cref="ElementSearchScope"/>: the observation reads one window, so its schema does not offer find_ui_elements' desktop.
/// </summary>
[ToolEnum(ToolErrorReporting.InvalidArgumentsErrorCode,
    "get_desktop_state scope (it reads one window and its popups; find_ui_elements' scope 'desktop' searches every window)")]
public enum DesktopStateScope
{
    /// <summary>Only the window.</summary>
    [JsonStringEnumMemberName("window")]
    Window,

    /// <summary>The window and its open menus, dropdowns, flyouts and dialogs.</summary>
    [JsonStringEnumMemberName("windowAndPopups")]
    WindowAndPopups
}

/// <summary>
/// What an action tool returns about the desktop after it acted (roadmap M3.12): nothing, get_desktop_state's observation, or
/// that observation with a capture of the window. element_action has it, and so do type_text,
/// send_keys and respond_to_dialog (roadmap M3.F32), and mouse_click, drag and press_keys (roadmap M4.3).
/// </summary>
[ToolEnum(ToolErrorReporting.InvalidArgumentsErrorCode, "observe value", NullMeans = "none")]
public enum ObserveMode
{
    /// <summary>Only the action's own result.</summary>
    [JsonStringEnumMemberName("none")]
    None,

    /// <summary>Also get_desktop_state's default observation of the element's window, after the action (<c>observed</c>).</summary>
    [JsonStringEnumMemberName("state")]
    State,

    /// <summary>As state, plus a capture of the window as image content.</summary>
    [JsonStringEnumMemberName("screenshot")]
    Screenshot,

    /// <summary>
    /// What changed: get_desktop_state's read of the window before the action and again after it, compared, returned as
    /// <c>changes</c> (<see cref="ObservedChanges"/>) instead of the whole observation.
    /// </summary>
    [JsonStringEnumMemberName("changes")]
    Changes
}

/// <summary>What get_desktop_state reads (roadmap M3.12); the tool builds it from its arguments.</summary>
/// <param name="Window">The window to read the elements, popups and capture of; null for the window in front.</param>
/// <param name="Include">The sections to read besides the ones that are always read.</param>
/// <param name="MaxElements">The most element lines, the popups' and the window's together.</param>
/// <param name="InteractableOnly">Only elements that are enabled and focusable or have an action pattern.</param>
/// <param name="Scope">Whether the target's popups are walked too; null for find_ui_elements' default (windowAndPopups when the
/// window, a window it owns or another window of its process is in front, else window). Never desktop.</param>
/// <param name="MaxWindows">The most window rows.</param>
/// <param name="ScreenshotMaxLongEdge">The capture's long edge in pixels.</param>
/// <param name="Timeout">The one deadline of the whole observation: what is not read by then is reported as not read.</param>
/// <param name="ScreenshotMarks">Draw the window's element lines on the screenshot as Set-of-Marks marks, each tagged with its
/// line's ref (roadmap M3.F32), less the window part the refs share (the screenshot's markPrefix, roadmap M3.F38). The
/// capture then waits for the elements walk, whose elements it marks; it needs both sections.</param>
public sealed record DesktopStateRequest(
    nint? Window,
    IReadOnlySet<DesktopStateSection> Include,
    int MaxElements,
    bool InteractableOnly,
    ElementSearchScope? Scope,
    int MaxWindows,
    int ScreenshotMaxLongEdge,
    TimeSpan Timeout,
    bool ScreenshotMarks = false)
{
    /// <summary>
    /// observe 'changes': walk for a comparison (<see cref="UIElementFilter.ForComparison"/>): disabled interactable elements
    /// and texts too, each with its <see cref="ElementStamp"/>, which <see cref="DesktopElements.Stamps"/> carries. Off for
    /// get_desktop_state and observe 'state'.
    /// </summary>
    public bool ForComparison { get; init; }

    /// <summary>The sections get_desktop_state reads when include is left out: all but the screenshot.</summary>
    public static IReadOnlySet<DesktopStateSection> DefaultInclude { get; } = new HashSet<DesktopStateSection>
    {
        DesktopStateSection.Windows, DesktopStateSection.Focus, DesktopStateSection.Elements, DesktopStateSection.Popups
    };
}

/// <summary>A window as get_desktop_state names it: the window in front.</summary>
/// <param name="Title">Its title, cut to <see cref="AppText.MaxLength"/> characters (roadmap M3.F14), as every
/// title of the observation is.</param>
/// <param name="IsAgentHost">True for the agent's own terminal, editor or chat window (or a window it owns); left out otherwise.</param>
/// <param name="IsCloaked">True when DWM cloaks the window, so it is not on screen although Windows calls it visible (a
/// cloaked CoreWindow reports isVisible true); left out otherwise.</param>
public sealed record DesktopWindow(long Handle, string Title, string ProcessName, int ProcessId, bool? IsAgentHost = null, bool? IsCloaked = null);

/// <summary>One row of get_desktop_state's window list: a user-facing window, front first.</summary>
/// <param name="Title">Its title, cut as <see cref="DesktopWindow.Title"/> is.</param>
/// <param name="Process">The process name (for a UWP app, the app's own process).</param>
/// <param name="State">normal, minimized or maximized.</param>
/// <param name="Monitor">
/// The index of the monitor the window is on (most of it), as get_monitors numbers them; for a minimized window, the monitor
/// it restores to. Left out when it cannot be read (issue #12).
/// </param>
/// <param name="IsAgentHost">True for the agent's own terminal, editor or chat window; left out otherwise.</param>
public sealed record DesktopWindowRow(long Handle, string Title, string Process, string State, int? Monitor, bool? IsAgentHost = null);

/// <summary>The element that has keyboard focus, as get_desktop_state reports it (its value is never returned here).</summary>
/// <param name="Ref">The element's ref, for element_action and the other element tools; null when it has no runtime id.</param>
/// <param name="AutomationId">Cut to <see cref="AppText.MaxLength"/> characters (roadmap M3.F14).</param>
/// <param name="WindowHandle">The top-level window it is in.</param>
/// <param name="IsPassword">True for a password field; left out otherwise.</param>
public sealed record DesktopFocus(
    [property: JsonPropertyOrder(-1)] string? Ref,
    string ControlType,
    string? Name,
    string? AutomationId,
    BoundsDto? Bounds,
    long? WindowHandle,
    string? ProcessName,
    bool? IsPassword = null)
{
    /// <summary>
    /// A hash of the focused element's value as the focus read had it, never serialized, so observe 'changes' can tell that
    /// the value changed without returning it; null for a password field and when the read had no value.
    /// </summary>
    [JsonIgnore]
    public int? ValueStamp { get; init; }

    /// <summary>
    /// True when the focused element shows content that no value holds (it supports the Text pattern, or is a Document, or an
    /// Edit without a value read) and it is no password field, so observe 'changes' cannot see typing into it. Never serialized.
    /// </summary>
    [JsonIgnore]
    public bool ContentUnread { get; init; }

    /// <summary>
    /// True when the focused element announces the Value pattern but its value could not be read (the pattern object could
    /// not be obtained, or the provider refused), and it is no password field, so observe 'changes' cannot see its value
    /// change. Never serialized.
    /// </summary>
    [JsonIgnore]
    public bool ValueUnread { get; init; }

    /// <summary>
    /// True when the focus read shows that the focused element supports the Toggle, SelectionItem, ExpandCollapse or
    /// RangeValue pattern, whose state observe 'changes' compares only on the element's line; when no line of the read holds
    /// it, a change to that state cannot be seen. Never serialized.
    /// </summary>
    [JsonIgnore]
    public bool HasStates { get; init; }
}

/// <summary>The input state get_desktop_state reports: the pause and the keys Windows reports, read only.</summary>
/// <param name="Paused">True while the server's input is paused (PausedBy says how): input tools return PausedByUser.</param>
/// <param name="PausedBy">How it was paused, while paused.</param>
/// <param name="ModifiersDown">The modifier keys Windows reports down (the user's, or stuck); left out when none is.</param>
/// <param name="CapsLock">True when Caps Lock is on; null when Windows did not say.</param>
public sealed record DesktopInputState(bool Paused, string? PausedBy = null, IReadOnlyList<string>? ModifiersDown = null, bool? CapsLock = null);

/// <summary>The target's interactive elements, as get_ui_elements' text format (roadmap M3.12).</summary>
/// <param name="Text">One line per element, ref first. When popups were walked too, each window's lines follow a header line
/// that starts with '#': <c># popup 2493112 Menu</c>, then <c># window 1706796 'notes.txt - Notepad'</c>.</param>
/// <param name="Count">How many element lines there are.</param>
/// <param name="Truncated">True when the windows hold more elements than were read (maxElements, the deadline, a part that
/// could not be read).</param>
/// <param name="TruncationReason">Why, for the window's own walk (MaxElements, Timeout, ElementsSkipped), or Timeout when the
/// deadline stopped the popups.</param>
/// <param name="Scope">window, or windowAndPopups when the target's open popups were walked too (front first).</param>
/// <param name="AccessibilityWarmup">Set when the window shows web content and the walk waited for it first (roadmap M3.3).</param>
/// <param name="Warnings">The window walk's warnings, as get_ui_elements gives them (roadmap M3.F16): why its lines may not
/// show what the window holds (WindowMinimized, TargetElevated). Null when there is nothing to say.</param>
public sealed record DesktopElements(
    string? Text,
    int Count,
    bool Truncated,
    UIElementTruncationReason? TruncationReason,
    ElementSearchScope Scope,
    AccessibilityWarmupInfo? AccessibilityWarmup = null,
    IReadOnlyList<string>? Warnings = null)
{
    /// <summary>
    /// A comparison read only (<see cref="DesktopStateRequest.ForComparison"/>): the stamp of each element line of
    /// <see cref="Text"/>, in the order of the lines (header lines not counted), null for a line read without one. Never
    /// serialized.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<ElementStamp?>? Stamps { get; init; }

    /// <summary>
    /// A comparison read only: the number of levels the walk reads below a window, when an element on screen at the last of
    /// them, in the window or a popup, has a child, which the walk never reads, or may have one (it could not be asked:
    /// <see cref="UIElementResult.CutAtDepth"/>); null otherwise, as when that level holds only leaves. A change deeper
    /// than that cannot be seen. Never serialized.
    /// </summary>
    [JsonIgnore]
    public int? DepthLimit { get; init; }
}

/// <summary>A part of get_desktop_state's observation that was not read, and why; the rest of the observation is still returned.</summary>
/// <param name="Section">windows, focus, elements, popups, screenshot, or target (the window the call reads: its elements,
/// popups and capture were all left out).</param>
/// <param name="ErrorCode">The code the part's own tool would have returned (OperationTimedOut, NotResponding,
/// TargetIsAgentHost, TargetDeniedByPolicy, WindowMinimized, ...).</param>
public sealed record DesktopStateError(string Section, string ErrorCode, string Error);

/// <summary>
/// Result of get_desktop_state (roadmap M3.12), and the action tools' <c>observed</c>: one compact observation of the desktop.
/// <c>success</c> is false only when the window named is no window; a part that could not be read is listed in
/// <paramref name="Errors"/> and the rest is still returned.
/// </summary>
/// <param name="WindowHandle">The window the elements, popups and capture are of: the one named, or the window in front;
/// 0 when there is none.</param>
/// <param name="Foreground">The window in front; null when none is (windows switching, a UAC prompt; while the session is
/// locked, none may be, or the lock screen app, LockApp, may be).</param>
/// <param name="SessionLock">Whether the session is locked (issue #18): locked, unlocked or unknown, never left out. Decide by
/// it, not by the window in front. It is read right after the window in front, not at the same instant, so around a lock or
/// unlock the two can disagree for a moment.</param>
/// <param name="Cursor">The mouse pointer in physical screen pixels; null when Windows did not say.</param>
/// <param name="Windows">The user-facing windows (no cloaked, tool, untitled or shell windows), front first, at most maxWindows.</param>
/// <param name="WindowCount">How many user-facing windows there are; more than <paramref name="Windows"/> lists when it was cut.</param>
/// <param name="Popups">The target's open menus, dropdowns, flyouts and dialogs, front first, with refs.</param>
/// <param name="PopupsExcluded">The target's open popups left out of <paramref name="Popups"/> and <paramref name="Elements"/>
/// because they are windows of the agent's own host or of an app the target policy denies; left out when none was.</param>
/// <param name="Screenshot">The capture's metadata (captureId, imageToScreen, size); the image is the image content before the
/// JSON.</param>
public sealed record DesktopState(
    bool Success,
    long WindowHandle,
    string? WindowTitle,
    DesktopWindow? Foreground,
    SessionLockState SessionLock,
    DesktopFocus? Focus,
    ScreenPoint? Cursor,
    DesktopInputState Input,
    IReadOnlyList<DesktopWindowRow>? Windows,
    int? WindowCount,
    IReadOnlyList<ActivePopup>? Popups,
    DesktopElements? Elements,
    ScreenshotResult? Screenshot,
    IReadOnlyList<DesktopStateError>? Errors,
    double ElapsedMilliseconds,
    string? Error = null,
    string? ErrorCode = null,
    int? PopupsExcluded = null)
{
    /// <summary>
    /// A hash of the window's whole title when <see cref="WindowTitle"/> cuts it (it is longer than 200 characters), so
    /// observe 'changes' can see a change past the cut; null otherwise. Never serialized.
    /// </summary>
    [JsonIgnore]
    public int? TitleHash { get; init; }

    /// <summary>
    /// True when more popups were open than the read lists (the popups section, or the popups whose elements were read), so
    /// observe 'changes' cannot see a change to the others. Never serialized.
    /// </summary>
    [JsonIgnore]
    public bool PopupsCut { get; init; }
}

/// <summary>get_desktop_state's observation and, when a capture was asked for and made, its image.</summary>
public sealed record DesktopStateSnapshot(DesktopState State, EncodedImage? Image);

/// <summary>
/// What observe 'changes' returns: get_desktop_state's read of the window acted on before the action, compared with the same
/// read after it. Element lines are get_desktop_state's lines without indentation, matched by ref; a line that only moved or
/// changed size is not a change (<see cref="Moved"/> counts them). The two reads also keep the disabled controls and the
/// texts with a name, and compare each element's toggle, selection, expand state and value (by a hash, never returned).
/// </summary>
/// <param name="Changed">False when nothing the two reads compare differs: the lines, the toggle, selection, expand and value
/// states, the texts, the window in front, the title, the focus and the popups. Null when it cannot be told: the reads could
/// not be compared (<see cref="Warning"/> says why, and the result's observed holds the read after the action), or a read was
/// truncated and no difference was found.</param>
/// <param name="WindowHandle">The window read after the action: the window acted on, or, when it closed or another window
/// was read, that window (<see cref="Added"/> then lists its lines).</param>
/// <param name="WindowTitle">Its title.</param>
/// <param name="TitleWas">The window's title before the action, when it changed.</param>
/// <param name="WindowClosed">True when the window read before the action is no window any more.</param>
/// <param name="WindowWas">The window read before the action, when another window was read after it.</param>
/// <param name="Foreground">The window in front, when another window than before is in front.</param>
/// <param name="PopupsOpened">The popups that opened, one line each: handle, kind and title.</param>
/// <param name="PopupsClosed">The handles of the popups that closed.</param>
/// <param name="Focus">The element that has keyboard focus now, as an element line, when the focus moved or the focused
/// element's name changed.</param>
/// <param name="FocusValueChanged">True when the focus stayed on its element and that element's value changed (the value is
/// not returned; never compared for a password field).</param>
/// <param name="Added">The element lines that are new, with their refs and bounds, at most 30; a popup's or the window's lines
/// follow get_desktop_state's '#' header line.</param>
/// <param name="AddedMore">How many more new lines there are.</param>
/// <param name="Removed">The element lines that are gone, without bounds, at most 10.</param>
/// <param name="RemovedMore">How many more lines are gone.</param>
/// <param name="Updated">The lines that changed, as they are now without bounds, each followed by what changed: such as
/// <c>(was 'Save')</c>, <c>(now disabled)</c>, <c>(now on)</c>, <c>(now selected)</c>, <c>(now expanded)</c> or
/// <c>(value changed)</c>; a text whose name changed too. At most 10.</param>
/// <param name="UpdatedMore">How many more lines changed.</param>
/// <param name="Moved">How many elements only moved or changed size.</param>
/// <param name="TextsAddedOrRemoved">How many texts that are not interactable (Text and StatusBar elements) appeared or went:
/// counted, not listed.</param>
/// <param name="Truncated">True when a read held fewer lines than the window has (the cap of 500, a part that could not be
/// read). A line missing from the truncated read is then not reported removed (or, for the read before, added), as it may
/// lie past the cap.</param>
/// <param name="Errors">The target and elements errors of the read after the action.</param>
/// <param name="Warning">Why the reads could not be compared, or what limits the comparison.</param>
public sealed record ObservedChanges(
    bool? Changed,
    long WindowHandle = 0,
    string? WindowTitle = null,
    string? TitleWas = null,
    bool? WindowClosed = null,
    long? WindowWas = null,
    DesktopWindow? Foreground = null,
    string? PopupsOpened = null,
    IReadOnlyList<long>? PopupsClosed = null,
    string? Focus = null,
    bool? FocusValueChanged = null,
    string? Added = null,
    int? AddedMore = null,
    string? Removed = null,
    int? RemovedMore = null,
    string? Updated = null,
    int? UpdatedMore = null,
    int? Moved = null,
    int? TextsAddedOrRemoved = null,
    bool? Truncated = null,
    IReadOnlyList<DesktopStateError>? Errors = null,
    string? Warning = null)
{
    /// <summary>
    /// The popups still open whose title changed, one line each as <see cref="PopupsOpened"/>'s, followed by the title
    /// before: <c>(was 'Copying - 10%')</c>.
    /// </summary>
    public string? PopupsRetitled { get; init; }
}
