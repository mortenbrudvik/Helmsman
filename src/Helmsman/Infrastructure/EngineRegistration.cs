using Microsoft.Extensions.DependencyInjection;
using Helmsman.Services;

namespace Helmsman.Infrastructure;

/// <summary>What an app that hosts the engine in its own process decides.</summary>
/// <param name="AuditFolder">The folder for the audit log's daily .jsonl files.</param>
public sealed record HelmsmanEngineOptions(string AuditFolder)
{
    /// <summary>The folder for saved layouts, or null for the default (<see cref="LayoutStorageOptions.FromEnvironment"/>).</summary>
    public string? LayoutsFolder { get; init; }
}

/// <summary>One registration call for an app that embeds the engine.</summary>
public static class EngineRegistration
{
    /// <summary>
    /// Registers every service and tool class, with the host guard limited to the app's own process
    /// (<see cref="HostGuardMode.OwnProcessOnly"/>) and the audit log (and optionally the layouts) in the app's folders.
    /// The tools can be served by the app's own in-process MCP server with <c>AddHelmsmanTools</c>.
    /// </summary>
    public static IServiceCollection AddHelmsmanEngine(this IServiceCollection services, HelmsmanEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.AuditFolder);

        // Before AddHelmsmanServices: its TryAdd leaves this registration in place
        services.AddSingleton(new HostGuardOptions(HostGuardMode.OwnProcessOnly));
        Func<LayoutStorageOptions>? layouts = string.IsNullOrWhiteSpace(options.LayoutsFolder)
            ? null
            : () => LayoutStorageOptions.ForPath(options.LayoutsFolder);
        return services.AddHelmsmanServices(layouts, () => AuditLogOptions.ForFolder(options.AuditFolder));
    }
}
