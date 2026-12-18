using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Helmsman.Infrastructure;

/// <summary>A named group of tools that the user turns on or off with HELMSMAN_TOOLSETS (roadmap M2.14).</summary>
/// <param name="Name">The name HELMSMAN_TOOLSETS uses, lower case.</param>
/// <param name="OnByDefault">True when the toolset is served without HELMSMAN_TOOLSETS (it is part of "default").</param>
/// <param name="Description">What the toolset's tools do, for the docs and the log.</param>
/// <param name="Tools">The tools, by name.</param>
public sealed record Toolset(string Name, bool OnByDefault, string Description, IReadOnlyList<string> Tools);

/// <summary>
/// A tool that moved out of a toolset into another one (roadmap M6.1: into the opt-in windows-batch toolset). It is served
/// only while the toolset it came from is on too, so turning its new toolset on never serves a tool that a configuration did
/// not serve before the move, and excluding the toolset it came from by name excludes it too.
/// </summary>
/// <param name="Tool">The tool, by name.</param>
/// <param name="FormerToolset">The toolset it was in.</param>
/// <param name="Replacement">What to call instead, as get_server_info names it, starting with the replacing tool's name; null
/// when nothing replaces it (it only moved). No move of <see cref="Toolsets.Server"/> has one since
/// 3.0.0 removed the tools 2.2.0 replaced (RemovedTools refuses them); it is kept for a later move that replaces a tool.</param>
public sealed record MovedTool(string Tool, string FormerToolset, string? Replacement = null);

/// <summary>
/// A named set of single tools that HELMSMAN_TOOLSETS can start from instead of default, such as lean: the tools an agent
/// needs for most desktop tasks, without the rest of their toolsets. The toolsets of its tools are on, and the other tools
/// of those toolsets are left out until a toolset is named or added whole beside it. The always-on toolset comes with it.
/// </summary>
/// <param name="Name">The name HELMSMAN_TOOLSETS uses, lower case; no toolset, keyword or retired name has it.</param>
/// <param name="Description">What the preset is for, for the docs and the log.</param>
/// <param name="Tools">The tools, by name; each is a tool of a toolset of the catalog.</param>
/// <param name="Substitutes">
/// Sentences for the server instructions that name, for the tools the preset leaves out that an agent reaches for, the
/// tools it serves to use instead; null when there are none.
/// </param>
public sealed record ToolPreset(string Name, string Description, IReadOnlyList<string> Tools, string? Substitutes = null);

/// <summary>
/// The toolsets of a server: every tool belongs to at most one, and one toolset is always on (it reports the server's
/// state and the user's control over it, which an agent needs whatever else is turned off). One tool of it can be
/// always served: the tool that tells the agent which tools are off and why, which HELMSMAN_EXCLUDE_TOOLS cannot drop.
/// </summary>
public sealed class ToolsetCatalog
{
    private readonly Dictionary<string, Toolset> _byTool = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MovedTool> _moves = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A catalog without presets: the constructor of 4.4.0, kept so an app built against it still runs.</summary>
    public ToolsetCatalog(string alwaysOn, IReadOnlyList<Toolset> toolsets, string? alwaysServedTool = null, IReadOnlyList<MovedTool>? moved = null,
        IReadOnlyList<string>? retired = null)
        : this(alwaysOn, toolsets, [], alwaysServedTool, moved, retired)
    {
    }

    /// <summary>
    /// A catalog with <paramref name="presets"/>, the bases HELMSMAN_TOOLSETS can start from instead of default. A separate
    /// constructor, not a new optional parameter of the one above, so that one keeps the signature of 4.4.0.
    /// </summary>
    public ToolsetCatalog(string alwaysOn, IReadOnlyList<Toolset> toolsets, IReadOnlyList<ToolPreset> presets,
        string? alwaysServedTool = null, IReadOnlyList<MovedTool>? moved = null, IReadOnlyList<string>? retired = null)
    {
        ArgumentNullException.ThrowIfNull(toolsets);
        if (toolsets.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != toolsets.Count)
        {
            throw new ArgumentException("Toolset names must be unique.", nameof(toolsets));
        }

        foreach (var toolset in toolsets)
        {
            foreach (var tool in toolset.Tools)
            {
                if (!_byTool.TryAdd(tool, toolset))
                {
                    throw new ArgumentException($"The tool '{tool}' is in two toolsets: {_byTool[tool].Name} and {toolset.Name}.", nameof(toolsets));
                }
            }
        }

        Toolsets = toolsets;
        AlwaysOn = Find(alwaysOn)?.Name ?? throw new ArgumentException($"There is no toolset '{alwaysOn}'.", nameof(alwaysOn));
        if (!Find(alwaysOn)!.OnByDefault)
        {
            throw new ArgumentException($"The always-on toolset '{alwaysOn}' must be on by default.", nameof(alwaysOn));
        }

        if (alwaysServedTool != null && ToolsetOf(alwaysServedTool)?.Name != AlwaysOn)
        {
            throw new ArgumentException(
                $"The always-served tool '{alwaysServedTool}' must be a tool of the always-on toolset '{AlwaysOn}'.", nameof(alwaysServedTool));
        }

        AlwaysServedTool = alwaysServedTool == null ? null : _byTool.Keys.First(t => string.Equals(t, alwaysServedTool, StringComparison.OrdinalIgnoreCase));

        var movedTools = new List<MovedTool>();
        foreach (var move in moved ?? [])
        {
            if (ToolsetOf(move.Tool) is not { } toolset)
            {
                throw new ArgumentException($"The moved tool '{move.Tool}' is in no toolset.", nameof(moved));
            }

            if (Find(move.FormerToolset) is not { } former || former.Name == toolset.Name)
            {
                throw new ArgumentException(
                    $"The moved tool '{move.Tool}' must come from another toolset of the catalog, not '{move.FormerToolset}'.", nameof(moved));
            }

            var name = _byTool.Keys.First(t => string.Equals(t, move.Tool, StringComparison.OrdinalIgnoreCase));
            var normalized = move with { Tool = name, FormerToolset = former.Name };
            if (!_moves.TryAdd(name, normalized))
            {
                throw new ArgumentException($"The tool '{move.Tool}' moved twice.", nameof(moved));
            }

            movedTools.Add(normalized);
        }

        MovedTools = movedTools;

        foreach (var name in retired ?? [])
        {
            if (Find(name) != null || ToolsetOf(name) != null)
            {
                throw new ArgumentException($"The retired name '{name}' is still a toolset or tool of the catalog.", nameof(retired));
            }
        }

        RetiredNames = retired ?? [];
        Presets = ReadPresets(presets ?? []);
    }

    private List<ToolPreset> ReadPresets(IReadOnlyList<ToolPreset> presets)
    {
        var read = new List<ToolPreset>();
        foreach (var preset in presets)
        {
            if (!ToolsetSelection.CanBeWritten(preset.Name))
            {
                throw new ArgumentException(
                    $"The preset '{preset.Name}' cannot be written in HELMSMAN_TOOLSETS: a name has no comma, semicolon or white space " +
                    "and does not start with + or -.", nameof(presets));
            }

            if (Find(preset.Name) != null)
            {
                throw new ArgumentException($"The preset '{preset.Name}' has the name of a toolset.", nameof(presets));
            }

            if (ToolsetSelection.IsKeyword(preset.Name) || IsRetired(preset.Name))
            {
                throw new ArgumentException($"The preset '{preset.Name}' has the name of a keyword or a retired name.", nameof(presets));
            }

            if (read.Any(p => string.Equals(p.Name, preset.Name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"There are two presets named '{preset.Name}'.", nameof(presets));
            }

            var tools = new List<string>();
            foreach (var tool in preset.Tools)
            {
                if (ToolsetOf(tool) == null)
                {
                    throw new ArgumentException(
                        $"The preset '{preset.Name}' names '{tool}', which is a tool of no toolset.", nameof(presets));
                }

                tools.Add(_byTool.Keys.First(t => string.Equals(t, tool, StringComparison.OrdinalIgnoreCase)));
            }

            read.Add(preset with { Name = preset.Name.ToLowerInvariant(), Tools = tools });
        }

        return read;
    }

    /// <summary>The presets HELMSMAN_TOOLSETS can start from instead of default, in the order the docs list them.</summary>
    public IReadOnlyList<ToolPreset> Presets { get; }

    /// <summary>The preset with this name (any case), or null.</summary>
    public ToolPreset? FindPreset(string name) =>
        Presets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The names of the tools and toolsets a major release removed (3.0.0: the nine tools 2.2.0 replaced and their
    /// deprecated toolset). HELMSMAN_TOOLSETS and HELMSMAN_EXCLUDE_TOOLS read them as known names that serve nothing, so a value written
    /// for an older release does not make the server fail closed.
    /// </summary>
    public IReadOnlyList<string> RetiredNames { get; }

    /// <summary>True when a major release removed the tool or toolset of this name (any case).</summary>
    public bool IsRetired(string name) => RetiredNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>The tools that moved out of a toolset, in the order the catalog lists the moves.</summary>
    public IReadOnlyList<MovedTool> MovedTools { get; }

    /// <summary>The move of a tool that moved out of a toolset, or null.</summary>
    public MovedTool? MoveOf(string toolName) => _moves.GetValueOrDefault(toolName);

    /// <summary>The toolsets, in the order the docs and get_server_info list them.</summary>
    public IReadOnlyList<Toolset> Toolsets { get; }

    /// <summary>The toolset that is always served; HELMSMAN_TOOLSETS cannot turn it off (HELMSMAN_EXCLUDE_TOOLS can drop its tools).</summary>
    public string AlwaysOn { get; }

    /// <summary>
    /// The tool that is served whatever the variables say (HELMSMAN_EXCLUDE_TOOLS ignores it with a warning), or null. It must
    /// be a read-only tool of the always-on toolset.
    /// </summary>
    public string? AlwaysServedTool { get; }

    /// <summary>Every tool of every toolset.</summary>
    public IEnumerable<string> ToolNames => _byTool.Keys;

    /// <summary>The toolset with this name (any case), or null.</summary>
    public Toolset? Find(string name) =>
        Toolsets.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The toolset of a tool, or null when no toolset names it.</summary>
    public Toolset? ToolsetOf(string toolName) => _byTool.GetValueOrDefault(toolName);
}

/// <summary>
/// The server's toolsets (roadmap M2.14). Each tool the server serves is in exactly one of them
/// (ToolsetContractTests.EveryServedTool_IsInOneToolset_AndTheToolsetsNameOnlyServedTools),
/// and docs/TOOLS.md lists them in a generated region. Every toolset is on by default except workspaces (roadmap M7.5),
/// browser-actions (roadmap M5.5, M5.8), browser-script (roadmap M5.8), visual (roadmap M6.4), windows-batch (roadmap M6.1)
/// and ocr (roadmap M6.3). The nine tools 2.2.0 replaced, served by the opt-in deprecated toolset until then, are gone in
/// 3.0.0 (owner decision D1): a call to one fails with ToolRemoved, naming its replacement (RemovedTools), and the
/// variables read their names as retired ones. Of the tools M6 adds, the niche or heavy ones come in toolsets that are off
/// by default (ocr, visual,
/// windows-batch), and the small everyday steps (list_installed_apps, set_window_zorder, run_steps) join toolsets that are on
/// (owner decision D2, October 2026): run_steps in a toolset of its own, steps (roadmap M6.2), so HELMSMAN_TOOLSETS=-steps drops
/// it alone.
/// </summary>
public static class Toolsets
{
    /// <summary>The always-on toolset.</summary>
    public const string ServerToolset = "server";

    /// <summary>
    /// The preset for agents that should finish desktop tasks fast: HELMSMAN_TOOLSETS=lean serves about 44% of the
    /// default tool list's tokens (ToolPayloadBudgetTests.LeanToolListTokenBudget), which an agent reads again every round.
    /// </summary>
    public const string LeanPreset = "lean";

    public static ToolsetCatalog Server { get; } = new(
        ServerToolset,
        [
            new(ServerToolset, OnByDefault: true,
                "The server's build, environment and toolsets, and the user's control over its input: whether input is " +
                "paused, resuming it with the user's consent, releasing stuck keys.",
                ["get_server_info", "get_control_status", "resume_input", "release_all_input"]),
            new("windows", OnByDefault: true,
                "Find, wait for, focus, move, resize, snap, minimize, maximize, raise, pin on top and close windows, and close several at once.",
                [
                    "find_windows", "get_foreground_window", "focus_window", "set_window_bounds", "set_window_state", "snap_window",
                    "move_window_to_monitor", "set_window_zorder", "close_window", "close_windows_batch", "get_owned_windows",
                    "get_window_info", "wait_for_window", "get_window_events"
                ]),
            new("monitors", OnByDefault: true,
                "The monitors: bounds, work areas, scale factors, and the virtual screen they make up.",
                ["get_monitors"]),
            new("capture", OnByDefault: true,
                "Screenshots of monitors, regions and windows, as image content.",
                ["take_screenshot", "capture_region", "capture_window", "capture_with_elements"]),
            new("elements", OnByDefault: true,
                "UI Automation: one-call desktop observations, element trees, searches that return element refs (also in menus, " +
                "dropdowns and dialogs), waits for elements, the focused element, the element at a point, an app's open popups, " +
                "an element's text and a table's cells.",
                ["get_desktop_state", "get_ui_elements", "find_ui_elements", "get_focused_element", "get_element_at_point",
                    "get_active_popups", "read_element_text", "read_table", "wait_for_element"]),
            new("input", OnByDefault: true,
                "Guarded mouse and keyboard input to a named window (clicks of any button with modifiers, drags, key chords), and actions on UI " +
                "elements through UI Automation patterns: menu paths, answering dialogs, completing Open and Save As dialogs.",
                ["mouse_click", "drag", "mouse_move", "scroll", "type_text", "send_keys", "press_keys", "element_action",
                    "respond_to_dialog", "file_dialog"]),
            new("clipboard", OnByDefault: true,
                "Read what the agent copied, put text on the clipboard to paste it; the user's own clipboard only with their consent.",
                ["get_clipboard", "set_clipboard"]),
            // Roadmap M6.5 (owner decision D2): list_installed_apps is on by default, a small read-only step before a launch
            new("launch", OnByDefault: true,
                "Start applications, optionally waiting for their window, and list the installed apps.",
                ["launch_application", "launch_applications_batch", "list_installed_apps"]),
            new("process", OnByDefault: true,
                "List processes and close or end one, or close an application's windows gracefully.",
                ["list_processes", "kill_process", "close_application"]),
            new("layouts", OnByDefault: true,
                "Save, apply and manage window layout presets.",
                ["list_layouts", "get_layout", "save_layout", "apply_layout", "delete_layout"]),
            // Off by default (roadmap M7.5): a restore opens folders and browser pages and starts programs, and most sessions
            // arrange windows with a layout
            new("workspaces", OnByDefault: false,
                "Save the open windows with what File Explorer and browser windows show, and restore them: open missing folders and pages, then arrange.",
                ["save_workspace", "restore_workspace"]),
            // Roadmap M6.2: a run's steps call the tools of the toolsets above, and only those the server serves
            new("steps", OnByDefault: true,
                "Run several steps (element actions, keys, clicks, waits) on one window in one call, under one input gate hold, " +
                "stopping at the first failure.",
                ["run_steps"]),
            new("browser", OnByDefault: true,
                "Read the URL and text of browser pages, list a debug browser's tabs and wait for a page; start and close a browser with a DevTools port.",
                ["get_browser_url", "get_browser_content", "launch_browser_with_debug", "close_debug_browser", "list_tabs", "wait_for_browser"]),
            // Off by default (roadmap M2.14, M5.5, M5.8): they change what a browser shows, through its DevTools port
            new("browser-actions", OnByDefault: false,
                "Act on a debug browser's pages through CDP: show and navigate tabs (with a load wait), click and type in a page " +
                "without the real mouse or keyboard, answer its JavaScript dialogs, place its elements on the screen, capture it.",
                ["activate_tab", "browser_navigate", "browser_element_rect", "browser_click", "browser_type", "browser_handle_dialog",
                    "browser_screenshot"]),
            // Off by default, apart from browser-actions (roadmap M5.8): a script runs with the page's rights (cookies scripts
            // can read, storage, requests with the user's sign-in) and leaves no trace on the screen, so turning on clicks and
            // typing does not turn it on. browser_evaluate is also Destructive, refused while paused and audited with lengths only
            new("browser-script", OnByDefault: false,
                "Run JavaScript in a debug browser's page through CDP, with the page's rights.",
                ["browser_evaluate"]),
            // Off by default (roadmap M6.4, owner decisions D2 and D10): a wait polls pixels for up to a minute, and most waits
            // have a UI Automation condition to wait on instead. Only reads; captures keep visual signatures only while it is on
            new("visual", OnByDefault: false,
                "Wait until a window, region or monitor changes on screen or stops changing, compared tile by tile, without image tokens.",
                ["wait_for_visual"]),
            // Off by default (roadmap M6.1, owner decision D4): each item takes its own placement or state, so they stay tools
            // of their own, but most sessions place one window at a time. Closing and launching several stay in the default
            new("windows-batch", OnByDefault: false,
                "Place, snap, or minimize, maximize and restore several windows in one call, each with its own placement or state.",
                ["set_windows_bounds_batch", "snap_windows_batch", "set_windows_state_batch"]),
            // Off by default (roadmap M6.3, owner decisions D2 and D10): OCR is the fallback for what UI Automation cannot read,
            // and the first call loads Windows' WinRT OCR
            new("ocr", OnByDefault: false,
                "Read and find text on the screen with Windows OCR where UI Automation exposes none (canvas apps, games, remote " +
                "desktops, rendered PDFs), with click points for the mouse tools.",
                ["read_screen_text", "find_text_on_screen"]),
        ],
        // It reports the toolsets in force and why a tool is missing, and the server instructions send the agent to it
        alwaysServedTool: "get_server_info",
        // Roadmap M6.1: each is served only while the toolset it came from is on too, so no configuration ('all' included)
        // serves a tool it did not serve before 2.2.0, and HELMSMAN_EXCLUDE_TOOLS=windows still excludes it; get_server_info says
        // where each went while it is off
        moved:
        [
            new("set_windows_bounds_batch", "windows"),
            new("snap_windows_batch", "windows"),
            new("set_windows_state_batch", "windows"),
        ],
        retired: [RemovedTools.Toolset, .. RemovedTools.Replacements.Keys],
        // The observe-act loop and nothing else. get_desktop_state lists the windows and the window in front (no find_windows
        // or get_foreground_window), press_keys sends keys (no send_keys), and element_action answers a dialog or fills a file
        // dialog's fields (no respond_to_dialog or file_dialog). focus_window is in because mouse_click refuses a window that
        // others cover (TargetOccluded), close_window because nothing else may close a top-level window, scroll for the wheel
        // in canvas apps, drag because no other lean tool holds a mouse button down while the pointer moves (drawing, sliders,
        // drag and drop, selections by dragging), wait_for_window to see a window close, and capture_window because
        // get_desktop_state's and observe's screenshots are served only beside it. Its tools and budget are pinned in
        // ToolPayloadBudgetTests
        presets:
        [
            new(LeanPreset,
                "The observe-act loop for agents that should finish desktop tasks fast: observe the desktop, find, read and " +
                "wait for elements, act on them, focus, wait for and close a window, click, drag, type and scroll, a window " +
                "capture, a launch and run_steps.",
                [
                    "focus_window", "close_window", "wait_for_window",
                    "capture_window",
                    "get_desktop_state", "find_ui_elements", "read_element_text", "wait_for_element",
                    "mouse_click", "drag", "type_text", "press_keys", "scroll", "element_action",
                    "launch_application",
                    "run_steps",
                ],
                "Use get_desktop_state for find_windows and get_foreground_window, find_ui_elements then element_action " +
                "(set_value, invoke) for respond_to_dialog and file_dialog, and press_keys for send_keys."),
        ]);

    /// <summary>
    /// Serves only the tools <paramref name="selection"/> chooses: registers the selection (get_server_info reports it)
    /// and removes every other tool from the server's tool collection once the registrations are complete, so tools/list
    /// leaves them out and a call to one is an unknown tool, and then the resources and prompts that rest on a removed tool
    /// (<see cref="ResourcesAndPrompts.RemoveUnserved"/>). The server's own instructions leave out the tools it does not
    /// serve (<see cref="ServerIdentity.InstructionsWithout"/>), and when the user turned off tools the default serves, or a
    /// preset leaves them out, they get one more line that says which (<see cref="ToolsetSelection.InstructionsNote"/>).
    /// Program.cs reads the selection from the environment before the tool registrations
    /// (<see cref="ServiceRegistration.AddHelmsmanTools"/>).
    /// </summary>
    public static IMcpServerBuilder WithToolsets(this IMcpServerBuilder builder, ToolsetSelection selection)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(selection);

        builder.Services.AddSingleton(selection);
        // PostConfigure runs after the SDK's own options setup has collected every registered tool
        builder.Services.AddOptions<McpServerOptions>().PostConfigure(options => RemoveUnselected(options, selection));
        return builder;
    }

    private static void RemoveUnselected(McpServerOptions options, ToolsetSelection selection)
    {
        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in options.ToolCollection?.ToArray() ?? [])
        {
            if (!selection.Serves(tool.ProtocolTool.Name, tool.ProtocolTool.Annotations?.ReadOnlyHint == true))
            {
                options.ToolCollection!.Remove(tool);
                removed.Add(tool.ProtocolTool.Name);
            }
        }

        // The instructions name tools of the loop (focus_window, mouse_click, ...): the server's own leave out the tools it
        // does not serve (an app's own instructions are kept as they are), and a last line says what is off
        if (removed.Count > 0 && options.ServerInstructions == ServerIdentity.Instructions)
        {
            options.ServerInstructions = ServerIdentity.InstructionsWithout(removed);
        }

        if (selection.InstructionsNote is { } note)
        {
            options.ServerInstructions = string.IsNullOrEmpty(options.ServerInstructions)
                ? note
                : options.ServerInstructions + "\n" + note;
        }

        // The resources and prompts follow the tools they rest on (roadmap M6.9)
        ResourcesAndPrompts.RemoveUnserved(options);
    }
}
