using System.Text;
using System.Text.RegularExpressions;
using Helmsman.Models;

namespace Helmsman.Tools;

/// <summary>
/// observe 'changes': two of get_desktop_state's reads of one window, before an action and after it, compared into a small
/// <see cref="ObservedChanges"/>. Element lines are matched by ref (a line without a ref by its text); a line whose bounds
/// alone differ only moved and is counted, not listed.
/// </summary>
/// <remarks>
/// Both reads are get_desktop_state's own, under its target policy, so the comparison holds nothing a 'state' observation
/// would not: the lines removed are lines of the same window, read by the same rules, a moment before.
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
    public static ObservedChanges Compare(DesktopState before, DesktopState after, bool beforeWindowGone)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        var foreground = after.Foreground is { } front && front.Handle != before.Foreground?.Handle ? front : null;
        var beforePopups = before.Popups ?? [];
        var afterPopups = after.Popups ?? [];
        var opened = afterPopups.Where(p => beforePopups.All(b => b.Handle != p.Handle)).Select(PopupLine).ToList();
        var closed = beforePopups.Where(b => afterPopups.All(p => p.Handle != b.Handle)).Select(b => b.Handle).ToList();

        string? focus = null;
        bool? valueChanged = null;
        if (after.Focus is { } now)
        {
            if (before.Focus is not { } was || !SameElement(was, now))
            {
                focus = FocusLine(now);
            }
            else if (now.IsPassword != true && now.ValueStamp != was.ValueStamp)
            {
                valueChanged = true;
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
            Errors: errors);

        var afterLines = Parse(after.Elements?.Text);
        if (after.WindowHandle != before.WindowHandle)
        {
            // Another window was read (the one acted on closed, or another took the front): its lines are all new to the agent
            var (all, allMore) = Listed(afterLines, MaxAdded, withSections: true);
            return changes with
            {
                Changed = true,
                WindowClosed = beforeWindowGone ? true : null,
                WindowWas = before.WindowHandle,
                Added = all,
                AddedMore = allMore
            };
        }

        var (added, removed, updated, moved) = Diff(Parse(before.Elements?.Text), afterLines);
        var (addedText, addedMore) = Listed(added, MaxAdded, withSections: true);
        var (removedText, removedMore) = Listed(removed.Select(l => l with { Section = null, Text = l.Identity }).ToList(), MaxRemoved,
            withSections: false);
        var (updatedText, updatedMore) = Listed(updated, MaxUpdated, withSections: false);
        var titleWas = before.WindowTitle != after.WindowTitle ? before.WindowTitle ?? string.Empty : null;

        changes = changes with
        {
            TitleWas = titleWas,
            Added = addedText,
            AddedMore = addedMore,
            Removed = removedText,
            RemovedMore = removedMore,
            Updated = updatedText,
            UpdatedMore = updatedMore,
            Moved = moved > 0 ? moved : null
        };

        return changes with
        {
            Changed = foreground != null || opened.Count > 0 || closed.Count > 0 || focus != null || valueChanged == true ||
                      titleWas != null || added.Count > 0 || removed.Count > 0 || updated.Count > 0
        };
    }

    /// <summary>The lines new, gone and changed, and how many only moved.</summary>
    private static (List<Line> Added, List<Line> Removed, List<Line> Updated, int Moved) Diff(List<Line> before, List<Line> after)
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

                if (was.Identity != line.Identity)
                {
                    updated.Add(line with { Text = $"{line.Text} ({What(was, line)})" });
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
        return (added, removed, updated, moved);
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

    /// <summary>What a changed line was: "was 'Old name'", "was disabled", or the old line.</summary>
    private static string What(Line was, Line now)
    {
        var parts = new List<string>();
        var (wasCore, wasFlags) = SplitFlags(was.Identity);
        var (nowCore, nowFlags) = SplitFlags(now.Identity);
        if (wasCore != nowCore)
        {
            var wasName = QuotedName(wasCore, was.Ref);
            var nowName = QuotedName(nowCore, now.Ref);
            parts.Add(Without(wasCore, wasName) == Without(nowCore, nowName)
                ? wasName ?? "unnamed"
                : was.Ref is { } elementRef && wasCore.StartsWith(elementRef + " ", StringComparison.Ordinal) ? wasCore[(elementRef.Length + 1)..] : wasCore);
        }

        Flag("disabled", "enabled");
        Flag("offscreen", "onscreen");
        return "was " + string.Join(", ", parts);

        void Flag(string set, string unset)
        {
            var before = wasFlags.Contains($"[{set}]", StringComparison.Ordinal);
            if (before != nowFlags.Contains($"[{set}]", StringComparison.Ordinal))
            {
                parts.Add(before ? set : unset);
            }
        }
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

    /// <summary>get_desktop_state's element text as lines, without indentation, each with the header line it follows.</summary>
    private static List<Line> Parse(string? text)
    {
        var lines = new List<Line>();
        if (string.IsNullOrEmpty(text))
        {
            return lines;
        }

        string? section = null;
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
                continue;
            }

            var space = line.IndexOf(' ');
            var first = space < 0 ? line : line[..space];
            var elementRef = RefPattern().IsMatch(first) ? first : null;
            var bounds = BoundsPattern().Match(line);
            lines.Add(new Line(line, elementRef, bounds.Success ? line.Remove(bounds.Index, bounds.Length) : line,
                bounds.Success ? bounds.Value : null, section));
        }

        return lines;
    }

    private static bool SameElement(DesktopFocus was, DesktopFocus now) =>
        was.Ref != null && now.Ref != null
            ? was.Ref == now.Ref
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
    private sealed record Line(string Text, string? Ref, string Identity, string? Bounds, string? Section);

    [GeneratedRegex(@"^w\d+e\d+$")]
    private static partial Regex RefPattern();

    // The bounds token is the last before the flags, so a name holding '@1,2 3x4' is never taken for it
    [GeneratedRegex(@" @-?\d+,-?\d+ \d+x\d+(?=(?: \[[a-z]+\])*$)")]
    private static partial Regex BoundsPattern();

    [GeneratedRegex(@"(?: \[[a-z]+\])+$")]
    private static partial Regex FlagsPattern();
}
