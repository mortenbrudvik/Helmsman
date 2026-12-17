using System.Text.RegularExpressions;
using Helmsman.Models;

namespace Helmsman.Tools;

/// <summary>
/// The elements nearest to criteria that matched none, for element_action's ElementNotFound: interactable, enabled, on-screen
/// elements of the window, those whose name equals the name asked for or holds it (or is held by it), ignoring case, first,
/// then the closest by shared words and edit distance; an element of the control type asked for goes before one of another.
/// </summary>
/// <remarks>
/// The elements come from the element search, under the server's target policy, so an app the policy refuses is never listed.
/// A line has the ref, the control type and the name only: never a value, so never a password field's.
/// </remarks>
public static class ElementCandidates
{
    /// <summary>The most candidates listed.</summary>
    public const int MaxCandidates = 8;

    /// <summary>The shortest name that counts as held by the name asked for ("B" is not near "Bold").</summary>
    private const int MinHeldLength = 3;

    /// <summary>The shortest word of the name asked for that the search by words looks for.</summary>
    private const int MinWordLength = 3;

    /// <summary>The patterns that make an element something an action can be taken on.</summary>
    private static readonly HashSet<string> ActionPatterns = new(StringComparer.Ordinal)
    {
        "Invoke", "Toggle", "Value", "SelectionItem", "ExpandCollapse", "RangeValue"
    };

    /// <summary>
    /// At most <see cref="MaxCandidates"/> lines, nearest first, such as <c>w1e5 Button 'Save as'</c>; empty when nothing in
    /// <paramref name="elements"/> is near enough to list.
    /// </summary>
    /// <param name="wanted">The name asked for, else the AutomationId; null lists the interactable elements of the types asked for.</param>
    /// <param name="controlTypes">The control types asked for, or null.</param>
    public static IReadOnlyList<string> Rank(IEnumerable<FoundElement> elements, string? wanted, IReadOnlyCollection<string>? controlTypes)
    {
        ArgumentNullException.ThrowIfNull(elements);
        var target = string.IsNullOrWhiteSpace(wanted) ? null : wanted.Trim();
        return elements
            .Where(e => e.Ref != null && e.IsEnabled && !e.IsOffscreen && e.Patterns.Any(ActionPatterns.Contains))
            .DistinctBy(e => e.Ref, StringComparer.Ordinal)
            .Select(e => (Element: e, Label: !string.IsNullOrWhiteSpace(e.Name) ? e.Name! : e.AutomationId ?? string.Empty))
            .Select(c => (c.Element, c.Label, Tier: Tier(c.Label, target), Score: target == null ? 0 : Similarity(c.Label, target),
                OtherType: controlTypes is { Count: > 0 } && !controlTypes.Contains(c.Element.ControlType, StringComparer.OrdinalIgnoreCase)))
            .Where(c => target == null ? !c.OtherType : c.Tier < 2 || c.Score >= 0.34)
            .OrderBy(c => c.Tier)
            .ThenBy(c => c.OtherType)
            .ThenByDescending(c => c.Score)
            .Take(MaxCandidates)
            .Select(c => Line(c.Element))
            .ToList();
    }

    /// <summary>0: the same name, ignoring case; 1: one holds the other; 2: neither.</summary>
    private static int Tier(string label, string? target)
    {
        if (target == null || label.Length == 0)
        {
            return 2;
        }

        if (string.Equals(label, target, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return label.Contains(target, StringComparison.OrdinalIgnoreCase) ||
               (label.Length >= MinHeldLength && target.Contains(label, StringComparison.OrdinalIgnoreCase))
            ? 1
            : 2;
    }

    /// <summary>
    /// A name pattern (regex, ignoring case) that matches a name with a word starting as one of <paramref name="name"/>'s words
    /// of three characters or more, such as <c>\b(?:Save|draft)</c>; the whole name when it has no such word; null when empty.
    /// </summary>
    public static string? WordsPattern(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var words = name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(w => w.Trim(Punctuation)).Where(w => w.Length >= MinWordLength).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(Regex.Escape).ToList();
        return words.Count switch
        {
            0 => Regex.Escape(name.Trim()),
            1 => $@"\b{words[0]}",
            _ => $@"\b(?:{string.Join('|', words)})"
        };
    }

    private static readonly char[] Punctuation = ['.', ',', ':', ';', '!', '?', '(', ')', '[', ']', '\'', '"', '&', '-', '_', '/'];

    /// <summary>How alike two names are, 0 to 1: the larger of the share of words they have in common and one less the edit distance per character.</summary>
    public static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0)
        {
            return 0;
        }

        var x = a.ToUpperInvariant();
        var y = b.ToUpperInvariant();
        var separators = new[] { ' ', '_', '-', '.', ',', ':', '&', '/' };
        var wordsA = x.Split(separators, StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var wordsB = y.Split(separators, StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var shared = wordsA.Count == 0 || wordsB.Count == 0 ? 0 : (double)wordsA.Intersect(wordsB).Count() / Math.Max(wordsA.Count, wordsB.Count);
        return Math.Max(shared, 1 - (double)Distance(x, y) / Math.Max(x.Length, y.Length));
    }

    /// <summary>The edit distance of two strings (Levenshtein), on names cut to 64 characters so it stays cheap.</summary>
    private static int Distance(string a, string b)
    {
        a = a.Length > 64 ? a[..64] : a;
        b = b.Length > 64 ? b[..64] : b;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    /// <summary>A candidate as a line: ref, control type and name (else its AutomationId).</summary>
    private static string Line(FoundElement element)
    {
        var line = $"{element.Ref} {element.ControlType}";
        if (!string.IsNullOrEmpty(element.Name))
        {
            return $"{line} {UIElementTextFormat.Quote(element.Name)}";
        }

        return string.IsNullOrEmpty(element.AutomationId)
            ? line
            : $"{line} aid={(UIElementTextFormat.NeedsQuotes(element.AutomationId) ? UIElementTextFormat.Quote(element.AutomationId) : element.AutomationId)}";
    }
}
