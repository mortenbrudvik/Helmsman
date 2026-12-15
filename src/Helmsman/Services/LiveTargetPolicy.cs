using Microsoft.Extensions.Logging;
using Helmsman.Models;
using Helmsman.Services.Interfaces;

namespace Helmsman.Services;

/// <summary>
/// A target policy whose settings are read at every check, for an app that embeds the engine and lets its user change the
/// deny list while it runs (HelmsmanEngineOptions.DeniedProcesses). Each check reads <c>settings</c> and decides with a
/// <see cref="TargetPolicy"/> over what it returned; that policy is rebuilt only when the lists (or the deny list's source)
/// differ from the last ones seen, so an unchanged list costs a comparison. A settings function that throws, returns null,
/// or returns settings with a null list keeps the last policy, and logs a warning once until it succeeds again. Before the
/// first read succeeded, the last policy is the one over <c>fallback</c>: the caller gives the lists that must hold even
/// then, such as its allow list, so a function that fails at start never serves less than they allow (without one,
/// <see cref="TargetPolicySettings.Default"/>: the default deny list and no allow list). Safe to call from any thread; the
/// settings function is called outside the lock, so it may run on several threads at once, and several times in one check
/// (the guards read the settings and evaluate names and windows separately).
/// </summary>
public sealed class LiveTargetPolicy : ITargetPolicy
{
    private readonly Func<TargetPolicySettings> _settings;
    private readonly INativeWindowWrapper _windows;
    private readonly ILogger<LiveTargetPolicy>? _logger;
    private readonly TargetPolicySettings _fallback;
    private readonly object _lock = new();
    private TargetPolicy? _current;
    private bool _failing;

    /// <param name="settings">Returns the policy's settings; called at every check.</param>
    /// <param name="windows">The Win32 window reads that recognize a security prompt by its structure (<see cref="TargetPolicy"/>).</param>
    /// <param name="logger">Logs a settings function that throws.</param>
    /// <param name="fallback">
    /// The settings in force until <paramref name="settings"/> first succeeds; <see cref="TargetPolicySettings.Default"/> when
    /// null. Give the allow list here too: a deny list that cannot be read must not drop it.
    /// </param>
    public LiveTargetPolicy(
        Func<TargetPolicySettings> settings,
        INativeWindowWrapper windows,
        ILogger<LiveTargetPolicy>? logger = null,
        TargetPolicySettings? fallback = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _windows = windows ?? throw new ArgumentNullException(nameof(windows));
        _logger = logger;
        _fallback = fallback ?? TargetPolicySettings.Default;
        if (_fallback.DeniedProcesses == null)
        {
            throw new ArgumentException("The fallback settings need a deny list (an empty one denies nothing).", nameof(fallback));
        }
    }

    /// <summary>The settings in force: those the settings function returns now, or the last ones it returned.</summary>
    public TargetPolicySettings Settings => Current().Settings;

    public TargetPolicyVerdict Evaluate(IReadOnlyCollection<string?> processNames) => Current().Evaluate(processNames);

    public TargetPolicyVerdict EvaluateWindow(nint window) => Current().EvaluateWindow(window);

    /// <summary>The policy over the settings the function returns now, or the last policy when it fails.</summary>
    private TargetPolicy Current()
    {
        TargetPolicySettings? read = null;
        Exception? error = null;
        try
        {
            read = _settings() ?? throw new InvalidOperationException("The settings function returned null.");
        }
        catch (Exception ex)
        {
            error = ex;
        }

        lock (_lock)
        {
            if (read != null)
            {
                try
                {
                    if (_current == null || !SameLists(_current.Settings, read))
                    {
                        _current = new TargetPolicy(read, _windows);
                    }

                    _failing = false;
                    return _current;
                }
                catch (Exception ex)
                {
                    // Settings built by hand with a null list or name: as unreadable as a function that throws
                    error = ex;
                }
            }

            var first = _current == null;
            _current ??= new TargetPolicy(_fallback, _windows);
            if (!_failing)
            {
                _failing = true;
                _logger?.LogWarning(error,
                    "The target policy's settings could not be read ({Error}), so {Policy} stay in force until they can",
                    error?.Message, first ? "the fallback deny and allow lists (the default deny list unless given)" : "the last deny and allow lists read");
            }

            return _current;
        }
    }

    private static bool SameLists(TargetPolicySettings last, TargetPolicySettings now) =>
        ReferenceEquals(last, now) ||
        (string.Equals(last.DenyListSource, now.DenyListSource, StringComparison.Ordinal) &&
         last.DeniedProcesses.SequenceEqual(now.DeniedProcesses, StringComparer.Ordinal) &&
         (last.AllowedProcesses == null
             ? now.AllowedProcesses == null
             : now.AllowedProcesses != null && last.AllowedProcesses.SequenceEqual(now.AllowedProcesses, StringComparer.Ordinal)));
}
