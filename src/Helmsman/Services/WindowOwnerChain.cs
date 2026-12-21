using Helmsman.Native;
using Helmsman.Services.Interfaces;

namespace Helmsman.Services;

/// <summary>
/// The owner rule that the close guard, the host guard (and with it <c>WindowInfo.IsAgentHost</c>) and
/// the input guard share, so that they agree on which windows belong together.
/// </summary>
/// <remarks>
/// GetAncestor(GA_ROOTOWNER) walks the chain GetParent returns. GetParent returns the owner only for a
/// top-level window with WS_POPUP, so a Win32 dialog resolves to its owner, but an owned overlapped
/// window (a WPF Window or WinForms Form with an owner, owned through GWLP_HWNDPARENT) resolves to
/// itself. GetWindow(GW_OWNER) returns the owner in both cases, so the chain follows GW_OWNER from the
/// top-level window and also includes whatever GA_ROOTOWNER returns. The walk goes up only: a window's
/// owner is in its chain, never its own dialogs or its siblings.
/// </remarks>
public static class WindowOwnerChain
{
    /// <summary>Owner chains are short; this only stops a loop on a corrupt chain.</summary>
    public const int MaxOwners = 32;

    /// <summary>
    /// <paramref name="window"/>, its top-level window (GA_ROOT) and every window that owns it, directly
    /// or through other owned windows, nearest first, without repeats. Empty for a zero handle. Only
    /// reads window relations.
    /// </summary>
    public static IReadOnlyList<nint> SelfAndOwners(INativeWindowWrapper windows, nint window)
    {
        ArgumentNullException.ThrowIfNull(windows);

        var chain = new List<nint>();
        if (window == nint.Zero)
        {
            return chain;
        }

        chain.Add(window);
        var owners = 0;

        var root = windows.GetAncestor(window, WindowAncestor.Root);
        WalkUpFrom(root != nint.Zero ? root : window);

        // GA_ROOTOWNER can name an owner the GW_OWNER walk did not reach (it also follows parents)
        var rootOwner = windows.GetAncestor(window, WindowAncestor.RootOwner);
        if (rootOwner != nint.Zero && !chain.Contains(rootOwner))
        {
            WalkUpFrom(rootOwner);
        }

        return chain;

        void WalkUpFrom(nint start)
        {
            var current = start;
            if (!chain.Contains(current))
            {
                chain.Add(current);
            }

            while (owners < MaxOwners)
            {
                var owner = windows.GetWindow(current, NativeEnums.GW_OWNER);
                if (owner == nint.Zero || chain.Contains(owner))
                {
                    return;
                }

                chain.Add(owner);
                owners++;
                current = owner;
            }
        }
    }

    /// <summary>
    /// True when <paramref name="owner"/> is <paramref name="window"/>, its top-level window, or a window
    /// that owns it (see <see cref="SelfAndOwners"/>).
    /// </summary>
    public static bool IsOwnedBy(INativeWindowWrapper windows, nint window, nint owner) =>
        owner != nint.Zero && SelfAndOwners(windows, window).Contains(owner);

    /// <summary>
    /// The unowned window at the top of <paramref name="window"/>'s chain: the application window that a
    /// dialog, popup or child control belongs to. <paramref name="window"/> itself when nothing owns it.
    /// </summary>
    public static nint TopOwner(INativeWindowWrapper windows, nint window)
    {
        var chain = SelfAndOwners(windows, window);
        return chain.Count == 0 ? nint.Zero : chain[^1];
    }

    /// <summary>
    /// True when <paramref name="window"/> is a dialog of <paramref name="target"/>'s application that
    /// <paramref name="target"/> does not own: a top-level window of the target's process and UI thread that has an owner,
    /// whose chain stays in that process and ends (<see cref="TopOwner"/>) at a window that is not visible. An application
    /// with several windows can give its dialogs one hidden owner, so that they stay over whichever of its windows is in
    /// use: Word's Find and Replace is owned by a hidden window of Word, not by the document it searches. False when the
    /// chain reaches <paramref name="target"/> (<see cref="IsOwnedBy"/> says that) and when it ends at a visible window:
    /// the dialog then belongs to that window, such as another document's.
    /// </summary>
    /// <remarks>
    /// <paramref name="target"/> must be a top-level window that nothing owns, and both windows must be on screen: visible,
    /// not minimized and not cloaked. A target that has an owner (a secondary window under the hidden owner its siblings
    /// share) is a window among equals, not the application window such a dialog works for. False too when the owner walk
    /// did not reach the top of the chain (cut at <see cref="MaxOwners"/>, or the owners form a loop): nothing is known
    /// about the owners it left out.
    /// </remarks>
    public static bool IsApplicationDialogOf(INativeWindowWrapper windows, nint window, nint target)
    {
        ArgumentNullException.ThrowIfNull(windows);

        if (window == nint.Zero || target == nint.Zero || window == target ||
            windows.GetWindow(window, NativeEnums.GW_OWNER) == nint.Zero ||
            windows.GetWindow(target, NativeEnums.GW_OWNER) != nint.Zero)
        {
            return false;
        }

        var root = windows.GetAncestor(window, WindowAncestor.Root);
        if (root != nint.Zero && root != window)
        {
            return false;
        }

        var process = windows.GetWindowThreadProcessId(target);
        var thread = windows.GetWindowThreadId(target);
        if (process == 0 || thread == 0 || windows.GetWindowThreadId(window) != thread || !OnScreen(target) || !OnScreen(window))
        {
            return false;
        }

        // The dialog's owners must end at a window nothing owns, and the walk must have read them all: cut at the limit
        // or closed in a loop, the chain has no known top
        var chain = SelfAndOwners(windows, window);
        var top = window;
        for (var steps = 0; steps < chain.Count && Owner(top) != nint.Zero; steps++)
        {
            top = Owner(top);
        }

        return Owner(top) == nint.Zero &&
               chain.All(w => Owner(w) == nint.Zero || chain.Contains(Owner(w))) &&
               !chain.Contains(target) &&
               chain.All(w => windows.GetWindowThreadProcessId(w) == process) &&
               chain.Where(w => Owner(w) == nint.Zero).All(w => !windows.IsWindowVisible(w));

        nint Owner(nint handle) => windows.GetWindow(handle, NativeEnums.GW_OWNER);
        bool OnScreen(nint handle) => windows.IsWindowVisible(handle) && !windows.IsIconic(handle) && !windows.IsCloaked(handle);
    }
}
