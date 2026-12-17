using Helmsman.Models;

namespace Helmsman.Infrastructure;

/// <summary>
/// The tools a server serves, as the user chose them in the server's environment (roadmap M2.14):
/// <list type="bullet">
/// <item><see cref="ToolsetsVariable"/>: the toolsets, separated by commas, semicolons or spaces. <c>default</c> stands
/// for the toolsets that are on by default and <c>all</c> for every toolset. <c>+name</c> adds a toolset and <c>-name</c>
/// removes one; with only such entries they change the default (<c>-browser,-process</c>). Not set: the default
/// toolsets. The always-on toolset is always served. A preset of the catalog (<see cref="ToolsetCatalog.Presets"/>, such as
/// <c>lean</c>) is a base like <c>default</c> that names single tools: its tools are served, and the other tools of their
/// toolsets are left out (<see cref="LeftOutByPreset"/>) unless a toolset is named or added whole beside it
/// (<c>lean,+browser</c>). <c>+preset</c> adds a preset's tools; <c>-preset</c> cannot remove them and fails closed.</item>
/// <item><see cref="ExcludeToolsVariable"/>: tools to leave out, whatever their toolset, by tool name or by toolset name
/// (every tool of that toolset, and the tools that moved out of it); the catalog's always-served tool (get_server_info)
/// stays. A tool that the toolsets in force do not serve can be excluded too (a name written before the tool moved to an
/// opt-in toolset, roadmap M6.1): it is no error.</item>
/// <item><see cref="ReadOnlyVariable"/>: <c>1</c> serves only the tools whose [McpServerTool] sets ReadOnly = true (their
/// tools/list annotation readOnlyHint).</item>
/// </list>
/// A tool that moved out of a toolset (<see cref="ToolsetCatalog.MovedTools"/>, roadmap M6.1) is served only while the
/// toolset it came from is on too, so no configuration (<c>all</c> included) serves a tool it did not serve before the move;
/// get_server_info says where each moved tool went while its toolset is off (<see cref="Moved"/>). A name a major release
/// removed (<see cref="ToolsetCatalog.RetiredNames"/>) is a known name that serves nothing: excluding it, or adding or
/// removing it as a toolset, changes nothing and does not fail closed.
/// A name that is not a toolset or tool is ignored with a warning (logged at start, reported by get_server_info), as long
/// as ignoring it serves fewer tools, not more. The variables exist to restrict the server, so a value that cannot be
/// read fails closed: when a <c>-name</c> of <see cref="ToolsetsVariable"/> names no toolset (the user meant to remove
/// one), or a plain name names none and no other plain name is valid (the user meant to replace the default), or an entry
/// of <see cref="ExcludeToolsVariable"/> names no tool or toolset (the user meant to remove something), only the
/// always-on toolset is served. An unknown <c>+name</c> is ignored: it only asked for more. The agent can still call get_server_info, whose
/// warnings say what was wrong, and tell the user; a server that refused to start would only show the client a failed
/// connection, with the reason on a stderr the user may never see.
/// An app that embeds the engine chooses in code instead: <see cref="For"/> takes toolsets, excluded tools and read-only mode
/// as the variables do, and <see cref="Only"/> takes exactly the catalog's tools to serve. Both throw on a name the catalog
/// does not know, since code that configures the engine should fail at once rather than serve less than it meant. No
/// selection hides a tool the catalog does not know, such as an embedding app's own tool on the same MCP server. An embedded
/// engine never reads the three variables itself, ReadEnvironment or not: the selection passed to AddHelmsmanTools decides,
/// and only <see cref="FromEnvironment()"/> reads them.
/// </summary>
public sealed class ToolsetSelection
{
    public const string ToolsetsVariable = SettingNames.Toolsets;
    public const string ExcludeToolsVariable = SettingNames.ExcludeTools;
    public const string ReadOnlyVariable = SettingNames.ReadOnly;

    /// <summary>The <see cref="ToolsetsVariable"/> entry for the toolsets that are on by default.</summary>
    public const string DefaultKeyword = "default";

    /// <summary>The <see cref="ToolsetsVariable"/> entry for every toolset.</summary>
    public const string AllKeyword = "all";

    /// <summary>"options": the <see cref="Source"/> of a selection made in code with <see cref="For"/>.</summary>
    public const string OptionsSource = "options";

    /// <summary>"allow-list": the <see cref="Source"/> of a selection made in code with <see cref="Only"/>.</summary>
    public const string OnlySource = "allow-list";

    /// <summary>What the warnings of a selection made with <see cref="For"/> name as the setting they are about.</summary>
    private const string ForName = "ToolsetSelection.For";

    private static readonly char[] Separators = [',', ';', ' ', '\t', '\r', '\n'];
    private static readonly string[] OnValues = ["1", "true", "yes", "on"];
    private static readonly string[] OffValues = ["0", "false", "no", "off"];

    private readonly HashSet<string> _enabled;
    private readonly HashSet<string> _excluded;

    /// <summary>The tools of enabled toolsets that the presets chosen leave out (<see cref="LeftOutByPreset"/>).</summary>
    private readonly HashSet<string> _leftOut;

    /// <summary>
    /// When a preset is the base: the toolsets the user removed (-name), the only ones of the toolsets that are off that
    /// the user turned off; the others are off because the preset does not use them. Null when no preset is the base.
    /// </summary>
    private readonly HashSet<string>? _removedFromPreset;

    /// <summary>The only tools served (<see cref="Only"/>), or null when the toolsets decide.</summary>
    private readonly HashSet<string>? _only;

    /// <summary>True when <see cref="FromEnvironment(Func{string, string?}?, ToolsetCatalog)"/> made the selection.</summary>
    private bool _readTheVariables;

    /// <summary>The reader it read the variables through (null: the process environment).</summary>
    private Func<string, string?>? _environment;

    /// <summary>
    /// A selection of <paramref name="enabled"/>, the toolsets in force: each factory adds the always-on toolset itself, but
    /// <see cref="Only"/>, which serves <paramref name="only"/> and nothing else.
    /// </summary>
    private ToolsetSelection(
        ToolsetCatalog catalog,
        IEnumerable<string> enabled,
        string source,
        IReadOnlyList<string> excludedTools,
        bool readOnly,
        IReadOnlyList<string> warnings,
        HashSet<string>? only = null,
        ToolsetChoice? choice = null)
    {
        Catalog = catalog;
        Presets = choice?.Presets ?? [];
        LeftOutByPreset = choice?.LeftOut ?? [];
        _leftOut = new HashSet<string>(LeftOutByPreset, StringComparer.OrdinalIgnoreCase);
        _removedFromPreset = choice?.RemovedFromPreset is { } removed
            ? new HashSet<string>(removed, StringComparer.OrdinalIgnoreCase)
            : null;
        _enabled = new HashSet<string>(enabled, StringComparer.OrdinalIgnoreCase);
        Enabled = catalog.Toolsets.Select(t => t.Name).Where(_enabled.Contains).ToList();
        Disabled = catalog.Toolsets.Select(t => t.Name).Where(name => !_enabled.Contains(name)).ToList();
        Source = source;
        ExcludedTools = excludedTools;
        _excluded = new HashSet<string>(excludedTools, StringComparer.OrdinalIgnoreCase);
        ReadOnly = readOnly;
        Warnings = warnings;
        _only = only;
        Moved = only == null ? MovedNotes() : null;
    }

    /// <summary>The toolsets the selection was made from.</summary>
    public ToolsetCatalog Catalog { get; }

    /// <summary>The toolsets that are served, in catalog order.</summary>
    public IReadOnlyList<string> Enabled { get; }

    /// <summary>The toolsets that are not served, in catalog order.</summary>
    public IReadOnlyList<string> Disabled { get; }

    /// <summary>
    /// "default" (<see cref="ToolsetsVariable"/> not set), <see cref="ToolsetsVariable"/>, <see cref="ExcludeToolsVariable"/>
    /// (an entry it could not read left only the always-on toolset on), "all" (<see cref="All"/>), "options" (<see cref="For"/>)
    /// or "allow-list" (<see cref="Only"/>).
    /// </summary>
    public string Source { get; }

    /// <summary>
    /// The tools <see cref="ExcludeToolsVariable"/> (or <see cref="For"/>'s excludedTools) leaves out, as the catalog names them;
    /// for <see cref="Only"/>, the tools of the toolsets in force that it does not name.
    /// </summary>
    public IReadOnlyList<string> ExcludedTools { get; }

    /// <summary>
    /// The presets the selection starts from or adds (<see cref="ToolsetCatalog.Presets"/>), such as lean; empty when none.
    /// </summary>
    public IReadOnlyList<string> Presets { get; }

    /// <summary>
    /// The tools of the toolsets in force that the presets leave out, because no toolset was named or added whole beside
    /// them, in catalog order; empty when no preset is chosen. HELMSMAN_EXCLUDE_TOOLS and read-only mode apply on top.
    /// </summary>
    public IReadOnlyList<string> LeftOutByPreset { get; }

    /// <summary>True when only the tools annotated readOnlyHint are served (<see cref="ReadOnlyVariable"/>).</summary>
    public bool ReadOnly { get; }

    /// <summary>The entries that were ignored or read in a way the user may not expect, one sentence each.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>
    /// Where the tools that moved out of a toolset in force went (roadmap M6.1), one sentence per toolset that is off and
    /// holds such tools: the toolset, how to turn it on, and each tool with its replacement, if any. A tool the user
    /// excluded, or whose former toolset is off too, is left out. Null when there is none: get_server_info reports it, so an
    /// agent that looks for set_windows_bounds_batch learns that the windows-batch toolset serves it.
    /// </summary>
    public IReadOnlyList<string>? Moved { get; }

    /// <summary>
    /// One line for the end of the server instructions when tools that the default serves are off: the instructions name
    /// tools of the loop, such as focus_window and mouse_click, and the agent must not look for the missing ones. A preset
    /// chose a short list for speed, so its sentence names the served tools to use instead (<see cref="ToolPreset.Substitutes"/>)
    /// and how the user adds a toolset. What the user turned off (a toolset that is on by default, read-only mode, excluded
    /// tools) is a rule, so its sentence says to skip those steps and never work around them. Null when nothing the default
    /// serves is off (an opt-in toolset that is off is not mentioned).
    /// </summary>
    public string? InstructionsNote
    {
        get
        {
            var parts = new List<string>();
            var off = Disabled.Where(name => Catalog.Find(name)!.OnByDefault).ToList();
            // Under a preset base, a toolset the preset does not use is off because of the preset, not turned off by the user
            var turnedOff = _removedFromPreset == null ? off : off.Where(_removedFromPreset.Contains).ToList();
            if (turnedOff.Count > 0)
            {
                parts.Add($"the toolset{(turnedOff.Count == 1 ? "" : "s")} {string.Join(", ", turnedOff)}");
            }

            if (ReadOnly)
            {
                parts.Add("every tool that changes something (read-only mode)");
            }

            // A tool the toolsets in force do not serve anyway (an opt-in toolset's) was not turned off by excluding it
            var excluded = ExcludedTools.Where(ServedByToolsets).ToList();
            if (excluded.Count > 0)
            {
                parts.Add($"the tool{(excluded.Count == 1 ? "" : "s")} {string.Join(", ", excluded)}");
            }

            var sentences = new List<string>();
            var presetLeavesOut = Presets.Count > 0 && (LeftOutByPreset.Count > 0 || turnedOff.Count < off.Count);
            if (presetLeavesOut)
            {
                sentences.Add(PresetNote());
            }

            if (parts.Count > 0)
            {
                // Beside a preset's substitutes the rule names whose tools it is about, so it does not forbid them
                sentences.Add($"The user turned off {string.Join("; ", parts)}. Skip the steps above whose tools are missing from " +
                              $"your tool list, never work around {(presetLeavesOut ? "a tool the user turned off" : "a missing tool")} " +
                              "(for example with key chords), and tell the user when the task needs one.");
            }

            return sentences.Count == 0 ? null : string.Join(" ", sentences);
        }
    }

    /// <summary>
    /// The sentences of <see cref="InstructionsNote"/> about the presets: their short list, the tools to use instead of the
    /// ones they leave out, and how the user adds a toolset (no variable for a selection made in code).
    /// </summary>
    private string PresetNote()
    {
        var substitutes = Presets.Select(name => Catalog.FindPreset(name)?.Substitutes).OfType<string>();
        var addToolset = Source == OptionsSource ? "" : $" ({ToolsetsVariable}={string.Join(",", Presets)},+name)";
        return string.Join(" ",
        [
            $"The {string.Join(" and ", Presets)} preset{(Presets.Count == 1 ? " serves" : "s serve")} a short tool list.",
            .. substitutes,
            $"Skip a step whose tool is missing otherwise and tell the user, who can add its toolset{addToolset}.",
        ]);
    }

    /// <summary>
    /// Every toolset, nothing excluded, not read-only: the whole tool surface. The registration uses it when it is given
    /// no selection, so the tests, the tools/list snapshot and the CI guard (HELMSMAN_TOOLSETS=all) see every tool.
    /// </summary>
    public static ToolsetSelection All(ToolsetCatalog? catalog = null)
    {
        var toolsets = catalog ?? Toolsets.Server;
        return new ToolsetSelection(toolsets, toolsets.Toolsets.Select(t => t.Name), AllKeyword, [], readOnly: false, []);
    }

    /// <summary>The selection the server's environment makes from <see cref="Toolsets.Server"/>.</summary>
    public static ToolsetSelection FromEnvironment() => FromEnvironment(null, Toolsets.Server);

    /// <summary>
    /// The selection the variables <paramref name="environment"/> returns (the server's environment when null) make from
    /// <paramref name="catalog"/>.
    /// </summary>
    public static ToolsetSelection FromEnvironment(Func<string, string?>? environment, ToolsetCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        var warnings = new List<string>();
        var (choice, source) = ReadToolsets(SettingNames.Read(environment, ToolsetsVariable), catalog, warnings);
        var (excluded, unreadable) = ReadExcludedTools(Split(SettingNames.Read(environment, ExcludeToolsVariable)), catalog, warnings,
            ExcludeToolsVariable);
        if (unreadable.Count > 0)
        {
            // Fail closed, as for an unknown -name of HELMSMAN_TOOLSETS: the entry was meant to remove a tool or toolset
            warnings.Add($"{ExcludeToolsVariable}: ignoring {string.Join(", ", unreadable.Select(e => $"'{e}'"))} could serve tools " +
                         $"the user meant to turn off, so only the '{catalog.AlwaysOn}' toolset is on, to be safe. Correct the " +
                         "value to serve more tools.");
            (choice, source) = (ToolsetChoice.AlwaysOnOnly(catalog), ExcludeToolsVariable);
        }

        var readOnly = ReadReadOnly(SettingNames.Read(environment, ReadOnlyVariable), warnings);
        // The always-on toolset is served whatever the value names or removes
        var selection = new ToolsetSelection(catalog, choice.Enabled.Append(catalog.AlwaysOn), source, excluded, readOnly, warnings,
            choice: choice)
        {
            _readTheVariables = true,
            _environment = environment,
        };
        warnings.AddRange(selection.MovedWarnings(ToolsetsVariable));
        return selection;
    }

    /// <summary>
    /// True when the selection was read from the toolset variables through <paramref name="environment"/>, the same reader
    /// (null: the process environment), so the old names of those variables in it were read: an embedded engine warns about
    /// them only then (EngineRegistration), since it never reads them itself.
    /// </summary>
    internal bool WasReadThrough(Func<string, string?>? environment) =>
        _readTheVariables && ReferenceEquals(_environment, environment);

    /// <summary>
    /// The selection an app that embeds the engine makes in code, as <see cref="ToolsetsVariable"/>,
    /// <see cref="ExcludeToolsVariable"/> and <see cref="ReadOnlyVariable"/> would make it: the toolsets
    /// <paramref name="toolsets"/> names (null: the toolsets that are on by default) and the always-on one, or the tools of a
    /// preset it names (such as <see cref="Toolsets.LeanPreset"/>) with the toolsets it names whole, without
    /// <paramref name="excludedTools"/> (tool names, or toolset names that stand for every tool of the toolset and every tool
    /// that moved out of it; the always-served tool stays, with a warning), and only the tools annotated read-only when
    /// <paramref name="readOnly"/> is true. A tool that moved out of a toolset is served only while the toolset it came from is
    /// on too, as with the variables. <see cref="Source"/> is "options".
    /// </summary>
    /// <param name="toolsets">Toolset and preset names, in any case; no keywords ("default", "all") and no "+" or "-".</param>
    /// <param name="excludedTools">Tool or toolset names to leave out.</param>
    /// <param name="readOnly">True to serve only the tools annotated read-only.</param>
    /// <param name="catalog">The toolsets; <see cref="Toolsets.Server"/> when null.</param>
    /// <exception cref="ArgumentException">
    /// A name is not a toolset or preset (of <paramref name="toolsets"/>) or a tool or toolset (of <paramref name="excludedTools"/>) of the
    /// catalog; a name a major release removed counts as unknown. The message names every such name.
    /// </exception>
    public static ToolsetSelection For(IEnumerable<string>? toolsets = null, IEnumerable<string>? excludedTools = null,
        bool readOnly = false, ToolsetCatalog? catalog = null)
    {
        var toolsetCatalog = catalog ?? Toolsets.Server;
        var named = toolsets?.ToList();
        var excludedNames = excludedTools?.ToList() ?? [];

        var unknownToolsets = (named ?? [])
            .Where(name => string.IsNullOrWhiteSpace(name)
                || (toolsetCatalog.Find(name) == null && toolsetCatalog.FindPreset(name) == null))
            .ToList();
        var unknownExcluded = excludedNames
            .Where(name => string.IsNullOrWhiteSpace(name) || (toolsetCatalog.Find(name) == null && toolsetCatalog.ToolsetOf(name) == null))
            .ToList();
        if (unknownToolsets.Count > 0 || unknownExcluded.Count > 0)
        {
            var problems = new List<string>();
            if (unknownToolsets.Count > 0)
            {
                var kind = toolsetCatalog.Presets.Count == 0 ? "" : " or preset";
                var verb = unknownToolsets.Count == 1 ? $"is not a toolset{kind}" : $"are not toolsets{kind}s";
                problems.Add($"{List(unknownToolsets)} {verb}");
            }

            if (unknownExcluded.Count > 0)
            {
                problems.Add($"{List(unknownExcluded)} (excluded) {(unknownExcluded.Count == 1 ? "is not a tool or toolset" : "are not tools or toolsets")}");
            }

            throw new ArgumentException(
                $"{string.Join("; ", problems)} of this catalog. The toolsets are " +
                $"{string.Join(", ", toolsetCatalog.Toolsets.Select(t => t.Name).Order(StringComparer.Ordinal))}" +
                (toolsetCatalog.Presets.Count == 0
                    ? "."
                    : $"; the presets are {string.Join(", ", toolsetCatalog.Presets.Select(p => p.Name))}."),
                unknownToolsets.Count > 0 ? nameof(toolsets) : nameof(excludedTools));
        }

        var whole = (named ?? toolsetCatalog.Toolsets.Where(t => t.OnByDefault).Select(t => t.Name))
            .Where(name => toolsetCatalog.Find(name) != null)
            .Select(name => toolsetCatalog.Find(name)!.Name);
        var presets = (named ?? []).Select(toolsetCatalog.FindPreset).OfType<ToolPreset>();
        var choice = ToolsetChoice.Compose(toolsetCatalog, whole, presets, removed: [], presetIsBase: true);
        var warnings = new List<string>();
        var (excluded, _) = ReadExcludedTools(excludedNames, toolsetCatalog, warnings, ForName);
        var selection = new ToolsetSelection(toolsetCatalog, choice.Enabled.Append(toolsetCatalog.AlwaysOn), OptionsSource, excluded,
            readOnly, warnings, choice: choice);
        warnings.AddRange(selection.MovedWarnings(ForName));
        return selection;
    }

    /// <summary>
    /// Exactly the catalog's tools <paramref name="toolNames"/> names, and no other of them, now or after a later release adds
    /// tools: not even the always-served tool (get_server_info) unless it is named, and a tool that moved out of a toolset is
    /// served when it is named, whatever toolset it came from. A later release's tools are covered because every tool the
    /// server registers is in <see cref="Toolsets.Server"/> (ToolsetContractTests keeps it so). A tool the catalog does not
    /// know is not the selection's to hide, as for the other selections: the app's own tools on the same MCP server
    /// (<c>WithTools&lt;MyAppTools&gt;()</c> beside <c>AddHelmsmanTools</c>) stay served. Read-only mode does not apply. For the
    /// reports (get_server_info, the log at start and the line the server instructions get), <see cref="Enabled"/> is the
    /// toolsets that hold a named tool, <see cref="Disabled"/> the others, and <see cref="ExcludedTools"/> the tools of
    /// <see cref="Enabled"/> that are not named. <see cref="Source"/> is <see cref="OnlySource"/>, "allow-list".
    /// </summary>
    /// <param name="toolNames">The tools to serve, in any case.</param>
    /// <param name="catalog">The toolsets; <see cref="Toolsets.Server"/> when null.</param>
    /// <exception cref="ArgumentException">A name is not a tool of the catalog; the message names every such name.</exception>
    public static ToolsetSelection Only(IEnumerable<string> toolNames, ToolsetCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(toolNames);
        var toolsetCatalog = catalog ?? Toolsets.Server;
        var names = toolNames.ToList();

        var unknown = names.Where(name => string.IsNullOrWhiteSpace(name) || toolsetCatalog.ToolsetOf(name) == null).ToList();
        if (unknown.Count > 0)
        {
            throw new ArgumentException(
                $"{List(unknown)} {(unknown.Count == 1 ? "is not a tool" : "are not tools")} of this catalog.", nameof(toolNames));
        }

        var only = new HashSet<string>(
            names.Select(name => toolsetCatalog.ToolNames.First(tool => string.Equals(tool, name, StringComparison.OrdinalIgnoreCase))),
            StringComparer.OrdinalIgnoreCase);
        var enabled = toolsetCatalog.Toolsets.Where(toolset => toolset.Tools.Any(only.Contains)).ToList();
        var excluded = enabled.SelectMany(toolset => toolset.Tools).Where(tool => !only.Contains(tool)).ToList();
        return new ToolsetSelection(toolsetCatalog, enabled.Select(t => t.Name), OnlySource, excluded, readOnly: false, [], only);
    }

    /// <summary>
    /// True when the tool is served. A tool that no toolset names is not the toolsets' to hide (the production catalog names
    /// every tool; an embedding app's own tools on the same server are served). Of the catalog's tools, a selection made with
    /// <see cref="Only"/> serves exactly those it names. Otherwise: it is the catalog's always-served tool, or it is not
    /// excluded, it is annotated read-only when the selection is read-only, and its toolset is enabled.
    /// </summary>
    public bool Serves(string toolName, bool readOnlyHint)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        if (_only != null)
        {
            return _only.Contains(toolName) || Catalog.ToolsetOf(toolName) == null;
        }

        if (string.Equals(toolName, Catalog.AlwaysServedTool, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (_excluded.Contains(toolName) || (ReadOnly && !readOnlyHint))
        {
            return false;
        }

        return ServedByToolsets(toolName);
    }

    /// <summary>
    /// True when the toolsets in force serve the tool, whatever HELMSMAN_EXCLUDE_TOOLS and HELMSMAN_READ_ONLY say: its toolset is on,
    /// and so is the toolset it moved out of, if it moved (roadmap M6.1), and no preset leaves it out. A tool that no toolset
    /// names is served.
    /// </summary>
    private bool ServedByToolsets(string toolName)
    {
        if (Catalog.ToolsetOf(toolName) is not { } toolset)
        {
            return true;
        }

        return _enabled.Contains(toolset.Name) && !_leftOut.Contains(toolName)
            && (Catalog.MoveOf(toolName) is not { } move || _enabled.Contains(move.FormerToolset));
    }

    /// <summary>
    /// One sentence per toolset that is off and holds tools that moved out of a toolset in force, unless the user excluded
    /// them (<see cref="Moved"/>). A toolset a preset serves only some tools of is not in force for this: the user did not
    /// ask for it, so its moved tools are not out of the user's reach (lean serves focus_window, not the windows toolset).
    /// </summary>
    private List<string>? MovedNotes()
    {
        // A selection made in code (For) has no variable the agent could tell the user to set
        var byOptions = Source == OptionsSource;
        var notes = Catalog.Toolsets
            .Where(toolset => !_enabled.Contains(toolset.Name))
            .Select(toolset => (Toolset: toolset, Tools: Catalog.MovedTools
                .Where(move => Catalog.ToolsetOf(move.Tool) == toolset && ServedWhole(move.FormerToolset) && !_excluded.Contains(move.Tool))
                .ToList()))
            .Where(group => group.Tools.Count > 0)
            .Select(group => $"In the {group.Toolset.Name} toolset, which is off" +
                             (byOptions ? "" : $" ({ToolsetsVariable}=+{group.Toolset.Name} serves it)") +
                             $": {string.Join(", ", group.Tools.Select(Describe))}.")
            .ToList();
        return notes.Count == 0 ? null : notes;
    }

    /// <summary>
    /// The warnings about moved tools (roadmap M6.1), each starting with <paramref name="setting"/> (the variable, or
    /// ToolsetSelection.For): a toolset that is on serves some of its tools only with the toolset they moved out of, which is
    /// off; and tools that something replaced are turned on, which a later release removes. No move of the server's catalog
    /// has a replacement since 3.0.0 (<see cref="MovedTool.Replacement"/>), so the second never fires for it; it is kept for a
    /// later move that replaces a tool.
    /// </summary>
    private IEnumerable<string> MovedWarnings(string setting)
    {
        var notServed = Catalog.MovedTools
            .Where(move => _enabled.Contains(Catalog.ToolsetOf(move.Tool)!.Name) && !_enabled.Contains(move.FormerToolset) &&
                           !_excluded.Contains(move.Tool))
            .GroupBy(move => (Toolset: Catalog.ToolsetOf(move.Tool)!.Name, move.FormerToolset));
        foreach (var group in notServed)
        {
            yield return $"{setting}: {string.Join(", ", group.Select(move => move.Tool))} of the '{group.Key.Toolset}' " +
                         $"toolset {(group.Count() == 1 ? "is" : "are")} served only together with the '{group.Key.FormerToolset}' " +
                         $"toolset {(group.Count() == 1 ? "it" : "they")} moved out of, which is off.";
        }

        var replaced = Catalog.MovedTools.Where(move => move.Replacement != null && Serves(move.Tool, readOnlyHint: true)).ToList();
        if (replaced.Count > 0)
        {
            yield return $"{setting} turns on tools that were replaced and will be removed in the next major release: " +
                         $"{string.Join(", ", replaced.Select(Describe))}. Use the replacements.";
        }
    }

    /// <summary>True when the toolset is on and no preset leaves a tool of it out.</summary>
    private bool ServedWhole(string toolsetName) =>
        _enabled.Contains(toolsetName) && !Catalog.Find(toolsetName)!.Tools.Any(_leftOut.Contains);

    private static string Describe(MovedTool move) =>
        move.Replacement is { } replacement ? $"{move.Tool} (use {replacement})" : move.Tool;

    private static (ToolsetChoice Choice, string Source) ReadToolsets(string? value, ToolsetCatalog catalog, List<string> warnings)
    {
        var defaults = catalog.Toolsets.Where(t => t.OnByDefault).Select(t => t.Name).ToList();
        var entries = Split(value);
        if (entries.Count == 0)
        {
            return (ToolsetChoice.Whole(defaults), DefaultKeyword);
        }

        var named = new List<string>();
        var added = new List<string>();
        var removed = new List<string>();
        var namedPresets = new List<ToolPreset>();
        var addedPresets = new List<ToolPreset>();
        var unknown = new List<string>();
        foreach (var entry in entries)
        {
            var name = entry.TrimStart('-', '+');
            IReadOnlyList<string>? toolsets = name.ToLowerInvariant() switch
            {
                DefaultKeyword => defaults,
                AllKeyword => catalog.Toolsets.Select(t => t.Name).ToList(),
                _ => catalog.Find(name) is { } toolset ? [toolset.Name] : null
            };

            if (toolsets == null && catalog.FindPreset(name) is { } preset)
            {
                if (entry.StartsWith('-'))
                {
                    // A preset is a base to start from: removing one cannot say which of its tools the user meant to turn
                    // off, so it fails closed below like an unknown -name
                    warnings.Add($"{ToolsetsVariable}: '{entry}' cannot remove the '{preset.Name}' preset, which is a base to " +
                                 $"start from, not a toolset; {ExcludeToolsVariable} leaves out single tools.");
                    unknown.Add(entry);
                }
                else
                {
                    (entry.StartsWith('+') ? addedPresets : namedPresets).Add(preset);
                }

                continue;
            }

            if (toolsets == null && catalog.IsRetired(name))
            {
                // A toolset a major release removed (3.0.0: deprecated), or a removed tool's name written as a toolset (+click):
                // +name or -name changes nothing now, so it is ignored; a plain name still counts as unknown, so a list of
                // nothing else fails closed as before
                warnings.Add(RemovedTools.Replacements.Keys.Contains(name, StringComparer.OrdinalIgnoreCase)
                    ? $"{ToolsetsVariable}: '{name}' is a tool 3.0.0 removed, not a toolset, so '{entry}' is ignored."
                    : $"{ToolsetsVariable}: the '{name}' toolset was removed in a major release, so '{entry}' is ignored.");
                if (!entry.StartsWith('-') && !entry.StartsWith('+'))
                {
                    unknown.Add(entry);
                }

                continue;
            }

            if (toolsets == null)
            {
                warnings.Add(catalog.Presets.Count == 0
                    ? $"{ToolsetsVariable}: '{entry}' is not a toolset and is ignored. The toolsets are {ToolsetNames(catalog)}, " +
                      $"and '{DefaultKeyword}' and '{AllKeyword}'."
                    : $"{ToolsetsVariable}: '{entry}' is not a toolset or preset and is ignored. " +
                      $"The toolsets are {ToolsetNames(catalog)}, " +
                      $"the presets {string.Join(", ", catalog.Presets.Select(p => p.Name))}, " +
                      $"and '{DefaultKeyword}' and '{AllKeyword}'.");
                unknown.Add(entry);
                continue;
            }

            (entry.StartsWith('-') ? removed : entry.StartsWith('+') ? added : named).AddRange(toolsets);
        }

        if (removed.Contains(catalog.AlwaysOn, StringComparer.OrdinalIgnoreCase))
        {
            warnings.Add($"{ToolsetsVariable}: the '{catalog.AlwaysOn}' toolset is always on and cannot be removed; " +
                         $"{ExcludeToolsVariable} can leave out its tools.");
        }

        // Fail closed: the variable is set to restrict the server, so ignoring an entry must never serve more than the
        // user asked for. An unknown -name was meant to remove a toolset (and a -preset cannot say what to remove), and an
        // unknown plain name, with no valid toolset or preset beside it, was meant to replace the default, which the server
        // would otherwise start from. An unknown +name only asked for more, so ignoring it is safe.
        var hasBase = named.Count > 0 || namedPresets.Count > 0;
        var unreadable = unknown.Where(e => e.StartsWith('-') || (!e.StartsWith('+') && !hasBase)).ToList();
        if (unreadable.Count > 0)
        {
            warnings.Add($"{ToolsetsVariable}: ignoring {string.Join(", ", unreadable.Select(e => $"'{e}'"))} could serve tools " +
                         $"the user meant to turn off, so only the '{catalog.AlwaysOn}' toolset is on, to be safe. Correct the " +
                         "value to serve more tools.");
            return (ToolsetChoice.AlwaysOnOnly(catalog), ToolsetsVariable);
        }

        if (!hasBase && added.Count == 0 && removed.Count == 0 && addedPresets.Count == 0)
        {
            warnings.Add($"{ToolsetsVariable} names no toolset, so the default toolsets are on.");
            return (ToolsetChoice.Whole(defaults), DefaultKeyword);
        }

        // Plain names and presets replace the default; +name and -name change what they (or else the default) give, and a
        // toolset named or added beside a preset is served whole
        var start = hasBase ? named : defaults;
        return (ToolsetChoice.Compose(catalog, start.Concat(added), namedPresets.Concat(addedPresets), removed, namedPresets.Count > 0),
            ToolsetsVariable);
    }

    private static string ToolsetNames(ToolsetCatalog catalog) =>
        string.Join(", ", catalog.Toolsets.Select(t => t.Name).Order(StringComparer.Ordinal));

    /// <summary>True when the name is a keyword of <see cref="ToolsetsVariable"/> (default or all, any case).</summary>
    internal static bool IsKeyword(string name) =>
        string.Equals(name, DefaultKeyword, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, AllKeyword, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when <see cref="ToolsetsVariable"/> can name it: it is not empty, has no separator, and does not start with + or -,
    /// which the variable reads as adding or removing.
    /// </summary>
    internal static bool CanBeWritten(string name) =>
        !string.IsNullOrEmpty(name) && name.IndexOfAny(Separators) < 0 && !name.StartsWith('+') && !name.StartsWith('-');

    /// <summary>
    /// What the toolset names and presets choose, before the always-on toolset, the excluded tools and read-only mode: the
    /// toolsets in force, the presets, the tools of those toolsets that the presets leave out, and, when a preset is the
    /// base, the toolsets the user removed (null otherwise).
    /// </summary>
    private sealed record ToolsetChoice(
        IReadOnlyList<string> Enabled,
        IReadOnlyList<string> Presets,
        IReadOnlyList<string> LeftOut,
        IReadOnlyList<string>? RemovedFromPreset)
    {
        public static ToolsetChoice Whole(IReadOnlyList<string> toolsets) => new(toolsets, [], [], null);

        public static ToolsetChoice AlwaysOnOnly(ToolsetCatalog catalog) => Whole([catalog.AlwaysOn]);

        /// <summary>
        /// The toolsets <paramref name="whole"/> names, served whole, and the tools of <paramref name="presets"/>: their
        /// toolsets are on, with the other tools of each left out unless it is whole or the always-on toolset. A toolset
        /// <paramref name="removed"/> names is off, with every tool a preset gave of it. <paramref name="presetIsBase"/> is
        /// true when a preset replaced the default rather than adding to a base.
        /// </summary>
        public static ToolsetChoice Compose(ToolsetCatalog catalog, IEnumerable<string> whole, IEnumerable<ToolPreset> presets,
            IReadOnlyList<string> removed, bool presetIsBase)
        {
            var chosen = presets.DistinctBy(p => p.Name).ToList();
            var granted = new HashSet<string>(chosen.SelectMany(p => p.Tools), StringComparer.OrdinalIgnoreCase);
            var wholeToolsets = new HashSet<string>(whole, StringComparer.OrdinalIgnoreCase) { catalog.AlwaysOn };
            var enabled = new HashSet<string>(
                wholeToolsets.Concat(granted.Select(tool => catalog.ToolsetOf(tool)!.Name))
                    .Except(removed, StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);
            var leftOut = catalog.Toolsets
                .Where(toolset => enabled.Contains(toolset.Name) && !wholeToolsets.Contains(toolset.Name))
                .SelectMany(toolset => toolset.Tools)
                .Where(tool => !granted.Contains(tool))
                .ToList();
            return new ToolsetChoice(
                catalog.Toolsets.Select(t => t.Name).Where(enabled.Contains).ToList(), chosen.Select(p => p.Name).ToList(), leftOut,
                presetIsBase && chosen.Count > 0 ? removed : null);
        }
    }

    /// <summary>
    /// The tools <see cref="ExcludeToolsVariable"/> (or <see cref="For"/>'s excludedTools) leaves out: each entry is a tool
    /// name, or a toolset name that stands for every tool of that toolset and every tool that moved out of it. A tool the
    /// toolsets in force do not serve can be named too, so a value written before a tool moved to an opt-in toolset still
    /// reads. Also the entries that name neither (<c>Unreadable</c>), which make the selection fail closed. The warnings
    /// start with <paramref name="setting"/>.
    /// </summary>
    private static (List<string> Excluded, List<string> Unreadable) ReadExcludedTools(
        IEnumerable<string> entries, ToolsetCatalog catalog, List<string> warnings, string setting)
    {
        var excluded = new List<string>();
        var unreadable = new List<string>();
        foreach (var entry in entries)
        {
            var tool = catalog.ToolNames.FirstOrDefault(name => string.Equals(name, entry, StringComparison.OrdinalIgnoreCase));
            // A toolset's name stands for its tools and the tools that moved out of it (roadmap M6.1): HELMSMAN_EXCLUDE_TOOLS=windows
            // written before 2.2.0 meant the window batches too
            IReadOnlyList<string>? tools = tool != null
                ? [tool]
                : catalog.Find(entry) is { } toolset
                    ? [.. toolset.Tools, .. catalog.MovedTools.Where(move => move.FormerToolset == toolset.Name).Select(move => move.Tool)]
                    : null;
            if (tools == null && catalog.IsRetired(entry))
            {
                // A tool or toolset a major release removed (3.0.0: click, deprecated): it is excluded already
                continue;
            }

            if (tools == null)
            {
                warnings.Add($"{setting}: '{entry}' is not a tool or toolset of this server. The toolsets are " +
                             $"{string.Join(", ", catalog.Toolsets.Select(t => t.Name).Order(StringComparer.Ordinal))}.");
                unreadable.Add(entry);
                continue;
            }

            foreach (var name in tools)
            {
                if (string.Equals(name, catalog.AlwaysServedTool, StringComparison.Ordinal))
                {
                    warnings.Add($"{setting}: '{name}' is always served (it tells the agent which tools are off) and is not excluded.");
                }
                else if (!excluded.Contains(name, StringComparer.Ordinal))
                {
                    excluded.Add(name);
                }
            }
        }

        return (excluded, unreadable);
    }

    private static bool ReadReadOnly(string? value, List<string> warnings)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length == 0 || OffValues.Contains(text, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!OnValues.Contains(text, StringComparer.OrdinalIgnoreCase))
        {
            warnings.Add($"{ReadOnlyVariable}: '{text}' is not 1 or 0; read-only mode is on, to be safe.");
        }

        return true;
    }

    private static List<string> Split(string? value) =>
        (value ?? string.Empty).Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>The names quoted and separated by commas, for an exception's message.</summary>
    private static string List(IEnumerable<string?> names) => string.Join(", ", names.Select(name => $"'{name}'"));
}
