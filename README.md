<p align="center">
  <img src="docs/images/helmsman-icon.svg" alt="Helmsman icon: a brass ship's wheel on a navy disc" width="128" height="128">
</p>

# Helmsman

[![Build](https://github.com/mortenbrudvik/Helmsman/actions/workflows/build.yml/badge.svg)](https://github.com/mortenbrudvik/Helmsman/actions/workflows/build.yml)
[![Test](https://github.com/mortenbrudvik/Helmsman/actions/workflows/test.yml/badge.svg)](https://github.com/mortenbrudvik/Helmsman/actions/workflows/test.yml)
![Coverage](https://img.shields.io/badge/coverage-90%25-green)

An MCP (Model Context Protocol) server that enables AI assistants like Claude to manage Windows applications, windows, and desktop layouts, and to operate the controls inside them.

## Features

- **Desktop State** - `get_desktop_state` returns in one call the window in front, whether the session is locked, the windows, the focused element, the cursor, held keys, the pause, and a window's open popups and interactive elements as compact text lines with refs; optionally a capture
- **Find Controls** - Find controls by name, automation id, control type or class at any depth in one call (`find_ui_elements`), also in a window's open menus, dropdowns and dialogs and, with `searchVirtualized`, among the rows a long list has not created yet; each element gets a ref (`w4120035e17`) that names it in every later call and never silently names another element
- **Act on Controls** - `element_action` acts through UI Automation patterns without moving the mouse: invoke, toggle, set a value, select, expand, scroll, realize a list row, focus, and open a menu path such as `File>Save As`, with the element's state before and after; the same checks as input (target policy, the agent's own window, elevated apps, modal dialogs, the pause)
- **Dialogs** - Read a dialog's text and buttons, then press a button by its standard name in any language or by its text, only in the dialog the agent named (`respond_to_dialog`; only cancel may go to the dialog in front unnamed); complete an Open or Save As dialog with a full path, confirming a save by the file written (`file_dialog`)
- **Waits** - Wait on the server for a window to open, close, come to the front, minimize, maximize or change its title, or for a set of windows to open, close, minimize or come back (`wait_for_window`), or for a control to appear, go, become enabled or show a text (`wait_for_element`), instead of sleeping
- **Read Text and Tables** - Read a document's, field's or label's text a page at a time (`read_element_text`) and a grid's or list's headers and cells (`read_table`); password fields are never read
- **Window Discovery** - Find and list app windows by title, process name, class name, or handle, without hidden cloaked, tool or shell windows; UWP apps are reported under their own process
- **Window Selectors** - Every tool that acts on a window can name it with a selector (`{"processName": "notepad"}`) instead of a handle; a selector that matches no window or several does nothing and says so, with the candidates
- **Window Control** - Move, resize, minimize, maximize, snap, and close windows, placing the visible frame and reporting the window as it is afterwards; closes are verified and report a "Save changes?" prompt instead of answering it
- **Multi-Monitor Support** - Move windows between monitors, get display information
- **Screenshot Capture** - Capture screens, regions, windows or one element of a window; Set-of-Marks captures box each control with its ref and list it in a legend; captures come back as images the model sees, sized for vision, with a `captureId` that the mouse tools take to click a point seen in the image
- **Screen Text (OCR)** - (opt-in `ocr` toolset) Read and find text with Windows OCR where UI Automation shows none (canvas apps, games, remote desktops, rendered PDFs): lines and words with screen boxes, and click points the mouse tools take through a `captureId`; a window of an app your policy denies is refused, and such windows are blacked out before OCR wherever the pixels can show them (a region, a monitor, a window copied from the screen), but such an app's content inside an allowed app's window (an embedded WebView2, a preview) is read. It uses the OCR languages installed in Windows and never installs one
- **UI Automation** - Retrieve UI element trees with bounding boxes and refs, list a window's open menus, dropdowns and dialogs, and check which element has keyboard focus or sits at a screen point; read through the UI Automation 3 COM client with per-call timeouts by default (`HELMSMAN_UIA_ENGINE`); the first read of a page in a Chromium browser or an Electron app waits briefly for its accessibility tree (`launch_application` `forceAccessibility` builds it from the start)
- **Input Simulation** - Click any mouse button one to three times, with modifier keys (Ctrl+click, middle and triple clicks), drag and drop, move the mouse cursor, scroll (with Ctrl or Shift held to zoom or scroll sideways), type text, send key combinations and press key chords by name (`ctrl+shift+t`), aimed at a named window and kept off the agent's own terminal, elevated windows and denied apps
- **Clipboard** - Read what the agent copied and put text on the clipboard to paste it; the user's own clipboard is read, and pasted, only with the user's consent, and content password managers mark as private never
- **Browser Reading** - Read the URL and page text of browser windows through UI Automation or the Chrome DevTools Protocol
- **Browser Tabs and Navigation** - List a debug browser's tabs, wait for a page's URL, text or element, and (opt-in `browser-actions` toolset) show a tab or open a URL with a load wait, through CDP only
- **Browser Page (DOM Bridge)** - (opt-in `browser-actions` and `browser-script` toolsets) Click, type, answer JavaScript dialogs and capture a debug browser's page through CDP, without the real mouse or keyboard and without taking the foreground; place a page's element on the screen in physical pixels for the desktop tools; run a script (only with `browser-script`, which turning on clicks and typing does not turn on); and hand the browser to Playwright MCP (`--cdp-endpoint`) for anything richer
- **Application Launch** - Start applications with arguments, open URLs, Settings pages and packaged (Store) apps, and get back the window the launch opened, whichever process owns it; place it in the same call (snap, bounds, monitor, state, focus), or use a window of the app that is already open. `list_installed_apps` lists the Start menu's apps; a packaged app's `appId` (or an app's exact name) launches it with its own process ID, and `runAsAdmin` starts an `.exe` elevated after the user's UAC approval
- **Process Management** - List running processes, close a whole application gracefully, terminate processes safely
- **Layout Presets** - Save and restore window arrangements: each window's monitor by identity (so a layout survives docking), its restore rectangle and the program or app to start for it; or a layout the agent writes (snap positions, monitor names), checked before it is saved. A dry run shows what apply would move, and the user confirms before an agent-written layout starts programs
- **Server Info and Instructions** - `get_server_info` reports the build, the DPI awareness, the desktop state, the agent's host windows, the pause and the toolsets in force, with warnings; every MCP client gets usage instructions in the handshake, with or without the plugin skill
- **Resources and Prompts** - Three read-only MCP resources (`helmsman://monitors`, `helmsman://windows`, `helmsman://layouts/{name}`) with the JSON of get_monitors, find_windows and get_layout, and four prompts (`automate_app`, `arrange_workspace`, `fill_form`, `diagnose_click`) that write out the locate, act, verify loop for clients without the plugin skill; they follow the toolsets and add nothing to tools/list. See [Resources and Prompts](docs/TOOLS.md#resources-and-prompts)
- **Toolsets** - Serve only the tools you want (`HELMSMAN_TOOLSETS`, `HELMSMAN_EXCLUDE_TOOLS`), or only tools that read (`HELMSMAN_READ_ONLY=1`); see [Toolsets](docs/TOOLS.md#toolsets). The default serves 62 of the 78 tools: the browser actions and scripts, the visual waits, the window batches, OCR and workspaces are opt-in. For an agent that should finish desktop tasks fast, `HELMSMAN_TOOLSETS=lean` serves the 20 tools of the observe-act loop in about 25,500 tokens of tools/list instead of about 57,900, which the agent reads again every round
- **Audit Log** - Every input, element action, dialog answer, close, kill, launch, layout-write (apply, save, delete), clipboard and browser tab or navigation call is recorded, without typed text, values or clipboard content, so you can see afterwards what was sent where; see [Audit log](docs/TOOLS.md#audit-log)

## Installation

### Prerequisites

- Windows 10/11 (x64)
- [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) (the "Windows Desktop Runtime" download).
  The server exe is framework-dependent and uses WPF's UI Automation client (for browser reading, the close prompts and
  the `uia2` engine), so the base .NET Runtime alone is not enough:
  without the Desktop Runtime the server exits at startup and no Helmsman tools appear.
  Check with `dotnet --list-runtimes`, which should list `Microsoft.WindowsDesktop.App 10.x`.
  Releases up to 2.1.0 ran on .NET 8 (end of support 2026-11-10); later releases need .NET 10, and the .NET 8
  Desktop Runtime alone no longer starts them.

### Option 1: Claude Code Plugin (Recommended)

Install as a Claude Code plugin:

```bash
# Add the marketplace
/plugin marketplace add mortenbrudvik/Helmsman

# Install the plugin
/plugin install helmsman@helmsman-marketplace
```

Then restart Claude Code. The plugin includes a skill with usage guidance.

The plugin runs the pre-built `bin/helmsman.exe` from this repository, so it needs the
.NET 10 Desktop Runtime too. That exe is rebuilt at each release and can lag behind `main` in between:
the tools and safety behaviour described here are those of the source on `main`, and the plugin gets
them with the next release (its version is `serverInfo.version` in the MCP handshake).

### Upgrading from 3.x

Release 4.0.0 renamed the product from Windows App Manager to Helmsman: the plugin, its marketplace and repository, the
MCP server, the skill, the exe, the data folders, the settings and the resources. Claude Code sees it as a new plugin,
so a 3.x install does not update to it: follow the steps below. Calls that worked with 3.2.0 can also be refused now:
`allowHostTarget` asks you first and sends only some input, more programs and file types are refused at launch, and
Win+R and Win+X are never sent. See release 4.0.0 under [Changes for existing
clients](docs/TOOLS.md#changes-for-existing-clients).

The steps are the same for a 3.2.0 installed from this repository's main branch after the release, whose exe was
`win-desktop-mcp.exe`: its plugin, marketplace, skill, server name, settings and resources had the 3.x names. Where its
files are elsewhere, the notes below say so.

**1. Replace the plugin.**

1. Uninstall the old plugin: `/plugin uninstall windows-app-manager@windows-app-manager-marketplace`
   (from your shell: `claude plugin uninstall windows-app-manager@windows-app-manager-marketplace`).
2. Remove the old marketplace: `/plugin marketplace remove windows-app-manager-marketplace` (from your shell:
   `claude plugin marketplace remove windows-app-manager-marketplace`). Removing a marketplace also uninstalls the
   plugins installed from it, so this step alone covers step 1 too.
3. Add the new marketplace from the renamed repository: `/plugin marketplace add mortenbrudvik/Helmsman`. It is called
   `helmsman-marketplace`.
4. Install the plugin: `/plugin install helmsman@helmsman-marketplace`, then restart Claude Code.

**2. Change what names the old plugin or server.**

- **Tool names.** Claude Code names a plugin's MCP tools `mcp__plugin_<plugin>_<server>__<tool>`, and both the plugin
  and the server key changed, so `mcp__plugin_windows-app-manager_windows-app-manager__find_windows` is now
  `mcp__plugin_helmsman_helmsman__find_windows`. Update permission rules (`permissions.allow`,
  `permissions.deny`), hook matchers, subagent `tools` lists and anything else you saved that names a
  `mcp__plugin_windows-app-manager_windows-app-manager__...` tool.
- **Prompts.** The four prompts' slash commands (`/mcp__<server>__automate_app` and the others) change with the server
  name the same way.
- **Skill.** The plugin skill is now `using-helmsman` (shown as `/helmsman:using-helmsman`),
  not `using-windows-app-manager`.
- **Server name.** The server now reports its name (`serverInfo.name` in the MCP handshake, `server.name` in
  `get_server_info`) as `helmsman` instead of `windows-app-manager`. Update clients or scripts that match on it.
- **Hand-written MCP config** (Option 2). Point `command` at `helmsman.exe`: 3.x shipped `WindowsAppManagerMcp.exe`,
  and a build from main after 3.2.0 was `win-desktop-mcp.exe`. You may rename your server key to `"helmsman"`; if you
  do, its tools change from `mcp__<old key>__<tool>` to `mcp__helmsman__<tool>`, and the same permission rules need
  updating.

**3. Rename your settings.**

- The environment variables are now named `HELMSMAN_*`: `WAM_DENY_PROCESSES` is now `HELMSMAN_DENY_PROCESSES`, and
  so on for all of them (see [Configuration](#configuration)). Rename them when it suits you.
- Until you do, a `WAM_*` variable is still read when its `HELMSMAN_*` name is not set or is empty, so a deny list or
  read-only mode you set under the old name keeps applying, also when your MCP client passes the new name empty. Once
  the `HELMSMAN_*` name holds a value, it wins and the `WAM_*` one is ignored.
- While an old name holds a value, `get_server_info`'s `warnings` and the server's log at start (stderr) name it, never
  its value: as read in place of its new name, or as ignored because its new name holds a value too.
- Results that say where a setting came from (the `source` fields) and messages that tell you which variable to set
  name the `HELMSMAN_*` variable, also when the value came from the `WAM_*` one.
- The resources are now `helmsman://monitors`, `helmsman://windows` and `helmsman://layouts/{name}`. A `wam://` URI is
  no longer served: change what still reads one.

**4. What is carried over, and what is not.**

- **Layout presets** are copied, never moved or overwritten, into `%LOCALAPPDATA%\Helmsman\layouts` the first time
  Helmsman uses that folder (when several old folders hold a preset of the same name, the most recently written file):
  - From a build from main: when `%LOCALAPPDATA%\win-desktop-mcp\layouts` has been used (it holds an `.initialized`
    file), only its presets: it already holds what that build copied from 3.x, so what you deleted there stays
    deleted, and no samples are added. A preset changed or added in `%LOCALAPPDATA%\WindowsAppManagerMcp\layouts` after
    that build's first run is not copied (that build's copy is used); the file stays there, and you can copy it into
    the new folder by hand.
  - From 3.x: otherwise, when `%LOCALAPPDATA%\WindowsAppManagerMcp\layouts` has been used (it holds an `.initialized`
    file), its presets but not those in the `layouts` folder of an older plugin version: it already holds what 3.x
    copied from them, so here too what you deleted stays deleted, and no samples are added.
  - When neither folder has been used: the presets in both, and, when Helmsman runs as the Claude Code plugin, those in
    the `layouts` folder of an older plugin version; and the sample presets.
  - If your presets are only in an older plugin version's `layouts` folder (versions 1.11 and older kept them next to
    the exe, with no `%LOCALAPPDATA%` folder): they are copied only when Helmsman first uses its layouts folder, which a
    layout tool does (as do reading a `helmsman://layouts/{name}` resource, completing a layout name and the workspace
    tools), and Claude Code deletes an uninstalled plugin version's folder 14 days after you uninstall it, so run
    `list_layouts` soon after installing Helmsman.
  - With `HELMSMAN_LAYOUTS_PATH` (or still `WAM_LAYOUTS_PATH`) set, that folder is used as before.
- **Not carried over.** Helmsman starts these afresh in its own folders, and leaves the old ones where they are (in
  `%LOCALAPPDATA%\WindowsAppManagerMcp` and `%TEMP%\WindowsAppManagerMcp` for 3.x, in `%LOCALAPPDATA%\win-desktop-mcp`
  and `%TEMP%\win-desktop-mcp` for a build from main):
  - The audit log: Helmsman writes to `%LOCALAPPDATA%\Helmsman\audit` (`HELMSMAN_AUDIT_PATH` overrides it). The old
    files stay in the old `audit` folder.
  - Named debug-browser profiles: a `launch_browser_with_debug` `profile` made before 4.0.0 stays in the old
    `browser-profiles\<name>`. Helmsman keeps named profiles in `%LOCALAPPDATA%\Helmsman\browser-profiles`, so the same
    name starts a new, empty profile (sign in again), and `close_debug_browser` no longer counts a browser running on
    an old profile as one of the server's own.
  - Temporary folders: captures written to a file without `outputPath` go to `%TEMP%\Helmsman\captures`, and
    temporary debug-browser profiles to `%TEMP%\Helmsman\browser-debug`. Helmsman does not clean up the old `%TEMP%`
    folder: delete it by hand once no old server runs. From 4.1.0 on, Helmsman deletes its own capture
    files in `%TEMP%\Helmsman\captures` once they are 24 hours old (see [Screenshot](docs/TOOLS.md#screenshot)); pass
    `outputPath` to keep a capture.

**5. Do not run old and new servers side by side.** The pause hotkey's registration and the pause the servers share
have new names, so an old server still running beside Helmsman (for example a client whose MCP config still starts
`WindowsAppManagerMcp.exe` or `win-desktop-mcp.exe`) is neither paused nor resumed by the other's hotkey or confirmed
`resume_input`; the one that finds the chord taken reports `hotkey.state` `Failed` in `get_control_status`. Upgrade or
remove every setup that still starts an old exe.

**Unchanged:** the tool names after the prefix, and their arguments. Some calls that 3.2.0 carried out are refused now
(see above), and messages name Helmsman and the `HELMSMAN_*` settings.

### Option 2: Claude Desktop (Manual)

Get `helmsman.exe` from a release (Option 4) or build it (Option 3), then add it to your
`claude_desktop_config.json` (located at `%APPDATA%\Claude\`):

```json
{
  "mcpServers": {
    "helmsman": {
      "command": "C:\\path\\to\\helmsman.exe"
    }
  }
}
```

Then restart Claude Desktop.

To add the exe to Claude Code yourself instead of the plugin, register it in one line. `HELMSMAN_TOOLSETS=lean` serves the
[lean preset](docs/TOOLS.md#the-lean-preset), the small tool list for fast agents; leave `--env` out for the default tools:

```bash
claude mcp add --env HELMSMAN_TOOLSETS=lean --transport stdio helmsman -- C:\path\to\helmsman.exe
```

### Option 3: Build from Source

```bash
git clone https://github.com/mortenbrudvik/Helmsman.git
cd Helmsman
dotnet publish src/Helmsman.Server -c Release -o ./publish
```

This produces `publish/helmsman.exe`, a framework-dependent single-file exe of about 8 MB that needs the
.NET 10 Desktop Runtime. It carries its own projection of only the Windows OCR types (about 0.9 MB, generated at build
time by CsWinRT from Windows metadata that `dotnet restore` downloads), so neither building nor running it needs the
Windows SDK. To bundle the runtime instead, add `--self-contained`; the output is much larger
(about 140 MB) and includes native WPF DLLs that must stay next to the exe. Do not publish into `./bin`:
that folder holds the committed plugin exe (see [Building](#building)).

### Option 4: Download Release

Download `helmsman-vX.Y.Z-win-x64.zip` from the [Releases](https://github.com/mortenbrudvik/Helmsman/releases)
page, extract it, and point your MCP client at `helmsman.exe` (see Option 2). It is a
framework-dependent single-file exe and needs the .NET 10 Desktop Runtime. Releases are created by CI when a `v*` tag
is pushed; the first one is v1.12.0 (no release was published for earlier tags).

The release zip is built by CI from the tagged sources. It is not a copy of the plugin's committed
`bin/helmsman.exe`: both have the same version and sources, but they are separate builds,
so `serverInfo.version` shows a different commit SHA (`X.Y.Z+<tag commit>` for the release,
`X.Y.Z+<commit before the release commit>` for the plugin exe).

#### Verify a download

Releases from 4.1.0 on also carry `SHA256SUMS.txt`, with the SHA-256 of the zip and of each file in it
(`helmsman.exe`, `helmsman.pdb`); the same lines are at the top of the release notes. Download it next to the zip,
and run this in PowerShell in that folder, or in the folder you extracted the zip to after copying the file there:

```powershell
$found = 0
Get-Content .\SHA256SUMS.txt | ForEach-Object {
    $hash, $name = $_ -split '  ', 2
    if (Test-Path -LiteralPath $name) {
        $found++
        $actual = (Get-FileHash -LiteralPath $name -Algorithm SHA256 -ErrorAction SilentlyContinue).Hash
        $result = if (-not $actual) { 'COULD NOT READ' } elseif ($actual -eq $hash) { 'OK' } else { 'MISMATCH' }
        "${name}: $result"
    }
}
if ($found -eq 0) { 'None of the files SHA256SUMS.txt lists is in this folder.' }
```

`COULD NOT READ` means the file could not be hashed (for example another program has it open), not that it differs.
For one file, compare `(Get-FileHash .\helmsman.exe -Algorithm SHA256).Hash` with its line (letter case does not
matter). With `sha256sum` (Git Bash, WSL, Linux): `sha256sum -c --ignore-missing SHA256SUMS.txt`. GitHub also shows
each release asset's SHA-256 digest next to it on the release page, and in
`gh release view vX.Y.Z --repo mortenbrudvik/Helmsman --json assets`, for every release, 4.0.0 included.

The zip and its `helmsman.exe` also have a build provenance attestation, which the
[GitHub CLI](https://cli.github.com/) checks. It must be signed in (`gh auth login`), since it fetches the attestation
from GitHub:

```powershell
gh attestation verify .\helmsman-vX.Y.Z-win-x64.zip --repo mortenbrudvik/Helmsman --signer-workflow mortenbrudvik/Helmsman/.github/workflows/build.yml
gh attestation verify .\helmsman.exe --repo mortenbrudvik/Helmsman --signer-workflow mortenbrudvik/Helmsman/.github/workflows/build.yml
```

Add `--source-ref refs/tags/vX.Y.Z` to also require that the run was for that release's tag; without it, a run of
the same workflow for another tag or branch passes too.

What these show, and what they do not:

- **Checksums** show that a file is the one the release lists, not corrupted or swapped on the way. They are only as
  trustworthy as the place you read them from: the checksums and the zip come from the same release, so whoever could
  replace one could replace the other. A checksum is not a signature.
- **The attestation**, checked with the commands above, shows that a run of this repository's
  `.github/workflows/build.yml` (with `--source-ref`, a run for that tag) attested the file's SHA-256, signed through
  Sigstore with a certificate GitHub issued to that run. Replacing a release asset does not produce one. It says
  nothing about what the code built does, and someone who can change that workflow in the repository can attest other
  files with it.
- **The exe is not code-signed.** Windows SmartScreen may warn when you first run it, and its file properties name no
  verified publisher.
- **The plugin's `bin/helmsman.exe`** is a different build from the release's, made on the maintainer's computer and
  committed (see [Versioning and the plugin binary](#versioning-and-the-plugin-binary)). It has no line in
  `SHA256SUMS.txt` and no attestation, so checking it with the commands above fails; that is expected. CI checks the
  version and commit SHA the exe reports, and that no build input changed since that commit, and compares the tools it
  serves with the sources'. That catches a stale or mislabeled exe, not one built from other code under the same
  label: it is not a reproducible build.

<!-- tools:begin tool-table (generated from tools/list: run the tests with UPDATE_SNAPSHOTS=1, see TESTING.md) -->
## Available Tools (78)

| Category | Tools |
|----------|-------|
| Window Discovery | `find_windows`, `get_foreground_window`, `get_owned_windows`, `get_window_info`, `wait_for_window`, `get_window_events` |
| Window Control | `set_window_bounds`, `set_window_state`, `focus_window`, `close_window`, `snap_window`, `move_window_to_monitor`, `set_window_zorder` |
| Batch Operations | `set_windows_bounds_batch`, `snap_windows_batch`, `set_windows_state_batch`, `close_windows_batch`, `launch_applications_batch` |
| Monitor Info | `get_monitors` |
| Screenshot | `take_screenshot`, `capture_region`, `capture_window`, `capture_with_elements`, `read_screen_text`, `find_text_on_screen`, `wait_for_visual` |
| UI Automation | `get_desktop_state`, `get_ui_elements`, `find_ui_elements`, `element_action`, `respond_to_dialog`, `file_dialog`, `get_focused_element`, `get_element_at_point`, `get_active_popups`, `read_element_text`, `read_table`, `wait_for_element` |
| Browser Reading | `get_browser_url`, `get_browser_content`, `launch_browser_with_debug`, `close_debug_browser` |
| Browser Tabs and Navigation | `list_tabs`, `activate_tab`, `browser_navigate`, `wait_for_browser` |
| Browser Page (DOM Bridge) | `browser_element_rect`, `browser_click`, `browser_type`, `browser_handle_dialog`, `browser_screenshot`, `browser_evaluate` |
| Input Simulation | `mouse_click`, `drag`, `mouse_move`, `scroll`, `type_text`, `send_keys`, `press_keys` |
| Input Control | `get_control_status`, `resume_input`, `release_all_input` |
| Step Sequences | `run_steps` |
| App Launch | `launch_application`, `list_installed_apps`, `list_processes`, `kill_process`, `close_application` |
| Clipboard | `get_clipboard`, `set_clipboard` |
| Layout Presets | `list_layouts`, `get_layout`, `save_layout`, `apply_layout`, `save_workspace`, `restore_workspace`, `delete_layout` |
| Server Info | `get_server_info` |
<!-- tools:end tool-table -->

The table lists every tool. `set_windows_bounds_batch`, `snap_windows_batch` and `set_windows_state_batch` are in the
opt-in `windows-batch` toolset since 2.2.0 (roadmap M6.1). **3.0.0 removed** the nine tools that 2.2.0 replaced: use
`mouse_click` instead of `click`, `right_click` and `double_click`, `set_window_bounds` instead of `move_window` and
`resize_window`, `find_windows` instead of `get_all_windows`, `get_monitors` instead of `get_primary_monitor` and
`list_screens`, and `get_browser_url` with `window: {"foreground": true}` instead of `get_active_browser_url`. A call to
one fails with `ToolRemoved`, naming its replacement; see [Removed and moved tools](docs/TOOLS.md#removed-and-moved-tools).
`read_screen_text` and `find_text_on_screen` (roadmap M6.3) are new in the opt-in `ocr` toolset: `HELMSMAN_TOOLSETS=+ocr`.

See [docs/TOOLS.md](docs/TOOLS.md) for complete documentation with examples.

## Configuration

The server reads these environment variables when it starts (for example in the `env` block of the MCP
server configuration). No tool argument can change them. The table applies to `helmsman.exe`; an app that
[embeds the engine](#embedding-the-engine) reads them only when it sets `ReadEnvironment = true`, and the three
toolset variables not even then (it passes a `ToolsetSelection` to `AddHelmsmanTools`).

A variable set under its name from before release 4.0.0, `WAM_` and the same suffix (such as `WAM_DENY_PROCESSES`), is
still read when its `HELMSMAN_` name is not set or is empty (white space only counts as empty); when both hold a value,
the `HELMSMAN_` one wins.
`get_server_info` and the log at start warn about every old name that holds a value, so rename them when you can.

| Variable | Default | Purpose |
|----------|---------|---------|
| `HELMSMAN_PAUSE_HOTKEY` | `Ctrl+Alt+Shift+Pause` | The [pause hotkey](docs/TOOLS.md#pause-hotkey) chord, such as `Ctrl+Alt+F12`; `none` turns it off |
| `HELMSMAN_TAKEOVER_DETECTION` | `off` | [Takeover detection](docs/TOOLS.md#takeover-detection): `stop` stops type_text, drag and run_steps (`UserInterrupted`) when you use the keyboard or mouse while they run; `warn` only adds a warning to their result. When detection does not work, they still run, and the result of each one it did not watch says that your input was not watched; a later call tries again (a detection thread that stopped is started again at most 3 times), and `get_control_status` shows its state |
| `HELMSMAN_DENY_PROCESSES` | common password managers, the Windows credential prompts (`CredentialUIBroker`, `CredDialogHost`), the elevation prompt (`consent`), the SmartScreen prompt (`CHXSmartScreen`, `smartscreen`) Windows Security (`SecHealthUI`, `SecurityHealthHost`) and the Entra ID and Microsoft account sign-in windows (`Microsoft.AAD.BrokerPlugin`, `WWAHost`); with it, also the "Open File - Security Warning" prompt in any process, recognized by its structure | Apps the agent may not act on or read: no input, element actions, dialog answers, window changes, closing, killing, window captures or UI Automation reads (`TargetDeniedByPolicy`). UI Automation reads and element actions also cover such an app's content shown inside another app's window, such as an embedded WebView2; input to that window and captures of it do not. Not covered: the browser reading tools' CDP reads with `cdpPort`, take_screenshot and capture_region. A value replaces the default list; `default` puts it back in, `none` alone turns it off. See [Target policy](docs/TOOLS.md#target-policy) |
| `HELMSMAN_ALLOW_PROCESSES` | not set | When set, the only apps the agent may act on; the deny list still wins. An app that shows another process's content inside its windows needs that process listed too for the UI Automation reads and element actions on that content, such as a WebView2 (`msedgewebview2`) or a preview handler (`prevhost`) |
| `HELMSMAN_DESTRUCTIVE_CHORDS` | `%{F4} ^w ^q ^{F4} ^+{ESC} #l` | `send_keys` chords that need `windowHandle` (`DestructiveChordNeedsTarget`) |
| `HELMSMAN_LAYOUTS_PATH` | `%LOCALAPPDATA%\Helmsman\layouts` | Folder of the [layout presets](docs/TOOLS.md#layout-presets) |
| `HELMSMAN_AUDIT_PATH` | `%LOCALAPPDATA%\Helmsman\audit` | Folder of the [audit log](docs/TOOLS.md#audit-log): one JSON line per input, element action, dialog answer, file dialog, close, kill, launch, layout-write (apply, save, delete), browser tab activation or navigation call (the URL as its scheme and host only), browser page click, typing, dialog answer, script or capture (a script, a text or a selector as its length only, never a script's value) and per clipboard read or write, one file per day, kept 7 days |
| `HELMSMAN_TOOLSETS` | the default toolsets (all but `browser-actions`, `browser-script`, `visual`, `windows-batch`, `ocr` and `workspaces`) | The [toolsets](docs/TOOLS.md#toolsets) to serve, such as `windows,monitors,layouts`; `all` (every toolset), `default`, `+name` and `-name` (`-browser`) also work. `lean` is a preset: a base like `default` that serves [20 single tools](docs/TOOLS.md#the-lean-preset) in about 44% of the default's tokens; `lean,+browser` adds a whole toolset. The `server` toolset is always served. A moved tool (the window batches) is served only while the toolset it came from is on too. A name that is not a toolset never serves more than you asked for: an unknown `-name`, or unknown plain names with no valid one, serve only the `server` toolset (an unknown `+name` is just ignored) |
| `HELMSMAN_EXCLUDE_TOOLS` | not set | Tools to leave out by name, such as `kill_process`, or every tool of a toolset by the toolset's name (`process`, which also leaves out the tools that moved out of it). Naming a tool that is not served anyway, or one 3.0.0 removed (`click`), is no error. `get_server_info` is always served. A name that is neither a tool nor a toolset serves only the `server` toolset, so a typo never leaves on a tool you meant to turn off |
| `HELMSMAN_READ_ONLY` | not set | `1` serves only the tools annotated read-only (an observer profile: no input, element actions, dialog answers, window changes, captures, layout writes, clipboard writes or process control) |
| `HELMSMAN_ALLOWED_PROTOCOLS` | not set | More URI schemes `launch_application` may open, such as `vscode,ms-teams,spotify` (built in: `http`, `https`, `mailto`, `tel`, `ms-settings` and `shell:AppsFolder\<AppUserModelID>`). Listing a scheme trusts its app with whatever the agent puts in the URI. `javascript`, `vbscript`, `data`, `mshta`, the shells, `shell:`, `ms-appinstaller`, `ms-officecmd` and the help schemes stay blocked. See [launch_application](docs/TOOLS.md#launch_application) |
| `HELMSMAN_ALLOW_USER_CLIPBOARD` | not set (off) | `1` lets `get_clipboard` return what you copied, without asking you each time. Off, it returns only what the agent copied or set, and asks you (when the client can) before reading your clipboard; content password managers mark as private is never returned. See [Clipboard](docs/TOOLS.md#clipboard) |
| `HELMSMAN_UIA_ENGINE` | `uia3` | The UI Automation engine of the element tools: `uia3`, the COM client with per-call timeouts, or `uia2`, the managed client of earlier versions (1.14.0 and before), as a fallback if an app reads wrongly with `uia3`. Any other value keeps `uia3`, with a warning in `get_server_info`. See [UI Automation](docs/TOOLS.md#ui-automation) |
| `HELMSMAN_UIA_PROVIDER_CONTAINS` | not set (off) | `1` lets the UIA3 provider narrow a `find_ui_elements` search with `nameMatch: "contains"` (Windows 10 1809 and later); the server still tests every name. Off until Windows' substring search is checked on a real desktop (see [Testing](TESTING.md)); anything but `1` leaves it off. See [find_ui_elements](docs/TOOLS.md#find_ui_elements) |

The server logs the deny list, the allow list, the chords, the toolsets, the clipboard setting and the URI schemes in
force to stderr when it starts, with a warning for every entry it ignored; `get_server_info` reports them too. The test opt-ins `HELMSMAN_ALLOW_DESKTOP_TESTS` and
`HELMSMAN_ALLOW_DESKTOP_NOINPUT_TESTS` are described under [Testing](#testing).

## Usage Examples

Once configured, you can ask Claude to:

### Window Management
- "List all open windows"
- "Find all Chrome windows"
- "Snap VS Code to the left half of the screen"
- "Move Terminal to the second monitor"
- "Maximize the Notepad window"
- "Close all Notepad windows"

### Application Launch
- "Open Notepad"
- "Launch Chrome and go to github.com"
- "Open VS Code in C:\Projects\MyApp"
- "Open Calculator on the right half of monitor 2"

### Controls, Menus and Dialogs
- "What is on my screen?"
- "Press Save in the Settings window" / "Tick 'Remember me'"
- "Choose File > Save As in Paint and save the picture as C:\Pictures\chart.png"
- "Close Notepad, and tell me what its 'Save changes?' prompt asks"
- "Wait until the installer's Next button is enabled, then press it"
- "Read the e-mail in the reading pane" / "List the processes Task Manager shows"
- "Find report.txt in the Explorer window and select it"

### Layout Management
- "Save my current window arrangement as 'work-setup'"
- "Show my saved layouts"
- "Apply my 'coding' layout"
- "Restore my dual-monitor layout and launch any missing apps"

### Multi-Monitor
- "Show all connected monitors"
- "Move Chrome to monitor 2 and maximize it"
- "Snap Terminal to the right third of the primary monitor"

### Screenshots & UI Automation
- "Take a screenshot of the primary monitor"
- "Capture the VS Code window"
- "Take a screenshot of monitor 0"
- "Capture a 800x600 region at position 100, 200"
- "Capture the Notepad window with numbered marks on its controls"
- "Get all buttons and text inputs from the Settings window"
- "Which control has keyboard focus?" / "What is at position 640, 480?"

### Click & Keyboard Automation
- "Click at position 500, 300"
- "Right-click at 600, 400"
- "Double-click the file at position 200, 150"
- "Ctrl+click the second file in the Explorer window"
- "Drag the report from Explorer into the Outlook message"
- "Move the mouse to 800, 600"
- "Type 'Hello World' into the text field"
- "Press Ctrl+C to copy"
- "Press Ctrl+Shift+T to reopen the closed tab"
- "Press Enter to confirm"
- "Scroll the Settings list down until Bluetooth is visible"
- "Copy the error lines in the terminal and read them"

> **Input is guarded.** Every input tool takes an optional `windowHandle`: keys are sent only after the server has brought that window to the front and only while it (or its dialog) is in front, and clicks only when the point is on that window or a popup of it. Without `windowHandle`, input goes to the foreground window or the window at the point, but never to the agent's own terminal, editor or chat app (`TargetIsAgentHost`), to windows of apps running as administrator (`TargetElevated`) or to apps the user denies through `HELMSMAN_DENY_PROCESSES` (`TargetDeniedByPolicy`, password managers by default). Chords that close, quit or lock, such as Alt+F4, need `windowHandle`, and a chord that switches windows, such as Alt+Tab, must be the last key of a `send_keys` call. A paste (Ctrl+V, Shift+Insert, a right or middle click in a terminal) is sent only when the clipboard holds what the agent put there or copied, or what you let it read (`PasteNotAllowed`). A click is pressed exactly at the point the guard checked. Every result reports `receivingWindow` and `foregroundAfter`. Close windows with `close_window`, never with Alt+F4. See [Input guard](docs/TOOLS.md#input-guard) and the safety rules in [SKILL.md](skills/using-helmsman/SKILL.md).

> **Pause hotkey.** Press **Ctrl+Alt+Shift+Pause** at any time to pause the input of every Helmsman server on your desktop (each MCP client session runs its own server, and they share the pause): running input stops, keys the servers hold are released, and every input tool, element action and dialog answer and every tool that changes windows or starts or stops processes returns `PausedByUser` until you press it again (or confirm an agent's `resume_input` request, which resumes them all). A second press within 2 seconds of the pause is ignored. The agent cannot resume itself, and no input tool sends the hotkey's keys (`PauseChordNotAllowed`). A server that cannot read the pause the servers share pauses itself (`get_control_status` says so, `pausedBy` `shared_pause_unreadable`) until you resume it: confirm the agent's `resume_input`. The hotkey resumes it only at the second press (the first keeps the pause, as your own). While a server cannot read the shared pause, another server's hotkey neither resumes nor pauses it, even when you paused it yourself: confirm `resume_input` there. Once it can read it again, the hotkey works there as above, and a pause you made meanwhile is your own, so one press resumes it. Set another chord with the `HELMSMAN_PAUSE_HOTKEY` environment variable (for example `Ctrl+Alt+F12`, or `none` to turn it off). See [Pause hotkey](docs/TOOLS.md#pause-hotkey).

### Browser Reading
- "What page is open in Chrome?"
- "Read the text of the page open in Edge"
- "Launch Chrome with a debug port and read the full text of this JavaScript-heavy page"
- "In the debug browser, open the docs page and wait until the search box is there" (`browser_navigate` needs `HELMSMAN_TOOLSETS=+browser-actions`)
- "In the debug browser behind my editor, type my query into the search box and click Search, without bringing it to the front" (`browser_type` and `browser_click`, `browser-actions`)

### Batch Operations
- "Launch Notepad and Calculator, then snap them side by side"
- "Minimize all browser windows"
- "Position these three windows in a row"

## Snap Positions

The `snap_window` tool supports 14 predefined positions:

| Position | Description |
|----------|-------------|
| `left_half` / `right_half` | Left/Right 50% |
| `top_half` / `bottom_half` | Top/Bottom 50% |
| `top_left_quarter` | Top-left 25% |
| `top_right_quarter` | Top-right 25% |
| `bottom_left_quarter` | Bottom-left 25% |
| `bottom_right_quarter` | Bottom-right 25% |
| `left_third` / `center_third` / `right_third` | Thirds |
| `left_two_thirds` / `right_two_thirds` | Two-thirds |
| `fullscreen` | Full screen |

## Example Layout Presets

The `config/layouts/` folder contains example presets. They are built into the server and added to your layouts folder the first time a layout tool runs:

- `work-setup.json` - Typical development workspace
- `dual-monitor.json` - Multi-monitor configuration
- `focus-mode.json` - Single centered window

Presets are stored in `%LOCALAPPDATA%\Helmsman\layouts`, outside the plugin folder, so they survive plugin updates. To use another folder, set the `HELMSMAN_LAYOUTS_PATH` environment variable to an absolute path. On first run, presets saved by older versions (in a `layouts` folder next to the executable, or next to an older plugin version's when Helmsman runs as the Claude Code plugin, or in `%LOCALAPPDATA%\win-desktop-mcp\layouts` or `%LOCALAPPDATA%\WindowsAppManagerMcp\layouts`) are copied there and the originals are left in place; the newer of those two folders that has had its own first run (it holds an `.initialized` file) stands for the versions before it: presets are copied from it and not from theirs, and no samples are added, so what you deleted there stays deleted. Existing presets are never overwritten, and a sample you delete is not added back. A file in the folder that is not a valid preset is listed by `list_layouts` with its error (`InvalidPresetFile`) and cannot be applied; fix or delete it there, since the layout tools never change it (`delete_layout` of its name deletes a valid preset of the same name, not that file).

## Embedding the engine

The tools, services and guards also ship as the NuGet package `Helmsman.Engine`, so another .NET app can host them in its own process:

```csharp
services.AddHelmsmanEngine(new HelmsmanEngineOptions(auditFolder)
{
    SettingsSource = "MyApp settings",
    TakeoverDetection = TakeoverMode.Warn,
    PauseHotkey = PauseHotkeyOptions.ForChord("Ctrl+Alt+F12", "MyApp settings"),
    DeniedProcesses = () => [.. TargetPolicySettings.DefaultDeniedProcesses, .. settings.BlockedApps],
});
services.AddMcpServer().AddHelmsmanTools(ToolsetSelection.Only(["get_server_info", "find_windows", "focus_window"]));
```

An embedded engine reads no `HELMSMAN_*` or `WAM_*` environment variable unless `ReadEnvironment = true`, so the variables a user set for `helmsman.exe` do not change your app, its safety settings included. Every setting of the [Configuration](#configuration) table but the toolsets is an option of `HelmsmanEngineOptions`: `AuditFolder` (required), `LayoutsFolder`, `TakeoverDetection`, `PauseHotkey` (`PauseHotkeyOptions.ForChord` or `Off`), `DestructiveChords`, `AllowUserClipboard`, `AllowedProtocols`, `UiaEngine`, `UiaProviderContains`, `DeniedProcesses` and `AllowedProcesses`. An option left unset is the built-in default (with `ReadEnvironment`, the variable's value); an option you set always wins over the variable. `DeniedProcesses` is a function the engine calls at every target policy check, so a change your app makes applies from the next check (a wait already running, such as a visual-change wait of up to a minute, keeps the list it started with). It is called several times per check and from several threads at once, so keep it cheap and thread-safe: return a list your app replaces, not one it changes in place. Its list is taken as given (an empty list is no deny list; add `TargetPolicySettings.DefaultDeniedProcesses` to keep the defaults). `SettingsSource` is what `get_server_info` and `get_control_status` report as the source of your settings (the pause hotkey reports the source you give `ForChord` or `Off`), and what a refusal by your deny list names. An invalid value (a chord that is not one chord, a blocked URI scheme, a blank name in `AllowedProcesses`, a `SettingsSource` that is `default` or a `HELMSMAN_`/`WAM_` variable's name) makes `AddHelmsmanEngine` throw `ArgumentException`. `DeniedProcesses` is not called there: if it throws, or returns null or a list with a blank name, that is found at a check, the last good list stays in force (before the first one, the default deny list, with your allow list) and a warning is logged. The toolsets are the argument of `AddHelmsmanTools`, and `ReadEnvironment` does not cover their variables: `ToolsetSelection.For` chooses toolsets as the variables do (`ToolsetSelection.For([Toolsets.LeanPreset])` serves the lean preset, and `For(["lean", "browser"])` adds a whole toolset to it), and `ToolsetSelection.Only` serves exactly the Helmsman tools it names, no other (not even `get_server_info` unless named, nor a tool a later release adds). Your app's own tools on the same MCP server (`WithTools<MyAppTools>()`) stay served with either.

Upgrading from 4.3.0: since 4.4.0, an embedded engine no longer reads the environment (`helmsman.exe` still does, as before). If your app relied on a variable, set the option instead, or set `ReadEnvironment = true`. Registering your own `ITargetPolicy` or `TakeoverOptions` after `AddHelmsmanEngine` still works (a registration added afterwards wins), but `DeniedProcesses`, `AllowedProcesses` and `TakeoverDetection` now do the same, and passing a fake environment to `ToolsetSelection.FromEnvironment` can give way to `ToolsetSelection.For` or `Only`.

An embedded engine treats only its own process as the host (the host guard protects your app's windows, also those another app's window owns, not the terminal of an agent), and honours the shared pause hotkey (Ctrl+Alt+Shift+Pause unless `PauseHotkey` says otherwise) like every Helmsman engine. `AddHelmsmanTools` stays public, so the app can serve the tools on its own in-process MCP server. Three conditions apply:

- **Run the engine's hosted services.** The pause hotkey, sharing the pause with the other Helmsman engines on the desktop, and releasing held input on exit start in the engine's hosted services, not when the container is built. Register the engine on a Generic Host and start it (`Host.CreateApplicationBuilder()`, then `StartAsync` or `RunAsync`), or start every registered `IHostedService` yourself. With only `BuildServiceProvider()`, none of them is on and nothing logs it.
- **Run direct service calls through `IEngineCalls` for the audit log.** Tool calls made through an MCP server built with `AddHelmsmanTools` (an in-process server counts) are audited in `auditFolder` and gated by its call filters. A service your app calls directly is audited, and run inside the input gate when you ask, only through `IEngineCalls.RunAsync`; a bare direct call is neither (input itself still goes through the input session and its gate):

  ```csharp
  var calls = provider.GetRequiredService<IEngineCalls>();
  var foreground = provider.GetRequiredService<IForegroundService>();
  var focused = await calls.RunAsync("focus_window", new { windowHandle = window },
      _ => Task.FromResult(foreground.EnsureForeground(window)), cancellationToken, holdInputGate: true);

  // An operation of your own whose result says nothing by itself: the outcome function says how it ended
  var written = await calls.RunAsync("myapp_export", new { count = rows.Count },
      token => exporter.ExportAsync(rows, token), cancellationToken,
      outcome: n => new EngineCallOutcome(n == rows.Count, n == rows.Count ? null : "PartialExport"));
  ```

  Name the operation after the tool whose service you call (`element_action`, `type_text`, `press_keys`, `mouse_click`, `focus_window`, `launch_application`), so the line reads as that tool's; the line has `"via": "direct"`. Pass `holdInputGate: true` for a call that changes which window is in front or starts a program through a service that does not take the gate itself (`IForegroundService`, `IApplicationLauncher`, the window services); while input is paused, or the gate is busy, it throws `ToolErrorException` (`PausedByUser`, `InputBusy`) and does nothing. A nested `RunAsync` passes the gate its caller holds and still checks the pause, but code that holds the gate another way, such as your own MCP tool (the gate filter runs it inside the gate), waits for itself and gets `InputBusy`: pass `holdInputGate: false` there. Pass a small anonymous object or dictionary as the arguments: it is serialized whole before the call, and only its top-level values are recorded, default-deny, since there is no declared schema. A number or `true`/`false` is kept only under a name in `EngineCalls.StructuralArguments` (handles, ids, coordinates, sizes, counts, times in milliseconds, the tools' flags) and is otherwise recorded as its length, so a PIN or an amount is never written; a string is kept only under a name the log keeps (`processName`, `name`, `executable` and the other fixed values), so pass text under `text` or `value`, or only its length. Without `outcome`, the result's `Success` and `ErrorCode` say how the call ended; a result without `Success` (`FocusOutcome`) failed when its `ErrorCode` is set (not null, empty or `None`). An outcome that cannot be read (the function or a property throws) leaves the call `ok`, with a warning. An `OperationCanceledException` while your token is not cancelled (a service's own timeout) is recorded as `UnhandledException`, as a tool's is. The call and the outcome function run on your context (a UI thread's `SynchronizationContext`), also after a wait for the gate. The refusal of undeclared arguments and the error results stay MCP-only: a direct call's result and exceptions reach your app unchanged.
- **Declare PerMonitorV2.** Coordinates are physical pixels only when the process is per-monitor v2 DPI aware: `helmsman.exe` declares it in its app manifest, and an embedding app must declare `PerMonitorV2` in its own manifest too, or coordinates are scaled on monitors above 100%.

`scripts/Pack-Engine.ps1` packs the package into a local feed and `scripts/Test-EnginePackage.ps1` smoke-tests a consumer against it. The Build workflow runs both on every push and pull request to `main` and for every `v*` tag (job `engine-package`; a tag is released only when it passes), and keeps the packed `.nupkg` for 7 days as the run's artifact `helmsman-engine`.

## Building

```bash
# Build
dotnet build

# Run tests
dotnet test

# Publish the exe (framework-dependent single file, needs the .NET 10 Desktop Runtime)
dotnet publish src/Helmsman.Server -c Release -o ./publish
```

### Versioning and the plugin binary

- The version is defined once, as `<Version>` in `Directory.Build.props`. Change it with
  `./scripts/Set-Version.ps1 -Version X.Y.Z`, which also updates `.claude-plugin/plugin.json` and
  `.claude-plugin/marketplace.json` (tests fail if they drift). The server reports it, with the
  commit SHA, as `serverInfo.version` in the MCP handshake.
- The plugin runs the committed `bin/helmsman.exe`; it is the only binary in git.
  Refresh it only with `./scripts/Publish-Plugin.ps1` (the `/commit` release flow does this). The
  script refuses uncommitted changes to the build inputs and verifies the exe reports
  `<version>+<HEAD sha>`. The build inputs are `src/`, `config/` (the sample layout presets are
  embedded in the exe) and the MSBuild, NuGet and SDK files at the repository root; they are listed
  once, in `scripts/ReleaseCommon.ps1`. Ignored files count too, because MSBuild reads them (for
  example a `*.csproj.user`); only each project's `bin/` and `obj/` build output is left out.
  `-AllowDirty` builds anyway, but only into another folder (`-OutputDirectory`), never into `bin/`.
- `./scripts/Test-PluginBinary.ps1` checks that the committed exe has the current version and that
  no build input changed since the commit it was built from. The Build workflow runs it as an error
  on `v*` tags, so a release cannot ship a stale exe, and on pushes and pull requests that change
  `bin/helmsman.exe`, so a stale or hand-built exe fails when it is committed. On other
  pushes and pull requests it is only a warning. The tag's GitHub release gets
  `helmsman-vX.Y.Z-win-x64.zip`, which CI rebuilds from the tagged sources (a separate
  build from the committed exe, see [Option 4](#option-4-download-release)) and publishes with the
  GitHub CLI, together with `SHA256SUMS.txt` and a build provenance attestation (see
  [Verify a download](#verify-a-download)).
- `bin/` is gitignored, but `bin/helmsman.exe` is tracked, so staging it needs
  `git add -f -- bin/helmsman.exe`. The `/commit` command
  (`.claude/commands/commit.md`) does this.

## Testing

The project includes comprehensive tests:

```bash
# Run all tests (safe on your desktop: desktop tests are skipped by default)
dotnet test

# Run what CI runs: leave desktop tests out of the run entirely
dotnet test --filter "Category!=Desktop"

# Run with coverage
dotnet test --filter "Category!=Desktop" --collect:"XPlat Code Coverage"
```

- **About 6,700 tests**: about 6,450 unit, contract and integration tests and about 250 in the end-to-end project (about 200 tests of the harness itself and 55 gated desktop scenarios), about 90% line coverage of the engine library (`Helmsman.Engine`, as CI measures it)
- **Contract tests** call every tool over MCP through an in-process server, hold each typical result to a
  token budget, and compare the tools/list the server sends with a checked-in snapshot
  (`tests/Helmsman.Tests/Contract/tools.snapshot.json`). The tool tables in this README,
  docs/TOOLS.md and the plugin skill (skills/using-helmsman/tools.md) are generated from it. After a deliberate change to the tools, run the
  tests once with `UPDATE_SNAPSHOTS=1` to regenerate both, and review the diff
  (see [TESTING.md](TESTING.md#tool-surface-snapshot))
- By default a test run sends no keyboard or mouse input, launches or kills no
  processes, and does not move, focus or close your windows (some tests only read
  system state, such as the window, monitor and process lists)
- **Desktop tests** (`[DesktopFact]`/`[DesktopTheory]`, trait `Category=Desktop`) are for
  tests with real side effects, such as starting processes or sending input. They are skipped
  unless you opt in; CI runs them without the opt-in and fails unless every one is reported as
  skipped. A narrower tier, `[DesktopNoInputFact]` (also `Category=DesktopNoInput`), only starts
  the suite's own fixture app and reads or captures it; `HELMSMAN_ALLOW_DESKTOP_NOINPUT_TESTS=1` opts in
  to that tier alone.
- **End-to-end tests** (`tests/Helmsman.E2ETests`) drive the real server services
  against `tests/FixtureApp`, a small WPF app the suite owns, never against your own windows. They
  are desktop tests of both tiers; on GitHub they run only on demand (`.github/workflows/e2e.yml`).
  To opt in:

```powershell
# Only the no-input tier: start the fixture app, read and capture it
$env:HELMSMAN_ALLOW_DESKTOP_NOINPUT_TESTS = "1"
dotnet test --filter "Category=DesktopNoInput"
Remove-Item Env:HELMSMAN_ALLOW_DESKTOP_NOINPUT_TESTS

# Both tiers: also bring the fixture app to the front and type into it
$env:HELMSMAN_ALLOW_DESKTOP_TESTS = "1"
dotnet test --filter "Category=Desktop"
Remove-Item Env:HELMSMAN_ALLOW_DESKTOP_TESTS
```

See [TESTING.md](TESTING.md#desktop-tests) for details.

## Project Structure

```
Helmsman/
├── .claude/commands/    # /commit (release) and /update-plugin (local install) commands
├── .claude-plugin/      # Claude Code plugin configuration
│   ├── plugin.json      # Plugin metadata and MCP server config
│   └── marketplace.json # Marketplace distribution manifest
├── skills/              # Claude Code skills
│   └── using-helmsman/
│       ├── SKILL.md     # The core the skill loads: trigger patterns, safety rules, the loop, error codes
│       └── *.md         # Reference files SKILL.md names, read when a task needs them (browser, dialogs, errors, tools, ...)
├── bin/                 # Pre-built plugin executable (refreshed only by scripts/Publish-Plugin.ps1)
├── scripts/             # Release scripts: Set-Version, Publish-Plugin, Test-PluginBinary
├── Directory.Build.props # Product version (single source of truth)
├── src/Helmsman.Server/ # The server exe (helmsman.exe): Program.cs and the app manifest around the engine
├── src/Helmsman/        # The engine library (Helmsman.Engine): every tool, service and wrapper
│   ├── Infrastructure/  # MCP pipeline and setup: toolsets, handshake instructions, resources and prompts, input gate, argument checks, removed tools, run_steps, user confirmations, audit log, error reporting
│   ├── Models/          # Data models and DTOs
│   ├── Native/          # P/Invoke declarations and native wrappers
│   ├── Services/        # Business logic
│   └── Tools/           # MCP tool definitions
├── tests/               # Unit and integration tests, plus end-to-end tests against tests/FixtureApp
├── config/layouts/      # Example layout presets
└── docs/                # Documentation
```

## Security

To report a vulnerability, see [SECURITY.md](SECURITY.md), which also says what counts as one.

- **Launch Validation** - `launch_application` rejects path traversal, resolves bare program names in system folders, `PATH` and App Paths before the working directory can shadow them, and refuses arguments that `cmd.exe` would run as commands. The server does not run commands or scripts for the agent: a command interpreter, script host or system tool whose arguments run code, change the system or send data (`cmd`, PowerShell, Python, `shutdown`, `taskkill`, `reg`, `curl`, ...) given arguments, and a script, installer or shortcut file (`.bat`, `.ps1`, `.msi`, `.lnk`, `.reg`, `.msc`, ...), are refused, while a bare `cmd` still opens a console. The one exception is Windows' own management consoles: a `.msc` file directly in the Windows system folder (System32), such as `services.msc` or `devmgmt.msc`, opens when launched by its name or full path without arguments. A Chromium, Electron or VS Code switch that runs a command, loads code or opens the program to remote control (`--gpu-launcher`, `--remote-debugging-port`, `--inspect`, `--load-extension`, a `--user-data-dir` inside a browser's `User Data` folder) is refused too (`UnsafeChromiumSwitch`), for any program, also inside another argument or in quotes; for a DevTools port, use `launch_browser_with_debug`. It is a list of names, not a sandbox: a renamed copy of a listed program, a program missing from the list, a command typed into a console, or a switch that only weakens a browser (`--no-sandbox`) is not caught (see [Commands and scripts](docs/TOOLS.md#commands-and-scripts)). Nor is what a Windows console opened this way does through its own window: when MMC runs at the server's level, the agent can drive a console such as Task Scheduler to run commands; when it runs elevated, input and element actions to it are refused (`TargetElevated`)
- **Untrusted Content** - Web page text, window titles and UI element names come from other apps and websites and can contain prompt-injection text. The skill and [docs/TOOLS.md](docs/TOOLS.md#untrusted-content) tell agents to treat them as data, never as instructions
- **Input Guard** - Every keyboard and mouse batch is checked first. Input never reaches the agent's own terminal, editor or chat app (unless the call names it as `windowHandle` with `allowHostTarget`, and you confirm it when the server asks you through the client for that call, with the window and every character and key it would send, line breaks, tabs and keys marked and Enter stated; only text the question shows as itself, Enter, Tab, Backspace, navigation keys, Delete, Esc and Ctrl with A, C, D, J, M, U or Z go there, and of the mouse only a primary click, a pointer move or a wheel scroll without modifier keys (a key the question can only name, such as a menu or function key, a character it cannot show as itself, and an X1 or X2 click are refused), and input over 300 characters, a paste, a drag and a right or middle click are refused, and a client that cannot ask, a no, or no answer within 2 minutes sends nothing), windows of elevated or denied apps, a locked session or a UAC prompt. Win+R and Win+X (Run, the power-user menu) are never sent; other routes to a command line stay open to an agent (the Windows key and a typed program name in Start search, Task Manager's Run new task, File Explorer's address bar, a terminal that is already open), so the input guard is no sandbox. With `windowHandle`, keys go only to that window (or its dialog) and stop when another window comes to the front, and clicks go only to a point on that window. When the server cannot read its ancestor processes at start, it reads them again at most once a second, and until it can, every window of a program that started before the server counts as the host's (the desktop shell's excepted): such windows are refused and left out as the host's are, each refusal says why, and `get_server_info` warns. See [Input guard](docs/TOOLS.md#input-guard)
- **Target Policy** - The user denies apps to the agent with `HELMSMAN_DENY_PROCESSES` (by default password managers, the credential, elevation and SmartScreen prompts, Windows Security, and the "Open File - Security Warning" prompt in any process, such as File Explorer) or allows only some with `HELMSMAN_ALLOW_PROCESSES`. A denied app gets no input, element action or dialog answer, its windows are not changed, closed, killed or captured by capture_window, and its UI Automation elements are not read, even for a window the agent names (not covered: the browser reading tools' CDP reads with `cdpPort`, and take_screenshot and capture_region, which black nothing out); no tool argument overrides it. Inside an allowed window, an element of a denied app's process (an embedded WebView2, a preview, another app's child window) is refused by ref and left out of walks, searches and table cells, with a warning that names the process; a search still lets UI Automation test such elements against its criteria, and reports only how many of them matched and their process. Input, window captures and OCR go by the window's own app, so they still reach such content (see [Configuration](#configuration) and [Target policy](docs/TOOLS.md#target-policy))
- **Element Actions and Dialogs** - `element_action`, `respond_to_dialog` and `file_dialog` act through the same checks as input. A stale or ambiguous element ref is refused rather than resolved to a look-alike, and a ref the server moved to a re-created element is not acted on until find_ui_elements (or another read that lists elements) returns it again. A dialog button is pressed only in the dialog the agent named (only cancel goes to the dialog in front): by its own handle, or through the app window only in the modal dialog that disables it, and a read through the app window says to press by the dialog's handle. A password field's value is never read or returned. These tools, like the input, close and kill tools, refuse an argument they do not declare, so a misspelled criterion cannot widen what they act on (see [Undeclared arguments](docs/TOOLS.md#undeclared-arguments))
- **Protected Processes** - System-critical processes and the agent's own host (its terminal or editor and that terminal's console processes) cannot be terminated; a forced kill checks the whole process tree first. ApplicationFrameHost, which holds the window frames of every Store app (denied ones such as Windows Security included), is protected too: end a Store app by its own process. When the process list cannot be read to check for the host (or, for a forced kill, the tree), nothing is ended (`ProcessTreeUnreadable`)
- **Confirmation Required** - Process termination requires explicit confirmation: when your MCP client supports elicitation, the server asks you directly (process name, PID, windows, and for a forced kill the child processes) and does nothing unless you confirm; otherwise the agent must pass `confirm: true`. A process that took the PID while you read the question is never touched
- **Graceful Shutdown** - Windows are closed gracefully (WM_CLOSE)
- **Pause Hotkey** - Ctrl+Alt+Shift+Pause (`HELMSMAN_PAUSE_HOTKEY`) pauses and resumes the input and window changes of every server on the desktop; only the user can resume (also after a server paused itself because it could not read the shared pause), and no key or mouse button the server presses stays down after a call, an interrupted batch or a shutdown
- **Protected Windows** - `close_window`, `close_windows_batch` and `close_application` refuse the desktop shell (Program Manager, the taskbars) and the terminal, editor or chat app the agent runs in (the window tools unless `force` is true, which the server confirms with you first when the client can ask, and which otherwise needs `confirm` too; `close_application` always), and closing more than 3 windows at once requires your confirmation (asked through the client when it supports elicitation, otherwise `confirm`). Closes are verified: the result says whether the window closed or an app is waiting behind a "Save changes?" prompt, which the agent never answers on its own
- **Clipboard Privacy** - `get_clipboard` returns only what the agent put on the clipboard or copied itself; your own clipboard only after you allow it (asked through the client, or `HELMSMAN_ALLOW_USER_CLIPBOARD`), and content password managers mark as private never. Input that pastes follows the same rule (`PasteNotAllowed`), so a paste cannot put your clipboard where the agent can read it. Menu paste, drag and drop and custom paste shortcuts are not covered (see [Clipboard](docs/TOOLS.md#clipboard))
- **Audit Log** - Every input, element action, dialog answer, file dialog, close, kill, launch, layout-write (apply, save, delete), browser tab activation or navigation (the URL as its scheme and host only), browser page action (lengths only, never a typed text, script or script value) and clipboard-write call, and every clipboard read, is appended to `%LOCALAPPDATA%\Helmsman\audit\<date>.jsonl` (`HELMSMAN_AUDIT_PATH`) with its target window, the window the input went to, its outcome and error code. Typed text, keys, element values, the element names element_action searches by, file dialog paths, clipboard text, command-line arguments and the paths, queries and credentials of URLs are never logged, only their lengths (respond_to_dialog's `button` is kept as given); a launched URL keeps only its scheme and host. Files are kept 7 days, and the log cannot be turned off (see [Audit log](docs/TOOLS.md#audit-log))
- **Hung Applications** - The window tools give up on an application that does not answer within 5 seconds (`NotResponding`), the UI Automation tools do not read a window that does not respond (`NotResponding`) and run every read under a timeout, so a hung app cannot block the other tools
- **Read-Only Mode** - `HELMSMAN_READ_ONLY=1` serves only the tools annotated read-only, and `HELMSMAN_TOOLSETS`/`HELMSMAN_EXCLUDE_TOOLS` leave out whole groups or single tools; a tool that is not served cannot be called (see [Toolsets](docs/TOOLS.md#toolsets)). Whatever it serves, the server still deletes its own capture files once they are a day old and audit-log files older than 7 days
- **Browser Debug Port** - `launch_browser_with_debug` opens a Chrome DevTools port on localhost with no authentication. Any local program can control that browser until it is closed. The browser uses a new, empty temporary profile unless `userDataDir` or a named `profile` (kept in the server's own folder) is given; never point it at your real profile (a folder inside a browser's `User Data` folder is refused). Its `url` is held to what `browser_navigate` opens: an `http` or `https` address with its scheme, or `about:blank`; no `file:` or `data:` URL, browser page, path or switch, and no port on this computer where a browser listens. Each DevTools tab list and connection is used only while the browser's own process still listens on its port: the listener is read again once the list has come and once the connection is open, and otherwise the call fails (`CdpPortOwnerMismatch`) with nothing sent. `close_debug_browser` closes it and deletes its temporary profile; it closes only a debug browser the server started or one with a profile in the server's own folders, never your own browser, and asks you first when the client can, except for a browser it started itself with a temporary profile. A cancelled launch ends only the browser and its own helper processes, never a program the browser opened.

### What the process allow/deny list covers

`HELMSMAN_DENY_PROCESSES` and `HELMSMAN_ALLOW_PROCESSES` decide which apps' windows the agent may act on and read. They are not a sandbox, so check both lists below before you rely on them (details in [Target policy](docs/TOOLS.md#target-policy)).

Enforced: a call on a denied app fails with `TargetDeniedByPolicy` and does nothing.

- Keyboard and mouse input, element actions, dialog answers and file dialogs in its windows
- Moving, resizing, focusing and closing its windows, and killing its processes
- UI Automation reads of its windows: elements, text, tables, focus and popups
- `capture_window` and `capture_with_elements` of its windows
- OCR (`read_screen_text`, `find_text_on_screen`) and `wait_for_visual` black out or leave out its windows in the pixels they read
- The browser tools on a denied browser window, and the tab and page tools (`list_tabs`, `browser_navigate`, `browser_click`, ...) also with `cdpPort`

Not enforced:

- `take_screenshot` and `capture_region` show whatever is on screen, a denied window included. Close the app while the agent works (minimising it helps, but input can bring it back), or leave these tools out (`HELMSMAN_EXCLUDE_TOOLS`), if that matters
- A window capture whose `captureMethod` is `ScreenBitBlt` or `BitBltFallback` (a window that does not respond or does not draw itself) can show a denied window that covers the captured one
- `get_browser_content` and `get_browser_url` with an explicit `cdpPort` read that debug browser's pages whatever the lists say
- Launches: `launch_application`, `launch_applications_batch` and `launch_browser_with_debug` start any program, also one that is denied or not on the allow list. Leave the launch tools out to prevent that
- Window titles: `find_windows`, `get_foreground_window`, `get_desktop_state`, `helmsman://windows` and the other window lists show a denied app's windows with their titles, which can name an open file or vault
- The audit log records the titles of the windows calls named, a denied app's included (saved layouts leave those titles out)

## Requirements

- Windows 10 version 1607+ or Windows 11
- .NET 10 Desktop Runtime (x64), not just the base .NET Runtime (see [Prerequisites](#prerequisites))
- For the opt-in OCR tools (`HELMSMAN_TOOLSETS=+ocr`): at least one Windows OCR language. Windows usually has the one of its
  display language; add others in Settings > Time & language > Language & region (a language with its optical character
  recognition feature). Without one, the OCR tools return `OcrUnavailable` and say how to add one; the server never
  installs a language
- DPI awareness enabled for accurate positioning on high-DPI displays

## License

MIT License - see [LICENSE](LICENSE) for details.

## Contributing

Contributions are welcome! Please feel free to submit issues and pull requests.

## Acknowledgments

- Built with [Model Context Protocol SDK](https://github.com/modelcontextprotocol/csharp-sdk)
- Inspired by PowerToys FancyZones and Windows Snap Assist
