using System.Collections.Concurrent;

namespace Helmsman.Services.Interfaces;

/// <summary>
/// One process list for the parts of one read: inside a scope, the built-in <see cref="INativeProcessWrapper.GetProcessList"/>
/// takes its Toolhelp snapshot once for each wrapper, and every part of the read gets that list. A get_desktop_state read lists the
/// processes for its popups, its popup list and its warm-up, about 17 ms each. The scope reaches the tasks and threads that
/// start inside it. Once it ends, each list is a new snapshot again, so a second look sees processes that started since.
/// </summary>
public sealed class ProcessListScope : IDisposable
{
    private static readonly AsyncLocal<ProcessListScope?> Current = new();

    private readonly ConcurrentDictionary<object, Lazy<IReadOnlyDictionary<int, (int ParentProcessId, string ImageName)>?>> _lists =
        new(ReferenceEqualityComparer.Instance);
    private readonly ProcessListScope? _outer;
    private volatile bool _ended;

    private ProcessListScope(ProcessListScope? outer)
    {
        _outer = outer;
    }

    /// <summary>Starts a scope on this flow of execution; dispose it when the read ends.</summary>
    public static ProcessListScope Begin()
    {
        var scope = new ProcessListScope(Current.Value);
        Current.Value = scope;
        return scope;
    }

    /// <summary>
    /// The list of <paramref name="owner"/>'s processes: the one taken in the current scope, or a new
    /// <paramref name="snapshot"/> outside a scope or after it ended. A snapshot that failed (null, or thrown) is not kept:
    /// the next part of the read tries again.
    /// </summary>
    internal static IReadOnlyDictionary<int, (int ParentProcessId, string ImageName)>? Read(
        object owner, Func<IReadOnlyDictionary<int, (int ParentProcessId, string ImageName)>?> snapshot)
    {
        if (Current.Value is not { _ended: false } scope)
        {
            return snapshot();
        }

        var lazy = scope._lists.GetOrAdd(owner, _ => new(snapshot, LazyThreadSafetyMode.ExecutionAndPublication));
        IReadOnlyDictionary<int, (int ParentProcessId, string ImageName)>? list;
        try
        {
            list = lazy.Value;
        }
        catch
        {
            scope._lists.TryRemove(new(owner, lazy));
            throw;
        }

        if (list == null)
        {
            scope._lists.TryRemove(new(owner, lazy));
        }

        return list;
    }

    public void Dispose()
    {
        _ended = true;
        if (ReferenceEquals(Current.Value, this))
        {
            Current.Value = _outer;
        }
    }
}
