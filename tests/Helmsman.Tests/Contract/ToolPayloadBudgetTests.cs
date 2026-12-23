using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using Helmsman.Infrastructure;
using Helmsman.Tools;

namespace Helmsman.Tests.Contract;

/// <summary>
/// Contract: the result of each tool's typical call (EveryToolContractTests, on the <see cref="TypicalDesktop"/>)
/// stays within a token budget, so a result that grows (a new field on every window, an echoed argument, image
/// data in the metadata) is noticed before it costs every agent context on every call.
/// </summary>
/// <remarks>
/// Text is estimated at <see cref="ToolSurface.BytesPerToken"/> UTF-8 bytes per token, a rough figure for JSON. Images are
/// estimated the way Anthropic documents it for Claude: width x height / <see cref="PixelsPerImageToken"/>, from
/// the capture's metadata. The budgets are generous on purpose: about one and a half times the measured size,
/// rounded up, so only a real change in size fails. When a change makes a result legitimately larger, measure
/// it (the failure message gives the size) and raise the budget in the same change; when one shrinks a lot,
/// lower it. TESTING.md lists the measured sizes.
/// </remarks>
public class ToolPayloadBudgetTests
{
    /// <summary>Pixels per image token: Claude's documented estimate is width x height / 750.</summary>
    public const int PixelsPerImageToken = 750;

    /// <summary>
    /// The largest image at the default maxDimension: 1568 pixels on both edges, about 3,278 tokens. A capture
    /// over this budget was not scaled to the default.
    /// </summary>
    public const int ImageTokenBudget = 3_300;

    /// <summary>
    /// The text (JSON) token budget of each tool's typical result: at least 100, otherwise about one and a half times
    /// the measured size (the comment, October 2026), rounded up. For a capture it covers the metadata block only.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, int> TextTokenBudgets = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        // Window Discovery: 15 windows
        ["find_windows"] = 2_000, // 1,310 after the rename to Helmsman (1,317 before); 1,321: each window with visibleBounds, monitorId, and zone where it fills one (issue #12; 1,213 before)
        ["get_foreground_window"] = 120, // 85 with monitorId (issue #12) and sessionLock (issue #18); 72 before
        ["get_owned_windows"] = 150, // 76: one Save As dialog
        ["get_window_info"] = 180, // 117: detail full, by a window selector (roadmap M2.4), with monitorId (issue #12; 111 before)
        ["wait_for_window"] = 150, // 101: the Save As dialog that appeared (roadmap M3.7), with monitorId (issue #12; 95 before)
        ["get_window_events"] = 200, // the Save As dialog shown and in front: two events (roadmap M7.2)

        // Window Control
        ["set_window_bounds"] = 100, // 43
        ["set_window_state"] = 100, // 43
        ["focus_window"] = 100, // 44
        ["close_window"] = 100, // 13: the status and handle
        ["snap_window"] = 100, // 43
        ["move_window_to_monitor"] = 100, // 43
        ["set_window_zorder"] = 100, // 16: success, handle, isTopmost and zOrder read back (roadmap M6.7)

        // Batch Operations: 2 windows or applications
        ["set_windows_bounds_batch"] = 160, // 104
        ["snap_windows_batch"] = 160, // 104
        ["set_windows_state_batch"] = 160, // 104
        ["close_windows_batch"] = 100, // 41: each window with its status
        ["launch_applications_batch"] = 370, // 252 after the rename to Helmsman (254 before); 255 (with each window found, and its monitorId since issue #12; 242 before)

        // Monitor Info: 2 monitors
        ["get_monitors"] = 220, // 146: each monitor with id, friendlyName, dpi and relation (98 before roadmap M6.7)

        // Screenshot: metadata only; the image is checked against ImageTokenBudget
        ["take_screenshot"] = 150, // 131
        ["capture_region"] = 150, // 118
        ["capture_window"] = 150, // 126
        ["wait_for_visual"] = 150, // 103: two changed regions and the last frame's captureId, no image (roadmap M6.4)
        ["capture_with_elements"] = 2_150, // 1,329 after the rename to Helmsman (1,380 before); 1,416: the legend of the typical tree's 120 elements, one line each (roadmap M3.11; was 6,544 with the elements list, now detail full), and markPrefix (roadmap M3.F38)
        ["read_screen_text"] = 1_900, // 1,262 after the rename to Helmsman: the sample article it reads repeats a shorter sentence, so its lines hold more words (1,249 before); 1,276: the 40 lines OCR reads in the typical window, each with its bounds (roadmap M6.3)
        ["find_text_on_screen"] = 190, // 125: one match with its line, bounds, clickPoint and imagePoint (roadmap M6.3)

        // UI Automation
        ["get_desktop_state"] = 3_200, // 2,004 after the rename to Helmsman (2,081 before); 2,135 with sessionLock (issue #18); 2,129: 15 window rows, the focus, 2 popups and 80 element lines with refs (roadmap M3.12)
        ["get_ui_elements"] = 2_500, // 2,342 after the rename to Helmsman (2,412 before); 2,462: 120 elements as text lines, the default format since 3.0.0 (owner decision D3; 6,000 as the tree before, roadmap M3.4)
        ["find_ui_elements"] = 250, // 170: two Save buttons with refs and click points (roadmap M3.4)
        ["read_element_text"] = 1_200, // 802: the first page of a 3,000-character e-mail in the reading pane (roadmap M3.9)
        ["read_table"] = 1_000, // 643: the first 50 of Task Manager's processes, 5 columns with headers (roadmap M3.9)
        ["element_action"] = 150, // 99: a set_value with the state before and after (roadmap M3.6)
        ["respond_to_dialog"] = 220, // 141: a save prompt's text and three buttons with refs, the one pressed (roadmap M3.5)
        ["file_dialog"] = 100, // 49: completed, the path typed (roadmap M3.14)
        ["get_focused_element"] = 250, // 140
        ["get_element_at_point"] = 400, // 245: the element and 3 ancestors
        ["get_active_popups"] = 300, // 152: a context menu and a Save As dialog with refs (roadmap M3.5)
        ["wait_for_element"] = 140, // 92: the Save button that became enabled, with its ref (roadmap M3.8)

        // Browser Reading
        ["get_browser_url"] = 100, // 51 after the rename to Helmsman (55 before); 56
        ["get_browser_content"] = 6_000, // 3,822 after the rename to Helmsman (3,826 before); 3,815: a 15,000-character article
        ["launch_browser_with_debug"] = 150, // 93 after the rename to Helmsman (95 before); 96: with launchStatus and the readiness fields (M5.1)
        ["close_debug_browser"] = 100, // 62 after the rename to Helmsman (64 before); 65: closed with Browser.close, its temporary profile deleted (M5.4)

        // Input Simulation
        ["mouse_click"] = 150, // 90
        ["drag"] = 180, // 116
        ["mouse_move"] = 150, // 75
        ["type_text"] = 150, // 77: the length and method, never the text (M4.4)
        ["send_keys"] = 150, // 67
        ["press_keys"] = 150, // 72
        ["scroll"] = 150, // 81

        // Clipboard: a copied paragraph of 300 characters
        ["get_clipboard"] = 200, // 104
        ["set_clipboard"] = 100, // 19

        // Browser tabs (roadmap M5.5): three tabs of a debug Chrome
        ["list_tabs"] = 220, // 139 after the rename to Helmsman (143 before); 144
        ["activate_tab"] = 100, // 36
        ["browser_navigate"] = 100, // 47
        ["wait_for_browser"] = 100, // 47

        // The DOM bridge (roadmap M5.8): the same debug Chrome, its Save button and search field
        ["browser_evaluate"] = 100, // 45
        ["browser_handle_dialog"] = 100, // 48
        ["browser_element_rect"] = 130, // 81
        ["browser_click"] = 100, // 42
        ["browser_type"] = 100, // 34
        ["browser_screenshot"] = 100, // 56 (the image is budgeted separately)

        // Input Control
        ["get_control_status"] = 150, // 65
        ["resume_input"] = 100, // 14
        ["release_all_input"] = 100, // 21

        // Step Sequences: a five-step form fill with each step's status and the last step's own result (roadmap M6.2)
        ["run_steps"] = 300, // 181

        // App Launch
        ["launch_application"] = 160, // 109 (with the window it found, and its monitorId since issue #12; 103 before)
        ["list_processes"] = 4_500, // 2,941 after the rename to Helmsman (2,962 before); 2,976: 40 processes, each with its parent, start time, integrity and windows (1,328 before M6.6)
        ["list_installed_apps"] = 1_150, // 761: the first 25 of 140 Start menu apps, packaged first, desktop apps with their paths (roadmap M6.5)
        ["kill_process"] = 100, // 28
        ["close_application"] = 100, // 49: one Notepad window

        // Layout Presets: 5 presets of 6 placements
        ["list_layouts"] = 400, // 239
        ["get_layout"] = 841, // 787 after the rename to Helmsman (798 before); 805: captured placements carry the window identity (M2.8), their monitor's id and name and their program (529 before M6.8)
        ["save_layout"] = 100, // 19
        ["apply_layout"] = 420, // 268 after the rename to Helmsman (274 before); 277: one result per placement (M2.8)
        ["save_workspace"] = 100, // the counts of a saved workspace (roadmap M7.5)
        ["restore_workspace"] = 400, // what each window's content needed, and the layout's result (roadmap M7.5)
        ["delete_layout"] = 100, // 4

        // Server Info: the default deny list, five host processes, two monitors
        ["get_server_info"] = 850, // 702 at 4.0.0, measured after the review fixes; 699 after the rename to Helmsman (704 before); 702 (634 before M6.9 listed the resources and prompts)
    };

    /// <summary>
    /// The token budget of the whole tools/list result (every tool's name, title, description, schemas and annotations), as
    /// clients that load every tool up front pay it for the whole session. A ratchet, not a margin: it sits just above the
    /// measured size (58,758 tokens, 235,029 bytes for 68 tools, October 2026, after M3.F32's screenshotMarks and observe on six action tools, M3.F8's launch arguments description, M3.F38's markPrefix, M4.2's CursorClamped and mouse buttons, and M4.1's key grammar, send_keys' delayMs and keysSent, and type_text's controlChars, M4.3's mouse_click, drag and press_keys, M4.4's type_text method and paste, and M5.2's targetId on get_browser_url and get_browser_content, +110 after the three cdpPort descriptions were shortened, less after get_active_browser_url's requireCdp stopped naming targetId, M5.7's get_browser_url description, M5.1's launch_browser_with_debug executablePath, port 0 and launch results, and M5.1's readiness sentence (cdpReady, cdpEndpoint, browserVersion, the 10-second wait) in its description, M5.3's useCdp on the three reading tools and their found debug port, and M5.6's paged get_browser_content (offset, selector, the page fields in its description, and offset's 'a uia page continues with useCdp=false'), and M5.4's close_debug_browser and launch_browser_with_debug's profile, reuseIfRunning and placement (launch_application's placement schema, about 420 tokens of the 791), with its cleanup advice shortened to close_debug_browser; then 60,504 tokens, 242,016 bytes for 72 tools after M5.5's list_tabs, activate_tab, browser_navigate and wait_for_browser, each with handle, the window selector and cdpPort; then 63,474 tokens, 253,893 bytes for 78 tools after M5.8's DOM bridge, browser_element_rect, browser_click, browser_type, browser_handle_dialog, browser_screenshot and browser_evaluate, each with handle, the window selector (156 tokens each), cdpPort and targetId; then 63,673 tokens, 254,692 bytes after M5.8's dialog option (dialog and promptText on browser_click, browser_type and browser_navigate) and browser_handle_dialog through UI Automation (window only, accept optional); then 64,078 tokens, 256,309 bytes after M6.1a's virtualScreen on get_monitors (+28), set_window_bounds' optional x/y and width/height pairs and nullable bringToFront (+87), get_browser_url's bare foreground selector (+41) and mouse_click's own click checks instead of 'as for click' (+249); then 61,957 tokens, 247,825 bytes after M6.1b cut the
    /// nine deprecated tools' descriptions to one line that names the replacement, sent take_screenshot, the
    /// handle parameters and drag to get_monitors, find_windows and mouse_click instead of the deprecated tools, and added
    /// get_server_info's moved field to its description (-2,121 in all); then 62,348 tokens, 249,390 bytes after M6.6's
    /// list_processes parameters (processId, pathContains, sortBy, limit, includeCommandLine) and result fields in its
    /// description (+361) and get_window_info's integrity fields (+31); then 63,402 tokens, 253,608 bytes for 79 tools after M6.2's run_steps, its description and the step item schema with the tool list; then 64,474 tokens, 257,896 bytes for 80 tools after M6.4's wait_for_visual in the opt-in visual toolset; then 66,562 tokens, 266,245 bytes for 82 tools after M6.3's read_screen_text and find_text_on_screen in the opt-in ocr toolset (+2,088, sharing their target and result descriptions); then 68,076 tokens, 272,301 bytes for 83 tools after M6.7's set_window_zorder (+522), the `monitor` parameter beside the deprecated monitorIndex on snap_window, move_window_to_monitor, snap_windows_batch, take_screenshot, the two OCR tools, wait_for_visual and the launch placement, set_window_bounds' unit, relativeTo and monitor (+233), get_monitors' new fields and get_server_info's pinnedWindows (+1,514 in all); then 68,433 tokens, 273,729 bytes for 84 tools after M6.5's list_installed_apps in the default-on launch toolset (about 200), launch_application's runAsAdmin and installed-app wording (about 115) and the batch item's runAsAdmin (about 40), +357 on top of M6.7; then 69,244 tokens, 276,974 bytes after M6.8's layout schema version 2 (save_layout's placements and includeMinimized, apply_layout's dryRun and placements, +775); then 69,284 tokens, 277,136 bytes after M7.3's isOnOtherDesktop in find_windows' includeCloaked and M7.4's takeover detection in get_control_status' description (+40); then 69,738 tokens, 278,951 bytes for 85 tools after M7.2's get_window_events in the default-on windows toolset (+454); then 69,922 tokens, 279,685 bytes after M7.1's captureMethod on capture_window and capture_with_elements (+172); then 70,244 tokens, 280,973 bytes after M7.1b's includeCursor, gridSpacing and zoom (+322); then 70,852 tokens, 283,408 bytes for 87 tools after M7.5's save_workspace and restore_workspace in the opt-in workspaces toolset (+602); then 65,683 tokens, 262,730 bytes for 78 tools after 3.0.0 removed the nine deprecated tools and every monitorIndex parameter (owner decision D1) and made text get_ui_elements' default format (D3) (-5,169); then 65,789 tokens, 263,156 bytes after the objects inside the arguments refused unknown members (additionalProperties false on the batch items, run_steps' steps, a launch's expectWindow and bounds) and run_steps' tool and set_windows_bounds_batch's coordinates became nullable, so that a missing one is refused (+106); then 65,848 tokens, 263,392 bytes with both, merged, after review F1-F3's UnsafeChromiumSwitch sentence on launch_application's arguments and kill_process's ApplicationFrameHost and ProcessTreeUnreadable wording (+77); then 65,836 tokens, 263,342 bytes after run_steps' tool and set_windows_bounds_batch's coordinates stopped offering null, which they refuse (-12); then 65,853 tokens, 263,411 bytes after issue #8's oem key names in press_keys' keys (+17); then 65,909 tokens, 263,634 bytes after issue #8's modifiers on scroll (+56), 263,635 after issue #8's follow-up oem key wording (+1 byte); then 66,088 tokens, 264,352 bytes after the review's description pass (clamped ranges said so, set_window_state's errors without AccessDenied, the window selector's own fields, a capture's last 32, UserInterrupted on type_text, drag and run_steps, denied embedded elements, the batch launch items' arguments and runAsAdmin, a launch placement's unknown or missing member), less the captures' repeated default-size sentence (+179); then 66,070 tokens, 264,280 bytes after the review's second description pass (input is paused, not only by the user, in the input tools' shared note, drag, type_text and four other tools; list_tabs' shownTargetId left out when it cannot be told; element_action's maxScrolls cut to 100; the monitor's device name; close_windows_batch's unknown item member; the batch launch items' fields) (-18); then 66,100 tokens, 264,400 bytes after the docs pass's cross-file notes (press_keys' oem_comma, oem_period, oem_102, abnt_c1 and abnt_c2; the OCR tools' mask over a window copied from the screen) (+30); then 66,140 tokens, 264,560 bytes after the follow-up to the docs pass (file_dialog's replace prompt answered when it names the file in full; the OCR tools' mask over a window copied from its device context; press_keys' ABNT keys told from the VK_OEM ones; resume_input's ResumeDeclined when input was paused again, not only by the user) (+40); then 66,141 tokens, 264,563 bytes with both, merged, after the merge's fixups (resume_input's ResumeNeedsUser that says the error says how, beside ResumeDeclined's input paused again) (+1); then 66,303 tokens, 265,209 bytes after issue #12's monitorIndex, monitorId, zone and spansMonitors in find_windows' description and get_window_info's restore, and issue #16's includeMinimized on find_windows (+162); then 66,483 tokens, 265,930 bytes after issue #14's minimized and maximized conditions, all and count on wait_for_window, and its description of the set (+180); then 66,545 tokens, 266,179 bytes with the fixes of issues #8 to #18 merged, adding run_steps' warnings of the other steps (issues #9 and #10), sessionLock in get_foreground_window's and get_desktop_state's descriptions (issue #18), and get_window_info's displayAffinity (issue #17) (+62); then 66,592 tokens, 266,366 bytes after the launch guard blocklist named the refused system tools and installer, shortcut and console files in launch_application's arguments and the batch items' arguments (+47); then 66,735 tokens, 266,940 bytes after allowHostTarget's question to the user (ConfirmationDeclined, ConfirmationRequired) in the allowHostTarget descriptions of the seven input tools, element_action, respond_to_dialog and file_dialog (+143); then 66,782 tokens, 267,125 bytes after send_keys' and press_keys' sentence that Win+R and Win+X are refused always (+47); then 66,931 tokens, 267,724 bytes after the allowHostTarget descriptions said the user is shown the whole input and input over 300 characters is refused (TextTooLong) (+149); then 67,073 tokens, 268,292 bytes after the allowHostTarget descriptions said a paste, drag or right or middle click into the host is refused (PasteNotAllowed) and respond_to_dialog's read asks nothing (+142); then 67,261 tokens, 269,041 bytes after the input tools' allowHostTarget description named the allowlist for the host (text, Enter, Tab, Backspace, navigation keys, Ctrl letters) (+188); then 67,308 tokens, 269,230 bytes after it narrowed the Ctrl letters to A/C/D/J/M/U/Z and refused modifiers around mouse input (+47); then 67,312 tokens, 269,247 bytes after launch_application's arguments said that the .msc consoles of System32 open (+4);
    /// then 67,317 tokens, 269,268 bytes after the input tools' allowHostTarget description said only primary clicks, moves and scrolls without modifiers go to the host, and named the right and middle clicks of PasteNotAllowed more briefly (+5);
    /// then 67,309 tokens, 269,233 bytes after the rename to Helmsman shortened the captures' default folder and list_layouts' presets folder in their descriptions (-8);
    /// then 67,311 tokens, 269,243 bytes after the settings were renamed HELMSMAN_ (HELMSMAN_ALLOW_USER_CLIPBOARD in get_clipboard's description, HELMSMAN_LAYOUTS_PATH in list_layouts') (+2);
    /// then 67,349 tokens, 269,393 bytes after the capture warnings CaptureUnchangedAfterInput and ExclusiveFullscreen in capture_window's and capture_with_elements' warnings sentence (+38);
    /// then 67,593 tokens, 270,369 bytes after observe 'changes' on the seven action tools and observe on run_steps, so an agent
    /// sees what an action changed in the same round (the shared observe sentence, element_action's, and run_steps' observe
    /// parameter and sentence) (+244);
    /// then 67,705 tokens, 270,820 bytes after the review of observe 'changes': what changed false means in the observe
    /// descriptions, and run_steps' observe sentence on its deadline and on a long observation (+112);
    /// then 67,711 tokens, 270,841 bytes after changed false was said for shortly after the act in the observe descriptions (+6);
    /// then 67,731 tokens, 270,921 bytes after run_steps' description said a value outside an argument's list refuses the run with its tool's code, such as InvalidControlType, not only InvalidArguments (+20);
    /// then 67,872 tokens, 271,485 bytes with both, merged, after the windowHandle description of type_text, send_keys and press_keys said that a
    /// dialog of the window's application that is already in front gets the keys, with a warning (backlog M7.11) (+141);
    /// then 67,975 tokens, 271,900 bytes with the three, merged, after file_dialog's description said that the path is read back and typed when the box
    /// does not hold it (FileNameNotSet), and that a save not seen at finalPath fails (FileSavedElsewhere with savedPath,
    /// SaveNotConfirmed) (backlog M7.9, +65), and after its review said that the file is awaited within timeoutMs, that an added
    /// extension is finalPath with a warning, and which replace prompt is handed back (+38);
    /// still 67,975 tokens, 271,898 bytes after it said that a save's path is typed and an open's set through the Value
    /// pattern (the M7.9 follow-up, 2 bytes less);
    /// then 68,005 tokens, 272,017 bytes after close_debug_browser's description and its confirm said that a browser this
    /// server started with a temporary profile needs no confirmation (backlog M7.15, +30);
    /// DefaultToolListTokenBudget measures the tools served by default), so every addition to the surface is a decision. When a change
    /// adds to the surface on purpose, raise it in the same change by what the failure message measures; when a change
    /// trims descriptions, lower it.
    /// </summary>
    public const int ToolListTokenBudget = 68_005;

    /// <summary>
    /// The token budget of the default tools/list (roadmap M6.1): the tools a server started without HELMSMAN_TOOLSETS,
    /// HELMSMAN_EXCLUDE_TOOLS and HELMSMAN_READ_ONLY serves, which is what nearly every user pays for in every session. A ratchet like
    /// <see cref="ToolListTokenBudget"/>, just above the measured size: 59,627 tokens (238,508 bytes, 70 tools) before M6.1,
    /// then 60,032 tokens (240,125 bytes) after M6.1a's virtualScreen on get_monitors, set_window_bounds' optional pairs (the
    /// nullable x, y, width and height are most of its 87 tokens), get_browser_url's foreground sentence and mouse_click's own
    /// click checks (+249); then 51,005 tokens (204,020 bytes, 58 tools) after M6.1b moved the nine deprecated tools (click,
    /// right_click, double_click, move_window, resize_window, get_all_windows, get_primary_monitor, list_screens,
    /// get_active_browser_url) to the opt-in deprecated toolset and the three geometry batches to the opt-in windows-batch
    /// toolset (-9,027); then 51,397 tokens (205,585 bytes) after M6.6's list_processes parameters and fields (+361) and
    /// get_window_info's integrity fields (+31), October 2026; then 52,451 tokens (209,803 bytes, 59 tools) after M6.2's run_steps in the steps
    /// toolset, on by default; then 53,638 tokens (214,551 bytes, 60 tools) after M6.7's set_window_zorder in windows (+522),
    /// set_window_bounds' percent placement (+233), the `monitor` parameters and get_monitors' and get_server_info's fields
    /// (+1,187 in all); then 53,995 tokens (215,979 bytes, 61 tools) after M6.5's list_installed_apps in the launch toolset, on by
    /// default, and runAsAdmin on launch_application and the batch item (+357); then 54,806 tokens (219,224 bytes, 61 tools) after M6.8's
    /// layout schema version 2 in the default-on layouts toolset: save_layout's placements item schema, includeMinimized and
    /// description, apply_layout's dryRun, placements and description (+775); then 54,847 tokens (219,386 bytes) after M7.3's isOnOtherDesktop and M7.4's
    /// takeover detection in get_control_status' description (+41); then 55,301 tokens (221,201 bytes, 62 tools) after M7.2's
    /// get_window_events in the windows toolset (+454); then 55,484 tokens (221,935 bytes) after M7.1's captureMethod on
    /// capture_window and capture_with_elements (+174); then 55,806 tokens (223,223 bytes) after M7.1b's includeCursor, gridSpacing
    /// and zoom (+322); then 55,673 tokens (222,690 bytes, 62 tools) after 3.0.0 removed the monitorIndex parameters and made
    /// text get_ui_elements' default format (-133); then 55,736 tokens (222,944 bytes) after the objects inside the arguments
    /// refused unknown members (additionalProperties false) and run_steps' tool became nullable, so that a missing one is refused
    /// (+63); then 55,795 tokens (223,180 bytes) with both, merged, after review F1-F3's launch_application arguments and kill_process wording (+77); then 55,792 tokens (223,166 bytes) after run_steps' tool stopped offering null, which it refuses (-3); then 55,809 tokens (223,235 bytes) after issue #8's oem key names in press_keys' keys (+17); then 55,865 tokens (223,458 bytes) after issue #8's modifiers on scroll (+56), 223,459 bytes after issue #8's follow-up oem key wording; then 56,034 tokens (224,133 bytes) after the review's description pass, as for ToolListTokenBudget (+169); then 56,009 tokens (224,033 bytes) after its second pass, as for ToolListTokenBudget (-25); then 56,021 tokens (224,083 bytes) after the docs pass's cross-file notes, press_keys' key names (+12); then 56,039 tokens (224,153 bytes) after the follow-up to the docs pass, as for ToolListTokenBudget less the OCR tools (+18), 224,156 bytes with both, merged, after the merge's fixups, as for ToolListTokenBudget; then 56,201 tokens (224,802 bytes) after issues #12 and #16, as for ToolListTokenBudget (+162); then 56,381 tokens (225,523 bytes) after issue #14, as for ToolListTokenBudget (+180); then 56,443 tokens (225,772 bytes) with the fixes of issues #8 to #18 merged, as for ToolListTokenBudget (+62); then 56,490 tokens (225,959 bytes) after the launch guard blocklist, as for ToolListTokenBudget (+47); then 56,634 tokens (226,533 bytes) after allowHostTarget's question to the user, as for ToolListTokenBudget (+144); then 56,680 tokens (226,718 bytes) after Win+R and Win+X, as for ToolListTokenBudget (+46); then 56,830 tokens (227,317 bytes) after the whole input in allowHostTarget's question, as for ToolListTokenBudget (+150); then 56,972 tokens (227,885 bytes) after the paste refusal for the host, as for ToolListTokenBudget (+142); then 57,159 tokens (228,634 bytes) after the allowlist for the host, as for ToolListTokenBudget (+187); then 57,206 tokens (228,823 bytes) after the narrower allowlist, as for ToolListTokenBudget (+47); then 57,210 tokens (228,840 bytes) after the System32 consoles in launch_application's arguments, as for ToolListTokenBudget (+4);
    /// then 57,216 tokens (228,861 bytes) after only primary clicks, moves and scrolls in allowHostTarget's description, as for ToolListTokenBudget (+6);
    /// then 57,207 tokens (228,826 bytes) after the rename to Helmsman, as for ToolListTokenBudget (-9);
    /// then 57,209 tokens (228,836 bytes) after the HELMSMAN_ settings, as for ToolListTokenBudget (+2);
    /// then 57,247 tokens (228,986 bytes) after the capture warnings CaptureUnchangedAfterInput and ExclusiveFullscreen, as for ToolListTokenBudget (+38);
    /// then 57,491 tokens (229,962 bytes) after observe 'changes' and run_steps' observe, as for ToolListTokenBudget (+244);
    /// then 57,604 tokens (230,413 bytes) after the review of observe 'changes', as for ToolListTokenBudget (+113);
    /// then 57,609 tokens (230,434 bytes) after changed false shortly after the act, as for ToolListTokenBudget (+5);
    /// then 57,629 tokens (230,514 bytes) after its tool's code for a value outside a list in run_steps' description, as for ToolListTokenBudget (+20);
    /// then 57,770 tokens (231,078 bytes) with both, merged, after the dialog of the window's application in the keyboard windowHandle description, as for ToolListTokenBudget (+141);
    /// then 57,874 tokens (231,493 bytes) with the three, merged, after file_dialog's read-back, typed path and failed saves (+65) and that change's review (+39), as for ToolListTokenBudget;
    /// then 57,873 tokens (231,491 bytes) after a save's typed path in file_dialog's description, as for ToolListTokenBudget (-1);
    /// then 57,903 tokens (231,610 bytes) after no confirmation for the server's own temporary-profile browser in close_debug_browser's description, as for ToolListTokenBudget (+30).
    /// A tool in a toolset that is off by default never moves it; a change to the default
    /// surface raises it by what the failure message measures, in the same change, or lowers it.
    /// </summary>
    public const int DefaultToolListTokenBudget = 57_903;

    /// <summary>
    /// The token budget of the tools/list a server started with HELMSMAN_TOOLSETS=lean serves: the small surface for agents
    /// that should finish desktop tasks fast, which re-read the tool list on every round. A ratchet like
    /// <see cref="DefaultToolListTokenBudget"/>, at the measured size: 23,279 tokens (93,115 bytes, 19 tools; December
    /// 2026, with close_window, scroll and wait_for_window, which the review added); then 23,538 tokens (94,152 bytes) with
    /// observe 'changes' and its review merged, as for ToolListTokenBudget on the lean tools (+259); then 23,541 tokens
    /// (94,164 bytes) after changed false shortly after the act, as for ToolListTokenBudget (+3); then 25,428 tokens
    /// (101,711 bytes, 20 tools) with drag, the one lean tool that holds a mouse button down while the pointer moves: without
    /// it a lean agent could not draw, move a slider, drag and drop or select by dragging (+1,887); then 25,448 tokens
    /// (101,791 bytes) after its tool's code for a value outside a list in run_steps' description, as for
    /// ToolListTokenBudget (+20); then 25,542 tokens (102,167 bytes) with both, merged, after the dialog of the window's
    /// application in the keyboard windowHandle description, as for ToolListTokenBudget on type_text and press_keys
    /// (+94). A tool that would raise
    /// it must be worth more to every lean session than what it costs each round.
    /// </summary>
    public const int LeanToolListTokenBudget = 25_542;

    /// <summary>
    /// The tools of the lean preset with the always-on server toolset, pinned: a tool joins or leaves it as a decision, with
    /// the docs (docs/TOOLS.md, Toolsets) and <see cref="LeanToolListTokenBudget"/> in the same change.
    /// </summary>
    private static readonly string[] LeanTools =
    [
        "get_server_info", "get_control_status", "resume_input", "release_all_input",
        "focus_window", "close_window", "wait_for_window",
        "capture_window",
        "get_desktop_state", "find_ui_elements", "read_element_text", "wait_for_element",
        "mouse_click", "drag", "type_text", "press_keys", "scroll", "element_action",
        "launch_application",
        "run_steps",
    ];

    /// <summary>
    /// The most tokens one tool object (name, title, description, input schema, annotations) may cost in tools/list (roadmap
    /// M6.1). Not a ratchet but a cap: a tool that needs more is doing too much, or repeats what another tool or the server
    /// instructions say. It sits about 100 tokens above the largest tool, so an error code or a sentence still fits: the
    /// plan's 2,400 came from compact estimates (2,337 and 2,279), and measured as the SDK writes them the largest were
    /// capture_with_elements (2,396, 104 of room) and element_action (2,386, 114 of room), October 2026; capture_with_elements
    /// reached 2,481 and then 2,514 in the review's description pass, which shortened it to 2,416 (element_action 2,399 after the second pass). Do not raise it
    /// when a tool reaches it; shorten the tool or split what it does.
    /// </summary>
    public const int ToolSchemaTokenCap = 2_500;

    /// <summary>
    /// The token budget of each toolset's tools in tools/list (roadmap M6.1): what turning the toolset on adds, and what turning
    /// it off saves. Ratchets, just above the measured sizes (the comments, October 2026); docs/TOOLS.md publishes the measured
    /// sizes in its toolsets table. A change that grows a toolset raises its budget by what the failure message measures.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, int> ToolsetTokenBudgets = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["server"] = 1_121, // 1,085 with resume_input's ResumeNeedsUser that says the error says how, beside ResumeDeclined's input paused again (the merge's fixups); 1,084 with resume_input's ResumeDeclined when input was paused again, not only by the user (the follow-up to the docs pass); 1,081 with resume_input for any pause, not only the user's (the review's second description pass); 1,090 after the review fixes; 1,056 (1,038 before M6.7's pinnedWindows in get_server_info)
        ["windows"] = 11_687, // 11,683 with get_window_info's displayAffinity (issue #17) and get_foreground_window's sessionLock (issue #18) merged (+32); 11,651 with issue #14's minimized and maximized conditions, all and count on wait_for_window (+181); 11,470 with issue #12's monitor fields, zone and spansMonitors in find_windows' description, get_window_info's restore and issue #16's includeMinimized (+161); 11,309 with close_windows_batch's unknown item member and the monitor's device name (the review's second description pass); 11,292 after the review fixes; 11,285 without monitorIndex on snap_window and move_window_to_monitor (3.0.0); 11,343: 14 tools after M7.2's get_window_events (+423; 10,884 for 13 tools before it), 11 of them with the window selector (13,724 before M6.1b moved six out; 9,921 before M6.6's get_window_info integrity fields; 9,952 before M6.7's set_window_zorder, monitor and percent placement)
        ["monitors"] = 212, // 176 with the monitor name that is not friendlyName (the review's description pass); 167: get_monitors alone since M6.1b (314 with get_primary_monitor and list_screens; 118 before M6.7's identity fields)
        ["capture"] = 6_329, // 6,281 with the captures' default folder after the rename to Helmsman (6,288 before); 6,293 with the monitor's device name (the review's second description pass); 6,291 without the default-size sentence the format and maxDimension parameters repeat, with a capture's last 32 (the review's description pass); 6,388 after the review fixes; 6,390 without take_screenshot's monitorIndex (3.0.0); 6,419 after M7.1b's includeCursor and gridSpacing on take_screenshot, capture_region and capture_window and capture_region's zoom (+322); 6,097 after M7.1's captureMethod on capture_window and capture_with_elements (+147); before it: 5,914 (5,856 before M6.7's monitor on take_screenshot)
        ["elements"] = 8_359, // 8,347 with get_desktop_state's sessionLock (issue #18); 8,323 with denied embedded elements on the reads and clamped ranges said so (the review's description pass); 8,282 with get_ui_elements' text default (3.0.0); 8,262 before
        ["input"] = 16_126, // 16,126 with a save's path typed and an open's set through the Value pattern in file_dialog's description (the M7.9 follow-up, -1); 16,127 with the three fixes merged, after file_dialog's read-back, typed path and failed saves (FileNameNotSet, FileSavedElsewhere, SaveNotConfirmed; backlog M7.9, +65) and its awaited file, added extension and the replace prompt handed back (the M7.9 review, +39); 16,023 with the dialog of the window's application in the keyboard windowHandle description (+141); 15,882 with changed false shortly after the act in the shared observe sentence (+5); 15,877 with what changed false means in the shared observe sentence (+70); 15,776 with observe 'changes' in the shared observe sentence (+109); 15,636 at 4.0.0, measured after the review fixes; 15,631 with the narrower allowlist and mouse modifiers refused for the host (+47); 15,584 with the allowlist for the host in allowHostTarget's description (+187); 15,397 with the paste, drag and right or middle click refusal for the host and respond_to_dialog's read (+142); 15,255 with the whole input shown in allowHostTarget's question and TextTooLong over 300 characters (+150); 15,105 with send_keys' and press_keys' Win+R and Win+X sentence (+46); 15,059 with allowHostTarget's question to the user in the allowHostTarget descriptions (+108); 14,915 with file_dialog's replace prompt answered when it names the file in full and press_keys' ABNT keys told from the VK_OEM ones (the follow-up to the docs pass); 14,900 with press_keys' oem_comma, oem_period, oem_102, abnt_c1 and abnt_c2 (the docs pass's cross-file notes); 14,888 with the shorter pause sentence every input tool carries, and drag's and type_text's (input is paused, not only by the user), and mouse_click's windowHandle sentence (the review's second description pass); 14,948 with UserInterrupted on type_text and drag, file_dialog's extensionless overwrite and clamped ranges said so (the review's description pass); 14,838: 10 tools, with scroll's modifiers and press_keys' oem key names (issue #8; 14,758 before; 19,415 with the click trio before M6.1b)
        ["clipboard"] = 750, // 733 with HELMSMAN_ALLOW_USER_CLIPBOARD in get_clipboard's description; 732 with set_clipboard's pause wording (the review's second description pass); 734
        ["launch"] = 3_524, // 3,492 at 4.0.0, measured after the review fixes; 3,488 with the refused system tools and installer, shortcut and console files named in launch_application's arguments and the batch items' (the launch guard blocklist); 3,435 with the batch items named as launch_application's parameters except waitForWindow and waitTimeoutMs (the review's second description pass); 3,417 with the batch items' arguments and runAsAdmin, a single launch's ElevationNotConfirmed and a placement's unknown or missing member (the review's description pass); 3,371 after the review fixes; 3,335 with launch_application's UnsafeChromiumSwitch sentence (review F2); 3,292 without the placement's monitorIndex (3.0.0); 3,336 (2,890 before M6.7's placement monitor, 2,979 before M6.5's list_installed_apps and runAsAdmin)
        ["process"] = 2_343, // 2,307 after the review's description pass; 2,314 after the review fixes; 2,282 (1,921 before M6.6's list_processes parameters and fields)
        ["layouts"] = 2_035, // 1,997 with HELMSMAN_LAYOUTS_PATH in list_layouts' description; 1,996 with list_layouts' presets folder after the rename to Helmsman (1,998 before); 1,999 with the placements' monitor device name (the review's second description pass); 1,997 after the review fixes; 1,992 (1,181 before M6.8's save_layout placements and apply_layout dryRun and placements)
        ["workspaces"] = 620, // 609: save_workspace and restore_workspace, off by default (roadmap M7.5)
        ["steps"] = 1_255, // 1,236 with its tool's code for a value outside a list in run_steps' checked-first sentence (+20, from 1,216); 1,205 with run_steps' observe parameter and sentence (+75); 1,100 at 4.0.0, measured after the review fixes; 1,094 with UserInterrupted and the takeover warning (the review's description pass); 1,062 after the review fixes; 1,055: run_steps alone (roadmap M6.2), its description and the steps' item schema with the tool list
        ["browser"] = 4_396, // 4,360 with list_tabs' shownTargetId left out when it cannot be told (the review's second description pass); 4,351 with list_tabs' shown tab, close_debug_browser's ProcessTreeUnreadable and clamped timeouts (the review's description pass); 4,318 after the review fixes; 4,334 without the placement's monitorIndex (3.0.0); 4,356 (4,674 with get_active_browser_url before M6.1b; 4,315 before M6.7's placement monitor)
        ["browser-actions"] = 3_580, // 3,544 with the window selector named without find_windows (the review's description pass); 3,577 (off by default)
        ["browser-script"] = 499, // 463 with the window selector named without find_windows (the review's description pass); 468 (off by default)
        ["visual"] = 1_171, // 1,135 with the monitor's device name (the review's second description pass); 1,134 with the covering windows a BitBltFallback frame shows (the review's description pass); 1,116 (off by default): wait_for_visual with handle, the window selector, a region, monitor and since (roadmap M6.4; 1,145 with monitorIndex before 3.0.0, 1,072 before M6.7)
        ["windows-batch"] = 2_153, // 2,117 with the monitor's device name on snap_windows_batch's items (the review's second description pass); 2,115 with the state batch's errors without AccessDenied, an unknown member refusing the call and clamped delays (the review's description pass); 2,078 without null on the bounds items' coordinates, which they refuse; 2,087 with additionalProperties false on the bounds and state items, the bounds items' nullable coordinates and the pixels-only description; 2,044 without the snap items' monitorIndex (3.0.0); 2,066 (off by default since M6.1b; 1,978 before M6.7's monitor on snap_windows_batch's items)
        ["ocr"] = 2_269, // 2,233 with the mask over a window copied from its device context (BitBltFallback; the follow-up to the docs pass); 2,210 with the mask over a window copied from the screen (the docs pass's cross-file notes); 2,193 with the monitor's device name (the review's second description pass); 2,189 with the window selector named without find_windows (its first); 2,195 without monitorIndex (3.0.0); 2,254 (off by default, roadmap M6.3): read_screen_text and find_text_on_screen (2,087 before M6.7's monitor)
    };

    /// <summary>
    /// The token budget of resources/list, resources/templates/list and prompts/list together (roadmap M6.9), outside tools/list:
    /// clients list them when they connect, but Claude Code shows them to the user (as @-mentions and slash commands) rather
    /// than loading them into the model's context. A ratchet like <see cref="ToolListTokenBudget"/>, just above the measured
    /// size: 646 tokens for two resources, one template and four prompts (October 2026), 650 after the scheme became helmsman://
    /// (release 4.0.0). A change that adds a resource or
    /// prompt, or lengthens their descriptions, raises it by what the failure message measures.
    /// </summary>
    public const int ResourcesAndPromptsListTokenBudget = 655;

    public static TheoryData<string> ServedTools() => EveryToolContractTests.ServedTools();

    public static TheoryData<string> ToolsetNames()
    {
        var data = new TheoryData<string>();
        foreach (var toolset in Toolsets.Server.Toolsets)
        {
            data.Add(toolset.Name);
        }

        return data;
    }

    [Fact]
    public async Task ToolList_StaysWithinItsBudget()
    {
        // Act - the tools as a client receives them, serialized as the SDK writes them
        var tools = await ToolSurface.ListToolsAsync();
        var bytes = ToolSurface.WireBytes(tools);
        var tokens = ToolSurface.EstimatedTokens(bytes);

        // Assert
        tokens.Should().BeLessThanOrEqualTo(ToolListTokenBudget,
            "tools/list is about {0} tokens ({1} bytes, {2} tools; budget {3}); if the surface grew on purpose, raise the budget",
            tokens, bytes, tools.Count, ToolListTokenBudget);
    }

    [Fact]
    public async Task ResourcesAndPromptsLists_StayWithinTheirBudget()
    {
        // Act - the three lists as a client receives them, serialized as the SDK writes them
        var lists = await ResourceSurface.ListAsync();
        var tokens = ResourceSurface.Tokens(lists);

        // Assert
        tokens.Should().BeLessThanOrEqualTo(ResourcesAndPromptsListTokenBudget,
            "resources/list, resources/templates/list and prompts/list are about {0} tokens (budget {1}); if they grew on purpose, " +
            "raise the budget", tokens, ResourcesAndPromptsListTokenBudget);
    }

    [Fact]
    public async Task DefaultToolList_StaysWithinItsBudget()
    {
        // Act - the tools of a server started with no toolset variables
        var tools = await ToolSurface.ListDefaultToolsAsync();
        var bytes = ToolSurface.WireBytes(tools);
        var tokens = ToolSurface.EstimatedTokens(bytes);

        // Assert
        tokens.Should().BeLessThanOrEqualTo(DefaultToolListTokenBudget,
            "the default tools/list is about {0} tokens ({1} bytes, {2} tools; budget {3}); if the default surface grew on purpose, " +
            "raise the budget, and if a tool should not cost every user this, put it in a toolset that is off by default",
            tokens, bytes, tools.Count, DefaultToolListTokenBudget);
    }

    [Fact]
    public async Task DefaultToolList_IsTheToolsOfTheToolsetsOnByDefault()
    {
        // The default ratchet measures what users get: every tool of a default toolset, and nothing of an opt-in one
        var served = (await ToolSurface.ListDefaultToolsAsync()).Select(t => (string)t!["name"]!).ToList();
        var expected = Toolsets.Server.Toolsets.Where(t => t.OnByDefault).SelectMany(t => t.Tools);

        served.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task LeanToolList_IsThePinnedTools()
    {
        // Act - the tools of a server started with HELMSMAN_TOOLSETS=lean
        var served = (await ToolSurface.ListLeanToolsAsync()).Select(t => (string)t!["name"]!).ToList();

        // Assert
        served.Should().BeEquivalentTo(LeanTools);
        Toolsets.Server.FindPreset(Toolsets.LeanPreset)!.Tools.Should().BeEquivalentTo(
            LeanTools.Except(Toolsets.Server.Find(Toolsets.ServerToolset)!.Tools), "the always-on toolset comes with any preset");
    }

    [Fact]
    public async Task LeanToolList_StaysWithinItsBudget()
    {
        // Act
        var tools = await ToolSurface.ListLeanToolsAsync();
        var bytes = ToolSurface.WireBytes(tools);
        var tokens = ToolSurface.EstimatedTokens(bytes);

        // Assert
        tokens.Should().BeLessThanOrEqualTo(LeanToolListTokenBudget,
            "the lean tools/list is about {0} tokens ({1} bytes, {2} tools; budget {3}); if it grew on purpose, raise the budget, " +
            "and keep the preset small: every lean session pays for each tool on every round",
            tokens, bytes, tools.Count, LeanToolListTokenBudget);
    }

    [Fact]
    public void EveryToolset_HasATokenBudget()
    {
        ToolsetTokenBudgets.Keys.Should().BeEquivalentTo(Toolsets.Server.Toolsets.Select(t => t.Name),
            "every toolset's share of tools/list is measured; a new toolset needs a budget here (see TESTING.md)");
    }

    [Theory]
    [MemberData(nameof(ToolsetNames))]
    public async Task EveryToolset_StaysWithinItsBudget(string toolset)
    {
        // Arrange
        var budget = ToolsetTokenBudgets.GetValueOrDefault(toolset);

        // Act
        var tokens = ToolSurface.ToolsetTokens(await ToolSurface.ListToolsAsync(), Toolsets.Server.Find(toolset)!);

        // Assert
        tokens.Should().BeLessThanOrEqualTo(budget,
            "the tools of toolset '{0}' are about {1} tokens of tools/list (budget {2}); if it grew on purpose, raise its budget",
            toolset, tokens, budget);
    }

    [Fact]
    public async Task EveryTool_SchemaWithinCap()
    {
        // Act
        var tools = await ToolSurface.ListToolsAsync();
        var over = tools
            .Select(tool => (Name: (string)tool!["name"]!, Tokens: ToolSurface.EstimatedTokens(ToolSurface.WireBytes(tool))))
            .Where(tool => tool.Tokens > ToolSchemaTokenCap)
            .Select(tool => $"{tool.Name}: about {tool.Tokens} tokens")
            .ToList();

        // Assert
        over.Should().BeEmpty(
            "no tool object may cost more than {0} tokens of tools/list: shorten its description or parameters, or split what it does",
            ToolSchemaTokenCap);
    }

    [Fact]
    public void EveryServedTool_HasATextBudget()
    {
        TextTokenBudgets.Keys.Should().BeEquivalentTo(ServerToolCatalog.ServedToolNames,
            "every tool's typical result is measured; a new tool needs a budget here (see TESTING.md)");
    }

    [Theory]
    [MemberData(nameof(ServedTools))]
    public async Task TypicalResult_StaysWithinItsTokenBudget(string tool)
    {
        // Arrange
        var budget = TextTokenBudgets.GetValueOrDefault(tool);

        // Act
        var result = await EveryToolContractTests.TypicalCallAsync(tool);
        var text = result.Content.OfType<TextContentBlock>().Select(t => t.Text).ToList();
        var textTokens = ToolSurface.EstimatedTokens(text.Sum(t => Encoding.UTF8.GetByteCount(t)));

        // Assert
        textTokens.Should().BeLessThanOrEqualTo(budget,
            "the typical result of '{0}' is about {1} tokens of JSON (budget {2}); if it grew on purpose, raise its budget",
            tool, textTokens, budget);

        foreach (var image in result.Content.OfType<ImageContentBlock>())
        {
            var (width, height) = ImageSize(text);
            var imageTokens = width * height / PixelsPerImageToken;
            imageTokens.Should().BeLessThanOrEqualTo(ImageTokenBudget,
                "the {0} x {1} image of '{2}' costs about {3} tokens; captures are scaled to 1568 pixels on the long edge by default",
                width, height, tool, imageTokens);
            image.DecodedData.ToArray().Should().NotBeEmpty();
        }
    }

    [Fact]
    public async Task TheTypicalResults_HaveTheTypicalSizes()
    {
        // The budgets mean something only if the typical call really returns a typical desktop's worth of data
        Json(await EveryToolContractTests.TypicalCallAsync("find_windows")).GetArrayLength().Should().Be(TypicalDesktop.Windows.Count);
        Json(await EveryToolContractTests.TypicalCallAsync("list_processes")).GetArrayLength().Should().Be(TypicalDesktop.Processes.Count);
        Json(await EveryToolContractTests.TypicalCallAsync("get_ui_elements")).GetProperty("totalElementCount").GetInt32()
            .Should().Be(TypicalDesktop.UiTreeElements);
        Json(await EveryToolContractTests.TypicalCallAsync("get_browser_content")).GetProperty("contentLength").GetInt32()
            .Should().Be(TypicalDesktop.ArticleLength);
        Json(await EveryToolContractTests.TypicalCallAsync("list_layouts")).GetArrayLength().Should().Be(TypicalDesktop.Layouts.Count);

        var screenshot = Json(await EveryToolContractTests.TypicalCallAsync("take_screenshot"));
        screenshot.GetProperty("width").GetInt32().Should().Be(1568, "a 2560 x 1440 monitor is scaled to the default long edge");
        screenshot.GetProperty("originalWidth").GetInt32().Should().Be(2560);
    }

    /// <summary>
    /// observe 'changes' (the speed work, December 2026): the typical change of an action, 8 elements added, 2 renamed and
    /// 1 toggled in the typical Notepad state with a new title, stays within this, measured as the action tools return it. The
    /// caps of <see cref="DesktopStateChanges"/> (30 added, 10 removed, 10 updated) bound the worst case to
    /// <see cref="ChangesAtTheCapsTokenBudget"/>. A ratchet just above the measured 162 tokens.
    /// </summary>
    public const int TypicalChangesTokenBudget = 180;

    /// <summary>
    /// observe 'changes' at its caps: 30 lines added, 10 removed and 10 updated, each of a typical length. A ratchet just above
    /// the measured 770 tokens.
    /// </summary>
    public const int ChangesAtTheCapsTokenBudget = 800;

    [Fact]
    public async Task TypicalChanges_StayWithinTheirTokenBudget()
    {
        // Arrange - the typical state as after, read for comparison (a stamp per line, and whole: a comparison read takes up
        // to 500 elements); before it, the first 8 lines were not there, the next 2 had other names and the one after was
        // toggled off
        var read = JsonSerializer.Deserialize<DesktopState>(
            (await EveryToolContractTests.TypicalCallAsync("get_desktop_state")).Content.OfType<TextContentBlock>().Single().Text,
            ToolJson.SerializerOptions)!;
        var lines = read.Elements!.Text!.Split('\n');
        lines.Length.Should().BeGreaterThan(12, "the typical state lists a window's worth of elements");
        var after = read with
        {
            Elements = read.Elements with
            {
                Truncated = false,
                TruncationReason = null,
                Stamps = lines.Select((_, i) => (ElementStamp?)new ElementStamp(ToggleState: i == 10 ? 1 : null)).ToList()
            }
        };
        var renamed = lines.Skip(8).Select((line, i) => i < 2 ? Regex.Replace(line, "'[^']*'", "'Old name'") : line).ToList();
        var before = after with
        {
            WindowTitle = "Untitled - Notepad",
            Elements = after.Elements with
            {
                Text = string.Join('\n', renamed),
                Stamps = renamed.Select((_, i) => (ElementStamp?)new ElementStamp(ToggleState: i == 2 ? 0 : null)).ToList()
            }
        };

        // Act
        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);
        var tokens = ToolSurface.EstimatedTokens(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(changes, ToolJson.SerializerOptions)));

        // Assert
        changes.Changed.Should().BeTrue();
        changes.Updated!.Split('\n').Should().HaveCount(3).And.Contain(line => line.EndsWith("(now on)"));
        tokens.Should().BeLessThanOrEqualTo(TypicalChangesTokenBudget, "a typical changes result is about {0} tokens", tokens);
    }

    [Fact]
    public void ChangesAtTheCaps_StayWithinTheirTokenBudget()
    {
        // Arrange - 60 removed, 60 added and 20 renamed lines of a typical length, so every cap is reached
        static string Line(int i, string name) => $"w1e{i} Button '{name}' aid=button{i} @{i},{i * 2} 80x24";
        var beforeLines = Enumerable.Range(1, 80).Select(i => Line(i, $"Old button {i}")).ToList();
        var afterLines = Enumerable.Range(61, 20).Select(i => Line(i, $"New button {i}"))
            .Concat(Enumerable.Range(100, 60).Select(i => Line(i, $"Added button {i}"))).ToList();
        DesktopState State(IEnumerable<string> text) => new(true, 0x100, "Form", null, SessionLockState.Unlocked, null, null,
            new DesktopInputState(false), null, null, null,
            new DesktopElements(string.Join('\n', text), 80, false, null, ElementSearchScope.Window), null, null, 1);

        // Act
        var changes = DesktopStateChanges.Compare(State(beforeLines), State(afterLines), beforeWindowGone: false);
        var tokens = ToolSurface.EstimatedTokens(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(changes, ToolJson.SerializerOptions)));

        // Assert
        (changes.AddedMore, changes.RemovedMore, changes.UpdatedMore).Should().Be((30, 50, 10));
        tokens.Should().BeLessThanOrEqualTo(ChangesAtTheCapsTokenBudget, "changes at the caps are about {0} tokens", tokens);
    }

    private static (int Width, int Height) ImageSize(IReadOnlyList<string> text)
    {
        using var metadata = JsonDocument.Parse(text.Single());
        return (metadata.RootElement.GetProperty("width").GetInt32(), metadata.RootElement.GetProperty("height").GetInt32());
    }

    private static JsonElement Json(CallToolResult result) =>
        JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text).RootElement.Clone();
}
