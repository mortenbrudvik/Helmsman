using Microsoft.Extensions.Logging;
using Helmsman.Models;
using Helmsman.Services.Interfaces;

namespace Helmsman.Services;

/// <summary>
/// A target policy whose settings are read at every check, for an app that embeds the engine and lets its user change the
/// deny list while it runs (HelmsmanEngineOptions.DeniedProcesses). Each check reads <c>settings</c> and decides with a
/// <see cref="TargetPolicy"/> over what it returned; that policy is rebuilt only when the lists (or the deny list's source)
/// differ from the last ones seen, so an unchanged list costs a comparison. A settings function that throws, or returns null,
/// keeps the last policy (<see cref="TargetPolicySettings.Default"/> before the first read succeeded, so the default deny
/// list applies) and logs a warning once until it succeeds again. Safe to call from any thread; the settings function is
/// called outside the lock, so it may run on several threads at once.
/// </summary>
public sealed class LiveTargetPolicy : ITargetPolicy
{
    private readonly Func<TargetPolicySettings> _settings;
    private readonly INativeWindowWrapper _windows;
    private readonly ILogger<LiveTargetPolicy>? _logger;
    private readonly object _lock = new();
    private TargetPolicy? _current;
    private bool _failing;

    /// <param name="settings">Returns the policy's settings; called at every check.</param>
    /// <param name="windows">The Win32 window reads that recognize a security prompt by its structure (<see cref="TargetPolicy"/>).</param>
    /// <param name="logger">Logs a settings function that throws.</param>
    public LiveTargetPolicy(Func<TargetPolicySettings> settings, INativeWindowWrapper windows, ILogger<LiveTargetPolicy>? logger = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _windows = windows ?? throw new ArgumentNullException(nameof(windows));
        _logger = logger;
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
            _current ??= new TargetPolicy(TargetPolicySettings.Default, _windows);
            if (!_failing)
            {
                _failing = true;
                _logger?.LogWarning(error,
                    "The target policy's settings could not be read ({Error}), so {Policy} stays in force until they can",
                    error?.Message, first ? "the default deny list" : "the last deny and allow lists read");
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
