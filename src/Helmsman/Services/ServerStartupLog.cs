using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Helmsman.Infrastructure;
using Helmsman.Models;
using Helmsman.Services.Interfaces;

namespace Helmsman.Services;

/// <summary>
/// Logs once, when the server starts, what decides whether its answers mean what an agent expects: the server's and
/// the MCP SDK's versions, the DPI awareness in force, and which tools it serves. The awareness comes from the app
/// manifest (per-monitor v2); anything else means window, element and click coordinates can be scaled on monitors above
/// 100%, so it is a warning. So is every toolset entry that was ignored (a typo in HELMSMAN_TOOLSETS would otherwise only
/// show as missing tools), and every setting still given under its name from before release 4.0.0 (OldSettingNames).
/// get_server_info reports the same, on request.
/// </summary>
public sealed class ServerStartupLog(
    INativeSystemInfoWrapper system,
    ToolsetSelection? toolsets = null,
    IOptions<McpServerOptions>? serverOptions = null,
    ILogger<ServerStartupLog>? logger = null,
    ClipboardOptions? clipboard = null,
    ProtocolAllowlist? protocols = null,
    OldSettingNames? oldSettingNames = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var awareness = system.GetDpiAwareness();
        logger?.LogInformation(
            "Helmsman {Version} (MCP SDK {SdkVersion}), DPI awareness {DpiAwareness}",
            ServerVersion.Current, ServerVersion.SdkVersion, awareness);

        if (!DpiAwarenessNames.GivesPhysicalPixels(awareness))
        {
            logger?.LogWarning(
                "The DPI awareness in force is {DpiAwareness}, not PerMonitorV2: window, element and click coordinates can be " +
                "scaled on monitors above 100%. The process must declare PerMonitorV2 in its app manifest (helmsman.exe does; an " +
                "app that hosts the engine must too) and must not be started through a host that sets another awareness",
                awareness);
        }

        if (toolsets != null)
        {
            LogToolsets(toolsets, serverOptions?.Value.ToolCollection?.Count ?? 0);
        }

        if (clipboard != null || protocols != null)
        {
            LogClipboardAndProtocols(clipboard ?? ClipboardOptions.Default, protocols ?? ProtocolAllowlist.BuiltIn);
        }

        foreach (var warning in (oldSettingNames ?? OldSettingNames.None).Warnings)
        {
            logger?.LogWarning("{OldSettingNames}", warning);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void LogClipboardAndProtocols(ClipboardOptions clipboard, ProtocolAllowlist protocols)
    {
        logger?.LogInformation(
            "Reading the user's clipboard without asking ({ClipboardVariable}): {UserClipboard}; launch_application opens the URI " +
            "schemes {Schemes}",
            ClipboardOptions.EnvironmentVariable,
            clipboard.AllowUserClipboard ? "on" : "off",
            string.Join(", ", protocols.AllowedSchemes));

        if (clipboard.Warning is { } clipboardWarning)
        {
            logger?.LogWarning("{ClipboardWarning}", clipboardWarning);
        }

        if (protocols.IgnoredWarning is { } protocolWarning)
        {
            logger?.LogWarning("{ProtocolWarning}", protocolWarning);
        }
    }

    private void LogToolsets(ToolsetSelection selection, int served)
    {
        logger?.LogInformation(
            "Serving {Served} tools: toolsets {Enabled} (from {Source}); not served: {Disabled}; read-only mode {ReadOnly}; " +
            "excluded tools: {Excluded}",
            served,
            string.Join(", ", selection.Enabled),
            selection.Source,
            selection.Disabled.Count == 0 ? "none" : string.Join(", ", selection.Disabled),
            selection.ReadOnly ? $"on ({ToolsetSelection.ReadOnlyVariable}: only tools annotated read-only)" : "off",
            selection.ExcludedTools.Count == 0 ? "none" : string.Join(", ", selection.ExcludedTools));

        if (selection.Presets.Count > 0)
        {
            logger?.LogInformation(
                "Preset {Presets}: of the toolsets above, it leaves out {LeftOut}",
                string.Join(", ", selection.Presets),
                selection.LeftOutByPreset.Count == 0 ? "no tool" : string.Join(", ", selection.LeftOutByPreset));
        }

        foreach (var warning in selection.Warnings)
        {
            logger?.LogWarning("{ToolsetWarning}", warning);
        }

        if (served == 0)
        {
            logger?.LogWarning(
                "No tool is served: the toolsets ({Toolsets}), {ExcludeVariable} and {ReadOnlyVariable} leave out every tool",
                ToolsetSelection.ToolsetsVariable, ToolsetSelection.ExcludeToolsVariable, ToolsetSelection.ReadOnlyVariable);
        }
    }
}
