using System.Text;
using System.Text.RegularExpressions;
using Helmsman.Models;

namespace Helmsman.Tools;

/// <summary>
/// observe 'changes': two of get_desktop_state's reads of one window, before an action and after it, compared into a small
/// <see cref="ObservedChanges"/>. Element lines are matched by ref (a line without a ref by its text); a line whose bounds
/// alone differ only moved and is counted, not listed. With comparison reads (<see cref="DesktopStateRequest.ForComparison"/>)
/// each line also carries its <see cref="ElementStamp"/>: a toggle, selection, expand or value that changed updates the line,
/// and the texts that are not interactable are compared by name, their lines added or removed only counted.
/// </summary>
/// <remarks>
/// Both reads are get_desktop_state's own, under its target policy, so the comparison holds nothing a 'state' observation
/// would not: the lines removed are lines of the same window, read by the same rules, a moment before. A value is compared by
/// its hash only and never returned.
/// </remarks>
public static partial class DesktopStateChanges
{
    /// <summary>The most new lines listed; the rest are counted.</summary>
    public const int MaxAdded = 30;

    /// <summary>The most lines listed as gone; the rest are counted.</summary>
    public const int MaxRemoved = 10;

    /// <summary>The most changed lines listed; the rest are counted.</summary>
    public const int MaxUpdated = 10;

    /// <summary>The sections of a read whose errors make it unfit to compare, and that the result reports.</summary>
    private static readonly HashSet<string> ComparedSections = new(StringComparer.Ordinal) { "target", "elements" };

    /// <summary>
    /// Why <paramref name="state"/> cannot be compared, or null: the read failed, its window or its elements could not be
    /// read, or the deadline stopped the walk part way.
    /// </summary>
    public static string? Unusable(DesktopState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!state.Success)
        {
            return state.Error ?? "failed";
        }

        if (state.Errors?.FirstOrDefault(e => ComparedSections.Contains(e.Section)) is { } error)
        {
            return $"could not read the {(error.Section == "target" ? "window" : "elements")} ({error.ErrorCode})";
        }

        return state.Elements?.TruncationReason == UIElementTruncationReason.Timeout ? "did not finish in time" : null;
    }

    /// <summary>What changed from <paramref name="before"/> to <paramref name="after"/>.</summary>
    /// <param name="beforeWindowGone">True when the window read before is no window any more.</param>
    public static ObservedChanges Compare(DesktopState before, DesktopState after, bool beforeWindowGone) =>
        Compare(before, after, beforeWindowGone, actedOn: null);

    /// <inheritdoc cref="Compare(DesktopState, DesktopState, bool)"/>
    /// <param name="actedOn">The ref of the element the action was on (element_action), or null: when it is a password
    /// field, whose value is never read, nothing differing does not mean that nothing changed.</param>
    public static ObservedChanges Compare(DesktopState before, DesktopState after, bool beforeWindowGone, string? actedOn)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var beforeLines = Parse(before.Elements);
        var afterLines = Parse(after.Elements);

        var foreground = after.Foreground is { } front && front.Handle != before.Foreground?.Handle ? front : null;
        var beforePopups = before.Popups ?? [];
        var afterPopups = after.Popups ?? [];

        // A popups read that failed tells nothing about the popups: none is reported opened or closed against it. A read that
        // lists fewer popups than are open does not show the others: none is reported opened against it before, or closed after
        var popupsUnread = PopupsUnread(before) || PopupsUnread(after);
        var opened = popupsUnread || before.PopupsCut
            ? []
            : afterPopups.Where(p => beforePopups.All(b => b.Handle != p.Handle)).Select(PopupLine).ToList();
        var closed = popupsUnread || after.PopupsCut
            ? []
            : beforePopups.Where(b => afterPopups.All(p => p.Handle != b.Handle)).Select(b => b.Handle).ToList();

        // A popup still open whose title changed, such as a progress dialog; a title cut at its cap carries a hash of the whole
        var retitled = afterPopups
            .Select(p => (Now: p, Was: beforePopups.FirstOrDefault(b => b.Handle == p.Handle)))
            .Where(p => p.Was != null && (p.Was.Title != p.Now.Title || p.Was.TitleHash != p.Now.TitleHash))
            .Select(p => $"{PopupLine(p.Now)} (was {UIElementTextFormat.Quote(p.Was!.Title ?? string.Empty)})")
            .ToList();

        // What the reads cannot show: a password's value and the text of a terminal or a document are never read, and a value
        // read in one of them only is no change. The focus is read across the desktop: in another window than this one or its
        // popups it tells nothing about this one
        var windows = beforePopups.Concat(afterPopups).Select(p => p.Handle).Append(after.WindowHandle).ToHashSet();
        bool InWindow(DesktopFocus at) => at.WindowHandle is not { } focusWindow || windows.Contains(focusWindow);

        // Content that only the Text pattern shows is unread, unless it shows as text lines inside the element, as a web page's does
        bool Unread(DesktopFocus at) => at.ContentUnread && !ShowsText(afterLines, at.Ref) && !ShowsText(beforeLines, at.Ref);

        // A focus read that failed or is missing in either read leaves the focus unknown for the whole comparison, and so does a
        // focus that nothing tells apart from another (no ref, no name, no automation id): it is not compared
        var focusUnknown = FocusUnknown(before, windows) || FocusUnknown(after, windows) || Indistinct(before.Focus, after.Focus);

        string? focus = null;
        bool? valueChanged = null;
        string? unseen = null;
        if (focusUnknown)
        {
            unseen = FocusUnseen;
        }
        else if (after.Focus is { } now)
        {
            if (before.Focus is not { } was || !SameElement(was, now))
            {
                focus = FocusLine(now);
            }
            else if (now.IsPassword == true || was.IsPassword == true)
            {
                unseen = InWindow(now) ? PasswordUnseen : null;
            }
            else if (now.ValueStamp is { } nowValue && was.ValueStamp is { } wasValue)
            {
                valueChanged = nowValue != wasValue ? true : null;
            }
            else if (now.ValueStamp != was.ValueStamp || now.ValueUnread || was.ValueUnread)
            {
                unseen = StatesUnseen;
            }
            else if ((Unread(now) || Unread(was)) && InWindow(now))
            {
                unseen = TextUnseen;
            }
        }
        else if (before.Focus is { } was)
        {
            // Nothing has the focus in the read after: what was typed into the element focused before cannot be seen, and a
            // value read before only, or not read, is no comparison
            if (was.IsPassword == true)
            {
                unseen = InWindow(was) ? PasswordUnseen : null;
            }
            else if (was.ValueStamp != null || was.ValueUnread)
            {
                unseen = StatesUnseen;
            }
            else if (Unread(was) && InWindow(was))
            {
                unseen = TextUnseen;
            }
        }

        var truncated = before.Elements?.Truncated == true || after.Elements?.Truncated == true ? true : (bool?)null;
        var errors = after.Errors?.Where(e => ComparedSections.Contains(e.Section)).ToList() is { Count: > 0 } found ? found : null;
        var changes = new ObservedChanges(
            Changed: false,
            WindowHandle: after.WindowHandle,
            WindowTitle: after.WindowTitle,
            Foreground: foreground,
            PopupsOpened: opened.Count > 0 ? string.Join('\n', opened) : null,
            PopupsClosed: closed.Count > 0 ? closed : null,
            Focus: focus,
            FocusValueChanged: valueChanged,
            Truncated: truncated,
            Errors: errors)
        {
            PopupsRetitled = retitled.Count > 0 ? string.Join('\n', retitled) : null
        };

        if (after.WindowHandle != before.WindowHandle)
        {
            // Another window was read (the one acted on closed, or another took the front): its lines are all new to the agent
            var (all, allMore) = Listed(afterLines.Where(l => !l.TextOnly).ToList(), MaxAdded, withSections: true);
            var texts = afterLines.Count(l => l.TextOnly);
            return changes with
            {
                Changed = true,
                WindowClosed = beforeWindowGone ? true : null,
                WindowWas = before.WindowHandle,
                Added = all,
                AddedMore = allMore,
                TextsAddedOrRemoved = texts > 0 ? texts : null
            };
        }

        var (added, removed, updated, moved, ambiguous) = Diff(beforeLines, afterLines);

        // A line missing from a truncated read may lie past its cap: it is not reported gone (or new) for that
        if (after.Elements?.Truncated == true)
        {
            removed.Clear();
        }

        if (before.Elements?.Truncated == true)
        {
            added.Clear();
        }

        var textCount = added.Count(l => l.TextOnly) + removed.Count(l => l.TextOnly);
        added.RemoveAll(l => l.TextOnly);
        removed.RemoveAll(l => l.TextOnly);
        var (addedText, addedMore) = Listed(added, MaxAdded, withSections: true);
        var (removedText, removedMore) = Listed(removed.Select(l => l with { Section = null, Text = l.Identity }).ToList(), MaxRemoved,
            withSections: false);
        var (updatedText, updatedMore) = Listed(updated, MaxUpdated, withSections: false);
        // A title cut at its cap carries a hash of the whole title, so a change past the cut is a changed title too
        var titleWas = before.WindowTitle != after.WindowTitle || before.TitleHash != after.TitleHash
            ? before.WindowTitle ?? string.Empty
            : null;

        changes = changes with
        {
            TitleWas = titleWas,
            Added = addedText,
            AddedMore = addedMore,
            Removed = removedText,
            RemovedMore = removedMore,
            Updated = updatedText,
            UpdatedMore = updatedMore,
            Moved = moved > 0 ? moved : null,
            TextsAddedOrRemoved = textCount > 0 ? textCount : null
        };

        var changed = foreground != null || opened.Count > 0 || closed.Count > 0 || retitled.Count > 0 || focus != null ||
                      valueChanged == true || titleWas != null || added.Count > 0 || removed.Count > 0 || updated.Count > 0 ||
                      textCount > 0;

        if (changed)
        {
            return changes with { Changed = true };
        }

        // A truncated read in which nothing differs may still hide a change past its cap, a read with elements below its last
        // level one among them (the warning then also says what was seen of an element acted on, which may be one of them),
        // a window without elements or popups not read any change at all, a popup list cut a change to the popups
        // past it, an element acted on that no line holds a change to it, a focused element with a toggle, selection, expand
        // state or range value that no line holds a change to that state (its value and text have their own rules; a window
        // or pane focused has none to miss), a line whose states one of the reads did not hold a toggle or a value that
        // changed, lines without a ref that look the same and differ in states which of them changed, a text pane with no
        // lines inside it a change to its text, and a password field acted on a new value: unknown, not unchanged
        var lines = beforeLines.Concat(afterLines).ToList();
        bool Unlisted(DesktopFocus? at) =>
            at is { HasStates: true } f && InWindow(f) && (f.Ref is not { } focusRef || lines.All(l => l.Ref != focusRef));
        unseen ??= truncated == true ? TruncatedUnseen
            : (before.Elements?.DepthLimit ?? after.Elements?.DepthLimit) is { } depth
                ? DepthUnseen(depth, actedOn, beforeLines, afterLines)
            : lines.Count == 0 ? EmptyUnseen
            : popupsUnread ? PopupsUnseen
            : before.PopupsCut || after.PopupsCut ? PopupsCutUnseen
            : actedOn != null && lines.All(l => l.Ref != actedOn) ? ActedOnUnseen
            : actedOn != null && lines.Any(l => l.Ref == actedOn && l.Stamp is { IsPassword: true }) ? PasswordUnseen
            : Unlisted(before.Focus) || Unlisted(after.Focus) ? FocusOutsideUnseen
            : lines.Any(l => l.Stamp is not { StatesRead: true }) ? StatesUnseen
            : ambiguous ? AlikeUnseen
            : TextUnreadIn(beforeLines) || TextUnreadIn(afterLines) ? TextUnseen
            : null;
        return unseen != null ? changes with { Changed = null, Warning = unseen } : changes;
    }

    /// <summary>
    /// Why nothing differing does not mean that nothing changed: a read found, or could not rule out, elements below its last
    /// level (<see cref="DesktopElements.DepthLimit"/>). With an element acted on (<paramref name="actedOn"/>) it also says
    /// what the reads saw of it, since the action is the likeliest thing to have changed it: that it was read and shows no
    /// change in what a read compares (not more: its caret, a selection in its text and its scroll position are not read),
    /// when both reads hold its line at the same bounds with its states read and it is not a password field or a text never
    /// read; or that neither read holds it, so it may itself lie deeper. Otherwise nothing is said of it: bounds that differ
    /// are counted as a move, not a change, but the element is then not as it was. changed stays null in each case: the
    /// action may have changed an element below the last level.
    /// </summary>
    private static string DepthUnseen(int depth, string? actedOn, List<Line> beforeLines, List<Line> afterLines)
    {
        var was = actedOn == null ? -1 : beforeLines.FindIndex(l => l.Ref == actedOn);
        var now = actedOn == null ? -1 : afterLines.FindIndex(l => l.Ref == actedOn);
        if (actedOn != null && was < 0 && now < 0)
        {
            return "changed is null: nothing differs, but the element acted on is not among the elements read (the read stops " +
                   $"at {depth} levels below the window, and it may lie deeper), so a change to it cannot be seen.";
        }

        return was >= 0 && now >= 0 && beforeLines[was].Bounds == afterLines[now].Bounds &&
               WhollyRead(beforeLines, was) && WhollyRead(afterLines, now)
            ? "changed is null: nothing differs, and the element acted on was read and shows no change in what the read " +
              $"compares, but the read stops at {depth} levels below the window, so a change to an element deeper than that " +
              "cannot be seen."
            : $"changed is null: nothing differs, but the read stops at {depth} levels below the window, so a change to an " +
              "element deeper than that cannot be seen.";
    }

    /// <summary>
    /// True when the read holds all it compares of the element of line <paramref name="at"/>: its states and value were read,
    /// it is not a password field, and text that only the Text pattern shows has a text line inside it.
    /// </summary>
    private static bool WhollyRead(List<Line> lines, int at) =>
        lines[at].Stamp is { StatesRead: true, IsPassword: false } stamp && (!stamp.TextUnread || ShowsText(lines, at));

    /// <summary>Why nothing differing does not mean that nothing changed: neither read holds an element.</summary>
    private const string EmptyUnseen =
        "changed is null: nothing differs, but the window exposes no elements, so a change in it cannot be seen.";

    /// <summary>Why nothing differing does not mean that nothing changed: a popups read failed.</summary>
    private const string PopupsUnseen =
        "changed is null: nothing differs, but the popups could not be read, so a popup opened or closed cannot be seen.";

    /// <summary>Why nothing differing does not mean that nothing changed: a read lists fewer popups than are open.</summary>
    private const string PopupsCutUnseen =
        "changed is null: nothing differs, but more popups are open than the read lists, so a change to the others cannot be seen.";

    /// <summary>Why nothing differing does not mean that nothing changed: alike lines without a ref differ in states.</summary>
    private const string AlikeUnseen =
        "changed is null: nothing differs, but two or more elements without a ref look the same and their states differ, so " +
        "which of them changed cannot be told.";

    /// <summary>Why nothing differing does not mean that nothing changed: the element acted on is in neither read.</summary>
    private const string ActedOnUnseen =
        "changed is null: nothing differs, but the element acted on is not among the elements read (it may lie deeper than " +
        "the read goes), so a change to it cannot be seen.";

    /// <summary>Why nothing differing does not mean that nothing changed: the focused element is in the window, in neither read.</summary>
    private const string FocusOutsideUnseen =
        "changed is null: nothing differs, but the focused element is not among the elements read (it may lie deeper than " +
        "the read goes), so a change to it cannot be seen.";

    /// <summary>True when <paramref name="state"/>'s popups read failed: it holds no popups list, and an error says why.</summary>
    private static bool PopupsUnread(DesktopState state) =>
        state.Popups == null && state.Errors?.Any(e => e.Section == "popups") == true;

    /// <summary>
    /// True when both reads have a focus that only its control type and window could match (no ref on either side, and no
    /// name or automation id): another element of the same type is not told from it.
    /// </summary>
    private static bool Indistinct(DesktopFocus? was, DesktopFocus? now) =>
        was != null && now != null && (was.Ref == null || now.Ref == null) &&
        string.IsNullOrEmpty(was.Name) && string.IsNullOrEmpty(was.AutomationId) &&
        string.IsNullOrEmpty(now.Name) && string.IsNullOrEmpty(now.AutomationId);

    /// <summary>Why nothing differing does not mean that nothing changed: the action was on, or the focus is in, a password field.</summary>
    private const string PasswordUnseen =
        "changed is null: nothing differs, but the focus is in, or the action was on, a password field, whose value is never read.";

    /// <summary>Why nothing differing does not mean that nothing changed: a focus read failed.</summary>
    private const string FocusUnseen =
        "changed is null: nothing differs, but the focus could not be read, so a change in the focused element, such as " +
        "typing into it, cannot be seen.";

    /// <summary>
    /// True when <paramref name="state"/> has no focus and cannot say where it is: its focus read failed or ran out of time,
    /// it holds no focus read at all, or it refused the focused element (another app's, or the agent's own) while the window
    /// in front is unknown, the window compared or one of its popups (<paramref name="windows"/>), since the element may then
    /// be in that window. Not when nothing has the focus, nor when a refused focus is in another window in front. A
    /// comparison read always reads the focus, and one it does not hold always comes with its error.
    /// </summary>
    private static bool FocusUnknown(DesktopState state, HashSet<long> windows) =>
        state.Focus == null && (state.Errors?.FirstOrDefault(e => e.Section == "focus") is not { } error ||
            (error.ErrorCode != nameof(UIElementErrorCode.ElementNotFound) &&
             (error.ErrorCode is not (nameof(InputErrorCode.TargetDeniedByPolicy) or nameof(InputErrorCode.TargetIsAgentHost)) ||
              state.Foreground is not { } front || windows.Contains(front.Handle))));

    /// <summary>True when an element of <paramref name="lines"/> has text that only the Text pattern shows, and no text line.</summary>
    private static bool TextUnreadIn(List<Line> lines) =>
        Enumerable.Range(0, lines.Count).Any(i => lines[i].Stamp is { TextUnread: true } && !ShowsText(lines, i));

    /// <summary>True when the line of the element <paramref name="elementRef"/> has a text line inside it.</summary>
    private static bool ShowsText(List<Line> lines, string? elementRef) =>
        elementRef != null && lines.FindIndex(l => l.Ref == elementRef) is var at and >= 0 && ShowsText(lines, at);

    /// <summary>
    /// True when a text line (a text that is not interactable) lies inside the element of line <paramref name="at"/>: its
    /// content shows in the read. Buttons, links and other controls do not show it, nor does what a scroll bar holds.
    /// </summary>
    private static bool ShowsText(List<Line> lines, int at)
    {
        var outer = lines[at];
        var skipDeeperThan = int.MaxValue;
        for (var i = at + 1; i < lines.Count && lines[i].Block == outer.Block && lines[i].Indent > outer.Indent; i++)
        {
            var line = lines[i];
            if (line.Indent > skipDeeperThan)
            {
                continue;
            }

            skipDeeperThan = int.MaxValue;
            if (ControlType(line) == "ScrollBar")
            {
                skipDeeperThan = line.Indent;
            }
            else if (line.TextOnly)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The line's control type: its first word after the ref; empty when the line is only a ref.</summary>
    private static string ControlType(Line line)
    {
        var text = line.Ref != null ? line.Identity[Math.Min(line.Ref.Length + 1, line.Identity.Length)..] : line.Identity;
        var space = text.IndexOf(' ');
        return space < 0 ? text : text[..space];
    }

    /// <summary>Why nothing differing does not mean that nothing changed: an element's content is not a value.</summary>
    private const string TextUnseen =
        "changed is null: nothing differs, but the text of an element in the window (a terminal, a document or an edit without " +
        "a value) is not read, so a change to it cannot be seen.";

    /// <summary>Why nothing differing does not mean that nothing changed: some states or values were not read.</summary>
    private const string StatesUnseen =
        "changed is null: nothing differs, but some elements' states or values were not read.";

    /// <summary>Why nothing differing does not mean that nothing changed: a read stopped at its limit.</summary>
    private const string TruncatedUnseen =
        "changed is null: nothing differs, but a read stopped at its limit, so a change past it cannot be seen.";

    /// <summary>
    /// The lines new, gone and changed, and how many only moved. Ambiguous is true when two or more lines without a ref look
    /// the same in a read and their states differ, so which of them changed cannot be told.
    /// </summary>
    private static (List<Line> Added, List<Line> Removed, List<Line> Updated, int Moved, bool Ambiguous) Diff(
        List<Line> before, List<Line> after)
    {
        var byRef = new Dictionary<string, Line>(StringComparer.Ordinal);
        var unnamed = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in before)
        {
            if (line.Ref is { } elementRef)
            {
                byRef.TryAdd(elementRef, line);
            }
            else
            {
                unnamed[line.Identity] = unnamed.GetValueOrDefault(line.Identity) + 1;
            }
        }

        var added = new List<Line>();
        var updated = new List<Line>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var moved = 0;
        foreach (var line in after)
        {
            if (line.Ref is { } elementRef && byRef.TryGetValue(elementRef, out var was))
            {
                if (!seen.Add(elementRef))
                {
                    continue;
                }

                if (What(was, line) is { } what)
                {
                    updated.Add(line with { Text = $"{SplitFlags(line.Identity).Core} ({what})" });
                }
                else if (was.Bounds != line.Bounds)
                {
                    moved++;
                }
            }
            else if (line.Ref == null && unnamed.GetValueOrDefault(line.Identity) > 0)
            {
                unnamed[line.Identity]--;
            }
            else
            {
                added.Add(line);
            }
        }

        var removed = before.Where(l => l.Ref is { } elementRef ? !seen.Contains(elementRef) : TakeUnnamed(unnamed, l.Identity)).ToList();

        // Lines without a ref are matched by what they show: one line on each side is the same element, and its states are
        // compared; two or more that look the same cannot be paired, so states that differ among them are not guessed at
        var ambiguous = false;
        var afterUnnamed = after.Where(l => l.Ref == null).ToLookup(l => l.Identity, StringComparer.Ordinal);
        foreach (var group in before.Where(l => l.Ref == null).GroupBy(l => l.Identity, StringComparer.Ordinal))
        {
            var now = afterUnnamed[group.Key].ToList();
            if (now.Count == 0)
            {
                continue;
            }

            if (group.Count() == 1 && now.Count == 1)
            {
                if (What(group.First(), now[0]) is { } what)
                {
                    updated.Add(now[0] with { Text = $"{SplitFlags(now[0].Identity).Core} ({what})" });
                }
            }
            else
            {
                ambiguous |= group.Concat(now).Any(l => What(group.First(), l) != null);
            }
        }

        return (added, removed, updated, moved, ambiguous);
    }

    /// <summary>True, once for each line without a ref that the read after did not match.</summary>
    private static bool TakeUnnamed(Dictionary<string, int> left, string identity)
    {
        if (left.GetValueOrDefault(identity) <= 0)
        {
            return false;
        }

        left[identity]--;
        return true;
    }

    /// <summary>
    /// What changed in a line, such as "was 'Old name'", "now disabled", "now on" or "value changed"; null when only its bounds
    /// did. States are compared only when both reads carry them.
    /// </summary>
    private static string? What(Line was, Line now)
    {
        var parts = new List<string>();
        var (wasCore, wasFlags) = SplitFlags(was.Identity);
        var (nowCore, nowFlags) = SplitFlags(now.Identity);
        if (wasCore != nowCore)
        {
            var wasName = QuotedName(wasCore, was.Ref);
            var nowName = QuotedName(nowCore, now.Ref);
            parts.Add("was " + (Without(wasCore, wasName) == Without(nowCore, nowName)
                ? wasName ?? "unnamed"
                : was.Ref is { } elementRef && wasCore.StartsWith(elementRef + " ", StringComparison.Ordinal) ? wasCore[(elementRef.Length + 1)..] : wasCore));
        }

        Flag("disabled", "enabled");
        Flag("offscreen", "onscreen");
        if (was.Stamp is { } a && now.Stamp is { } b)
        {
            State(a.ToggleState, b.ToggleState, s => s switch { 0 => "off", 1 => "on", _ => "indeterminate" });
            State(a.IsSelected, b.IsSelected, s => s ? "selected" : "unselected");
            State(a.ExpandCollapseState, b.ExpandCollapseState, s => s switch
            {
                0 => "collapsed", 1 => "expanded", 2 => "partly expanded", _ => "a leaf"
            });
            if (Differs(a.RangeValue, b.RangeValue) || Differs(a.ValueHash, b.ValueHash))
            {
                parts.Add("value changed");
            }

            // A name or automation id longer than the line shows, changed past the cut: told by its hash
            if (wasCore == nowCore && Differs(a.NameHash, b.NameHash))
            {
                parts.Add("name changed");
            }

            if (wasCore == nowCore && Differs(a.AutomationIdHash, b.AutomationIdHash))
            {
                parts.Add("automation id changed");
            }
        }

        return parts.Count > 0 ? string.Join(", ", parts) : null;

        void Flag(string set, string unset)
        {
            var before = wasFlags.Contains($"[{set}]", StringComparison.Ordinal);
            if (before != nowFlags.Contains($"[{set}]", StringComparison.Ordinal))
            {
                parts.Add("now " + (before ? unset : set));
            }
        }

        void State<TState>(TState? before, TState? after, Func<TState, string> name) where TState : struct
        {
            if (before is { } x && after is { } y && !EqualityComparer<TState>.Default.Equals(x, y))
            {
                parts.Add("now " + name(y));
            }
        }

        static bool Differs<TValue>(TValue? before, TValue? after) where TValue : struct =>
            before.HasValue && after.HasValue && !EqualityComparer<TValue>.Default.Equals(before.Value, after.Value);
    }

    private static string Without(string core, string? name) =>
        name == null ? core : core.Replace(" " + name, string.Empty, StringComparison.Ordinal);

    /// <summary>The line without its trailing flags, and the flags.</summary>
    private static (string Core, string Flags) SplitFlags(string identity)
    {
        var match = FlagsPattern().Match(identity);
        return match.Success ? (identity[..match.Index], match.Value) : (identity, string.Empty);
    }

    /// <summary>The quoted name after the ref and control type, quotes included, or null for an element without one.</summary>
    private static string? QuotedName(string core, string? elementRef)
    {
        var start = elementRef != null && core.StartsWith(elementRef + " ", StringComparison.Ordinal) ? elementRef.Length + 1 : 0;
        var space = core.IndexOf(' ', start);
        if (space < 0 || space + 1 >= core.Length || core[space + 1] != '\'')
        {
            return null;
        }

        for (var i = space + 2; i < core.Length; i++)
        {
            if (core[i] == '\\')
            {
                i++;
            }
            else if (core[i] == '\'')
            {
                return core[(space + 1)..(i + 1)];
            }
        }

        return null;
    }

    /// <summary>The lines as text, at most <paramref name="max"/>, with the header of each section they are in, and how many more.</summary>
    private static (string? Text, int? More) Listed(List<Line> lines, int max, bool withSections)
    {
        if (lines.Count == 0)
        {
            return (null, null);
        }

        var text = new StringBuilder();
        string? section = null;
        foreach (var line in lines.Take(max))
        {
            if (withSections && line.Section != null && line.Section != section)
            {
                section = line.Section;
                Append(section);
            }

            Append(line.Text);
        }

        return (text.ToString(), lines.Count > max ? lines.Count - max : null);

        void Append(string value)
        {
            if (text.Length > 0)
            {
                text.Append('\n');
            }

            text.Append(value);
        }
    }

    /// <summary>
    /// get_desktop_state's element text as lines, without indentation, each with the header line it follows and, from a
    /// comparison read, its stamp.
    /// </summary>
    private static List<Line> Parse(DesktopElements? elements)
    {
        var lines = new List<Line>();
        var text = elements?.Text;
        if (string.IsNullOrEmpty(text))
        {
            return lines;
        }

        string? section = null;
        var block = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith('#'))
            {
                section = line;
                block++;
                continue;
            }

            var space = line.IndexOf(' ');
            var first = space < 0 ? line : line[..space];
            var elementRef = RefPattern().IsMatch(first) ? first : null;
            var bounds = BoundsPattern().Match(line);
            lines.Add(new Line(line, elementRef, bounds.Success ? line.Remove(bounds.Index, bounds.Length) : line,
                bounds.Success ? bounds.Value : null, section) { Indent = raw.Length - raw.TrimStart().Length, Block = block });
        }

        // The stamps follow the lines one for one; a list that does not fit them is not used
        if (elements!.Stamps is { } stamps && stamps.Count == lines.Count)
        {
            for (var i = 0; i < lines.Count; i++)
            {
                lines[i] = lines[i] with { Stamp = stamps[i] };
            }
        }

        return lines;
    }

    private static bool SameElement(DesktopFocus was, DesktopFocus now) =>
        was.Ref != null && now.Ref != null
            ? was.Ref == now.Ref && was.Name == now.Name
            : was.ControlType == now.ControlType && was.Name == now.Name && was.AutomationId == now.AutomationId &&
              was.WindowHandle == now.WindowHandle;

    /// <summary>The focused element as an element line: ref, control type, name and automation id.</summary>
    private static string FocusLine(DesktopFocus focus)
    {
        var line = new StringBuilder();
        if (!string.IsNullOrEmpty(focus.Ref))
        {
            line.Append(focus.Ref).Append(' ');
        }

        line.Append(focus.ControlType);
        if (!string.IsNullOrEmpty(focus.Name))
        {
            line.Append(' ').Append(UIElementTextFormat.Quote(focus.Name));
        }

        if (!string.IsNullOrEmpty(focus.AutomationId))
        {
            line.Append(" aid=").Append(UIElementTextFormat.NeedsQuotes(focus.AutomationId)
                ? UIElementTextFormat.Quote(focus.AutomationId)
                : focus.AutomationId);
        }

        return line.ToString();
    }

    /// <summary>A popup as a line: its ref when it has one, handle, kind and title.</summary>
    private static string PopupLine(ActivePopup popup) =>
        $"{(popup.Ref is { } popupRef ? popupRef + " " : string.Empty)}{popup.Handle} {popup.Kind}" +
        (string.IsNullOrEmpty(popup.Title) ? string.Empty : " " + UIElementTextFormat.Quote(popup.Title));

    /// <summary>An element line: the line, its ref, the line without bounds, the bounds, and the header line it follows.</summary>
    private sealed record Line(string Text, string? Ref, string Identity, string? Bounds, string? Section)
    {
        /// <summary>What a comparison read compares besides the line, or null.</summary>
        public ElementStamp? Stamp { get; init; }

        /// <summary>A text that is not interactable: added or removed, it is counted, not listed.</summary>
        public bool TextOnly => Stamp?.TextOnly == true;

        /// <summary>How far the line was indented in the read.</summary>
        public int Indent { get; init; }

        /// <summary>Which section of the read the line is in, counted from its start: lines inside an element share it.</summary>
        public int Block { get; init; }
    }

    [GeneratedRegex(@"^w\d+e\d+$")]
    private static partial Regex RefPattern();

    // The bounds token is the last before the flags, so a name holding '@1,2 3x4' is never taken for it
    [GeneratedRegex(@" @-?\d+,-?\d+ \d+x\d+(?=(?: \[[a-z]+\])*$)")]
    private static partial Regex BoundsPattern();

    [GeneratedRegex(@"(?: \[[a-z]+\])+$")]
    private static partial Regex FlagsPattern();
}
