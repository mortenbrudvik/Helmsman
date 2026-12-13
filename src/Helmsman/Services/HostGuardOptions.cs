namespace Helmsman.Services;

/// <summary>What <see cref="HostGuard"/> counts as the agent's host.</summary>
public enum HostGuardMode
{
    /// <summary>The server's default: its ancestor processes, console window and the window in front at start.</summary>
    AgentAncestors,

    /// <summary>
    /// For an app that hosts the engine in its own process: only that process and its windows (and the popups they own)
    /// are the host, never its parent processes, console or the window that was in front when it started.
    /// </summary>
    OwnProcessOnly
}

/// <summary>Options of <see cref="HostGuard"/>. An embedder registers its own before AddHelmsmanServices.</summary>
public sealed record HostGuardOptions(HostGuardMode Mode)
{
    /// <summary>The server's behaviour: <see cref="HostGuardMode.AgentAncestors"/>.</summary>
    public static HostGuardOptions Default { get; } = new(HostGuardMode.AgentAncestors);
}
