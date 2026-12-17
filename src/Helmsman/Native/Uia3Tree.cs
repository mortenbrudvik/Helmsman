using Interop.UIAutomationClient;
using Helmsman.Models;
using Helmsman.Services.Interfaces;

namespace Helmsman.Native;

/// <summary>
/// <see cref="IUiaTree"/> over the UI Automation COM client (IUIAutomation, "UIA3"), the default engine (roadmap M3.2).
/// </summary>
/// <remarks>
/// <para>What it adds over the managed client (<see cref="UiaTree"/>):</para>
/// <list type="bullet">
/// <item>Hard per-call deadlines: IUIAutomation2 ConnectionTimeout (<see cref="ConnectionTimeoutMs"/>) and
/// TransactionTimeout (<see cref="TransactionTimeoutMs"/>). A provider that does not answer makes the call fail with a
/// <see cref="TimeoutException"/> instead of blocking it for as long as the provider takes, so a hung application
/// costs a worker thread for seconds, not until it recovers.</item>
/// <item>Raw control type ids: 50039 (SemanticZoom) and 50040 (AppBar) are named from the id, in every display
/// language, and conditions can compare them.</item>
/// <item>Cached reads: <see cref="Read"/>, <see cref="ReadIdentity"/> and the interaction reads fetch all their
/// properties in one call (BuildUpdatedCache), and <see cref="GetChildElements"/> a whole level with its properties
/// (FindAllBuildCache), instead of one call per property.</item>
/// <item>LegacyIAccessible (the MSAA bridge, DoDefaultAction).</item>
/// <item>Substring conditions (roadmap M3.F12): PropertyConditionFlags_MatchSubstring, Windows 10 1809 and later. Where the
/// client refuses the flag (E_INVALIDARG), <see cref="FindAll"/> throws <see cref="UiaConditionNotSupportedException"/>, and
/// from then on throws it for every substring condition without asking the client again.</item>
/// </list>
/// <para>The client object is created on first use, behind a lock: the first UI Automation call of a process
/// failed with E_FAIL in the managed client when threads made it at once (<see cref="UiaClientStartup"/>), so
/// creation is serialized here too. Its objects are free-threaded, so the walk threads of
/// <see cref="Services.UiaWorker"/> (all MTA) share them.</para>
/// <para>The search view is the control view: the cache requests' TreeFilter and the find condition are both
/// the client's ControlViewCondition, as the managed client's default cache request uses.</para>
/// <para>An element without a bounding rectangle is reported by the COM client as (0, 0, 0, 0); it becomes
/// <see cref="UiaRect.Empty"/>, so it has no bounds in either engine.</para>
/// </remarks>
public sealed class Uia3Tree : IUiaTree
{
    /// <summary>How long the client waits to connect to a provider (IUIAutomation2.ConnectionTimeout).</summary>
    public const uint ConnectionTimeoutMs = 1000;

    /// <summary>How long one call may wait for a provider to answer (IUIAutomation2.TransactionTimeout).</summary>
    public const uint TransactionTimeoutMs = 5000;

    private static readonly object ComCreationLock = new();

    /// <summary>
    /// The properties an item its list has not realized usually serves (WPF's placeholder does): its identity and patterns,
    /// read in one call by <see cref="ReadVirtualizedItem"/>.
    /// </summary>
    private static readonly int[] PlaceholderProperties =
    [
        UiaIds.ControlTypeProperty, UiaIds.LocalizedControlTypeProperty, UiaIds.NameProperty, UiaIds.AutomationIdProperty,
        UiaIds.ClassNameProperty, UiaIds.FrameworkIdProperty, UiaIds.RuntimeIdProperty, UiaIds.ProcessIdProperty,
        UiaIds.NativeWindowHandleProperty, .. UiaIds.PatternAvailability.Select(p => p.Property)
    ];

    /// <summary>
    /// The properties such a placeholder usually fails (WPF's does, until the item has a container): read one at a time by
    /// <see cref="ReadVirtualizedItem"/>.
    /// </summary>
    private static readonly int[] PlaceholderStateProperties =
    [
        UiaIds.BoundingRectangleProperty, UiaIds.IsOffscreenProperty, UiaIds.IsEnabledProperty,
        UiaIds.IsKeyboardFocusableProperty, UiaIds.IsPasswordProperty
    ];

    private readonly Func<IUIAutomation2> _createClient;
    private readonly object _startLock = new();
    private volatile Client? _client;

    // The client refused a substring condition: Windows before 10 1809 does not know PropertyConditionFlags_MatchSubstring
    private volatile bool _substringRefused;

    /// <summary>The production adapter: creates the CUIAutomation8 client on first use.</summary>
    public Uia3Tree()
        : this(CreateComClient)
    {
    }

    /// <summary>Creates the adapter over the client <paramref name="createClient"/> returns (tests pass a mock).</summary>
    public Uia3Tree(Func<IUIAutomation2> createClient)
    {
        _createClient = createClient ?? throw new ArgumentNullException(nameof(createClient));
    }

    /// <inheritdoc />
    public UiaEngine Engine => UiaEngine.Uia3;

    /// <inheritdoc />
    public bool IsAvailable()
    {
        try
        {
            return Started().Root != null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public IUiaNode? FromHandle(nint windowHandle)
    {
        var client = Started();
        try
        {
            return UiaComErrors.Run(() => Wrap(client.Automation.ElementFromHandle(windowHandle)));
        }
        catch (Exception ex) when (ex is UiaElementUnavailableException or ArgumentException)
        {
            // Not a window (E_INVALIDARG), or it closed
            return null;
        }
    }

    /// <inheritdoc />
    public IUiaNode? FromPoint(int x, int y)
    {
        var client = Started();
        return UiaComErrors.Run(() => Wrap(client.Automation.ElementFromPoint(new tagPOINT { x = x, y = y })));
    }

    /// <inheritdoc />
    public IUiaNode? GetFocusedElement()
    {
        var client = Started();
        return UiaComErrors.Run(() => Wrap(client.Automation.GetFocusedElement()));
    }

    /// <inheritdoc />
    public IUiaNode? GetParent(IUiaNode node)
    {
        var element = Unwrap(node);
        var client = Started();
        return UiaComErrors.Run(() =>
        {
            var parent = client.ControlViewWalker.GetParentElement(element);
            return parent == null || client.Automation.CompareElements(parent, client.Root) != 0 ? null : Wrap(parent);
        });
    }

    /// <inheritdoc />
    public IReadOnlyList<IUiaNode> GetChildren(IUiaNode node, CancellationToken cancellationToken)
    {
        var element = Unwrap(node);
        var client = Started();
        cancellationToken.ThrowIfCancellationRequested();

        // One call for all children, so a child that disappears meanwhile cannot end the list early
        return UiaComErrors.Run(() => Nodes(element.FindAll(TreeScope.TreeScope_Children, client.ControlView)));
    }

    /// <inheritdoc />
    public bool HasChildren(IUiaNode node)
    {
        var element = Unwrap(node);
        var client = Started();
        return UiaComErrors.Run(() => client.ControlViewWalker.GetFirstChildElement(element) != null);
    }

    /// <inheritdoc />
    public UiaNodeProperties Read(IUiaNode node)
    {
        var element = Unwrap(node);
        var client = Started();
        return UiaComErrors.Run(() => ToElement(element.BuildUpdatedCache(client.WalkRequest)).Properties);
    }

    /// <inheritdoc />
    public UiaNodeInteraction ReadInteraction(IUiaNode node)
    {
        var element = Unwrap(node);
        var client = Started();
        return UiaComErrors.Run(() =>
        {
            var cached = element.BuildUpdatedCache(client.InteractionRequest);
            var patterns = CachedPatterns(cached);
            return new UiaNodeInteraction(
                IsKeyboardFocusable: CachedBool(cached, UiaIds.IsKeyboardFocusableProperty),
                HasKeyboardFocus: CachedBool(cached, UiaIds.HasKeyboardFocusProperty),
                ActionPatterns: UiaPatternNames.Actions(patterns))
            {
                HasTextPattern = (patterns & UiaPatterns.Text) != 0
            };
        });
    }

    /// <inheritdoc />
    public bool IsInteractable(IUiaNode node)
    {
        var element = Unwrap(node);
        var client = Started();

        // One call reads focusability and every action pattern's availability
        return UiaComErrors.Run(() =>
        {
            var cached = element.BuildUpdatedCache(client.InteractionRequest);
            return CachedBool(cached, UiaIds.IsKeyboardFocusableProperty) ||
                   (CachedPatterns(cached) & UiaPatterns.Actions) != 0;
        });
    }

    /// <inheritdoc />
    public UiaNodeIdentity ReadIdentity(IUiaNode node)
    {
        var element = Unwrap(node);
        var client = Started();
        return UiaComErrors.Run(() =>
        {
            var cached = element.BuildUpdatedCache(client.IdentityRequest);
            return new UiaNodeIdentity(
                ClassName: CachedString(cached, UiaIds.ClassNameProperty),
                FrameworkId: CachedString(cached, UiaIds.FrameworkIdProperty),
                ProcessId: CachedInt(cached, UiaIds.ProcessIdProperty) ?? 0,
                NativeWindowHandle: CachedInt(cached, UiaIds.NativeWindowHandleProperty) ?? 0,
                IsPassword: CachedBool(cached, UiaIds.IsPasswordProperty));
        });
    }

    /// <inheritdoc />
    public UiaElement ReadElement(IUiaNode node)
    {
        var element = Unwrap(node);
        var client = Started();
        return UiaComErrors.Run(() => ToElement(element.BuildUpdatedCache(client.WalkRequest)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// The properties a placeholder usually serves are read in one cached call (<see cref="Client.PlaceholderRequest"/>), and
    /// one at a time when the provider fails that call; the ones it usually fails (<see cref="PlaceholderStateProperties"/>)
    /// are read one at a time.
    /// </remarks>
    public UiaVirtualizedItem ReadVirtualizedItem(IUiaNode node)
    {
        var element = Unwrap(node);
        var client = Started();
        var leftOut = false;
        var values = Served(element, client.PlaceholderRequest, PlaceholderProperties, ref leftOut);
        foreach (var (property, value) in Served(element, request: null, PlaceholderStateProperties, ref leftOut))
        {
            values[property] = value;
        }

        if (values.GetValueOrDefault(UiaIds.RuntimeIdProperty) is not int[] { Length: > 0 } runtimeId ||
            !values.TryGetValue(UiaIds.ControlTypeProperty, out var controlTypeValue))
        {
            throw new UiaElementUnavailableException(
                "The element is no longer available: its provider does not serve its runtime id or its control type.");
        }

        var controlTypeId = controlTypeValue is int id ? id : (int?)null;
        var localized = values.GetValueOrDefault(UiaIds.LocalizedControlTypeProperty) as string;
        var patterns = UiaPatterns.None;
        foreach (var (property, pattern) in UiaIds.PatternAvailability)
        {
            if (values.GetValueOrDefault(property) is true)
            {
                patterns |= pattern;
            }
        }

        // A property the provider failed keeps the placeholder's default: no bounds, offscreen, enabled, not focusable
        var properties = new UiaNodeProperties(
            Name: values.GetValueOrDefault(UiaIds.NameProperty) as string,
            ControlType: controlTypeId is { } known ? UiaControlTypes.GetName(known, localized) : UiaControlTypes.GetName(null, localized),
            AutomationId: values.GetValueOrDefault(UiaIds.AutomationIdProperty) as string,
            Bounds: ToRect(values.GetValueOrDefault(UiaIds.BoundingRectangleProperty)),
            IsEnabled: !values.TryGetValue(UiaIds.IsEnabledProperty, out var enabled) || enabled is true,
            IsOffscreen: !values.TryGetValue(UiaIds.IsOffscreenProperty, out var offscreen) || offscreen is true,
            FrameworkId: values.GetValueOrDefault(UiaIds.FrameworkIdProperty) as string);
        var item = new UiaElement(
            new Node(element),
            properties,
            ClassName: values.GetValueOrDefault(UiaIds.ClassNameProperty) as string,
            IsKeyboardFocusable: values.GetValueOrDefault(UiaIds.IsKeyboardFocusableProperty) is true,
            Patterns: patterns,
            RuntimeId: runtimeId,
            ControlTypeId: controlTypeId,
            NativeWindowHandle: values.GetValueOrDefault(UiaIds.NativeWindowHandleProperty) is int handle ? handle : 0,
            Virtualized: leftOut,
            ProcessId: values.GetValueOrDefault(UiaIds.ProcessIdProperty) is int process ? process : 0);
        return new UiaVirtualizedItem(
            item,
            item.ProcessId ?? 0,
            values.TryGetValue(UiaIds.IsPasswordProperty, out var password) && password is bool isPassword ? isPassword : null);
    }

    /// <summary>
    /// The values of <paramref name="properties"/> the provider serves: in one cached call with <paramref name="request"/>, or,
    /// without one or when the provider fails that call with "element not available" (a placeholder fails a whole request for
    /// one property it does not serve), one call per property. A property the provider fails, or does not support the call for,
    /// is left out of the result and sets <paramref name="leftOut"/>; one it does not support reads as the client's "not
    /// supported" object, as in a cached read. A timeout is thrown.
    /// </summary>
    private static Dictionary<int, object?> Served(
        IUIAutomationElement element, IUIAutomationCacheRequest? request, IReadOnlyList<int> properties, ref bool leftOut)
    {
        var values = new Dictionary<int, object?>();
        if (request != null)
        {
            try
            {
                var cached = UiaComErrors.Run(() => element.BuildUpdatedCache(request));
                foreach (var property in properties)
                {
                    values[property] = cached.GetCachedPropertyValue(property);
                }

                return values;
            }
            catch (UiaElementUnavailableException)
            {
                // Read them one at a time below
            }
        }

        foreach (var property in properties)
        {
            try
            {
                values[property] = UiaComErrors.Run(() => element.GetCurrentPropertyValue(property));
            }
            catch (Exception ex) when (ex is UiaElementUnavailableException or NotSupportedException)
            {
                leftOut = true;
            }
        }

        return values;
    }

    /// <inheritdoc />
    public UiaPoint? GetClickablePoint(IUiaNode node)
    {
        var element = Unwrap(node);
        Started();
        return UiaComErrors.Run<UiaPoint?>(() =>
            element.GetClickablePoint(out var point) != 0 ? new UiaPoint(point.x, point.y) : null);
    }

    /// <inheritdoc />
    public UiaNodeDescription ReadDescription(IUiaNode node)
    {
        var element = Unwrap(node);
        var client = Started();
        return UiaComErrors.Run(() =>
        {
            var cached = element.BuildUpdatedCache(client.DescriptionRequest);
            return new UiaNodeDescription(
                HelpText: CachedString(cached, UiaIds.HelpTextProperty),
                AccessKey: CachedString(cached, UiaIds.AccessKeyProperty),
                AcceleratorKey: CachedString(cached, UiaIds.AcceleratorKeyProperty),
                LocalizedControlType: CachedString(cached, UiaIds.LocalizedControlTypeProperty));
        });
    }

    /// <inheritdoc />
    public string? ReadValue(IUiaNode node) => GetPattern<IUiaValuePattern>(node)?.Value;

    /// <inheritdoc />
    public bool TryReadValue(IUiaNode node, out string? value)
    {
        var pattern = GetPattern<IUiaValuePattern>(node);
        value = pattern?.Value;
        return pattern != null;
    }

    /// <inheritdoc />
    public bool? ReadIsModal(IUiaNode node)
    {
        var element = Unwrap(node);
        Started();

        // Only IsModal: the pattern's other properties are further calls, any of which a provider can fail
        return UiaComErrors.Run<bool?>(() =>
            element.GetCurrentPattern(UiaIds.WindowPattern) is IUIAutomationWindowPattern window
                ? window.CurrentIsModal != 0
                : null);
    }

    /// <inheritdoc />
    public IReadOnlyList<UiaElement> GetChildElements(IUiaNode node, CancellationToken cancellationToken)
    {
        var element = Unwrap(node);
        var client = Started();
        cancellationToken.ThrowIfCancellationRequested();
        return UiaComErrors.Run(() =>
            Elements(element.FindAllBuildCache(TreeScope.TreeScope_Children, client.ControlView, client.WalkRequest)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// With stamps the call caches the states and the password flag with the walk's properties. The values come from one more
    /// call, made only when the level has an element with a value that is no password field: its condition leaves password
    /// fields out, so UI Automation never reads their values, and only a hash of each value is kept (an element whose
    /// provider gives no value has the empty one). A password field is stamped as one; another element with a value that has
    /// no hash (a value that could not be read) is stamped as not read in full.
    /// </remarks>
    public IReadOnlyList<UiaElement> GetChildElements(IUiaNode node, bool withStamps, CancellationToken cancellationToken)
    {
        if (!withStamps)
        {
            return GetChildElements(node, cancellationToken);
        }

        var element = Unwrap(node);
        var client = Started();
        cancellationToken.ThrowIfCancellationRequested();
        return UiaComErrors.Run(() =>
        {
            var array = element.FindAllBuildCache(TreeScope.TreeScope_Children, client.ControlView, client.StampRequest);
            var elements = new List<UiaElement>(array?.Length ?? 0);
            var withValue = false;
            for (var i = 0; i < (array?.Length ?? 0); i++)
            {
                var child = array!.GetElement(i);
                var read = ToElement(child);
                var password = CachedBool(child, UiaIds.IsPasswordProperty);
                read = read with { Stamp = StampOf(child) with { IsPassword = password } };
                withValue |= (read.Patterns & UiaPatterns.Value) != 0 && !password;
                elements.Add(read);
            }

            if (!withValue)
            {
                return WithUnreadValues(elements);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var values = element.FindAllBuildCache(TreeScope.TreeScope_Children, client.ValueCondition, client.ValueRequest);
            var hashes = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < (values?.Length ?? 0); i++)
            {
                var valued = values!.GetElement(i);
                // An empty value can come as null; the "not supported" object is a value that could not be read
                if (valued.GetCachedPropertyValue(UiaIds.RuntimeIdProperty) is int[] { Length: > 0 } runtimeId &&
                    valued.GetCachedPropertyValue(UiaIds.ValueValueProperty) is var value && value is string or null)
                {
                    hashes[string.Join('.', runtimeId)] = StringComparer.Ordinal.GetHashCode((string?)value ?? string.Empty);
                }
            }

            return WithUnreadValues(elements.Select(e =>
                e.RuntimeId is { Count: > 0 } id && hashes.TryGetValue(string.Join('.', id), out var hash)
                    ? e with { Stamp = e.Stamp! with { ValueHash = hash } }
                    : e).ToList());
        });
    }

    /// <summary><paramref name="elements"/>, each with a value but no hash of it stamped as not read in full, password fields aside.</summary>
    private static List<UiaElement> WithUnreadValues(List<UiaElement> elements) =>
        elements.Select(e => (e.Patterns & UiaPatterns.Value) != 0 && e.Stamp is { ValueHash: null, IsPassword: false } stamp
            ? e with { Stamp = stamp with { StatesRead = false } }
            : e).ToList();

    /// <summary>The Toggle, SelectionItem, ExpandCollapse and RangeValue states the stamp request cached, each null when not served.</summary>
    internal static ElementStamp StampOf(IUIAutomationElement element) => new(
        ToggleState: CachedInt(element, UiaIds.ToggleToggleStateProperty),
        IsSelected: element.GetCachedPropertyValue(UiaIds.SelectionItemIsSelectedProperty) as bool?,
        ExpandCollapseState: CachedInt(element, UiaIds.ExpandCollapseExpandCollapseStateProperty),
        RangeValue: element.GetCachedPropertyValue(UiaIds.RangeValueValueProperty) as double?);

    /// <inheritdoc />
    public IReadOnlyList<UiaElement> FindAll(IUiaNode root, UiaScope scope, UiaCondition condition, CancellationToken cancellationToken)
    {
        var element = Unwrap(root);
        ArgumentNullException.ThrowIfNull(condition);
        var client = Started();
        cancellationToken.ThrowIfCancellationRequested();
        var substring = HasSubstring(condition);
        if (substring && _substringRefused)
        {
            throw SubstringRefused(null);
        }

        try
        {
            return UiaComErrors.Run(() =>
            {
                var search = client.Automation.CreateAndCondition(client.ControlView, ToCondition(client.Automation, condition));
                IUIAutomationElementArray found;
                try
                {
                    found = element.FindAllBuildCache(ToTreeScope(scope), search, client.WalkRequest);
                }
                catch (ArgumentException ex) when (substring)
                {
                    // E_INVALIDARG for a search with a substring in it: a client that took the condition but not the search
                    throw SubstringRefused(ex);
                }

                return Elements(found);
            });
        }
        catch (UiaConditionNotSupportedException) when (substring)
        {
            _substringRefused = true;
            throw;
        }
    }

    /// <summary>Whether the condition has a substring condition anywhere in it.</summary>
    private static bool HasSubstring(UiaCondition condition) => condition switch
    {
        UiaPropertyContainsCondition => true,
        UiaAndCondition and => and.Conditions.Any(HasSubstring),
        UiaOrCondition or => or.Conditions.Any(HasSubstring),
        UiaNotCondition not => HasSubstring(not.Condition),
        _ => false
    };

    private static UiaConditionNotSupportedException SubstringRefused(Exception? cause) =>
        new("This system's UI Automation client cannot search for a substring (PropertyConditionFlags_MatchSubstring needs " +
            "Windows 10 1809 or later)" + (cause == null ? "." : $": {cause.Message}"));

    /// <inheritdoc />
    public UiaElementTree ReadSubtree(IUiaNode root, int maxElements)
    {
        var element = Unwrap(root);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxElements, 1);
        var client = Started();
        return UiaComErrors.Run(() =>
        {
            var cachedRoot = element.BuildUpdatedCache(client.SubtreeRequest);

            // Breadth first, so a cut keeps the levels nearest the root
            var rootChildren = new List<UiaElementTree>();
            var tree = new UiaElementTree(ToElement(cachedRoot), rootChildren);
            var count = 1;
            var pending = new Queue<(IUIAutomationElement Element, List<UiaElementTree> Children)>();
            pending.Enqueue((cachedRoot, rootChildren));
            while (pending.Count > 0 && count < maxElements)
            {
                var (parent, children) = pending.Dequeue();
                var cachedChildren = parent.GetCachedChildren();
                var length = cachedChildren?.Length ?? 0;
                for (var i = 0; i < length && count < maxElements; i++)
                {
                    var child = cachedChildren!.GetElement(i);
                    var grandchildren = new List<UiaElementTree>();
                    children.Add(new UiaElementTree(ToElement(child), grandchildren));
                    count++;
                    pending.Enqueue((child, grandchildren));
                }
            }

            return tree;
        });
    }

    /// <inheritdoc />
    public IReadOnlyList<int>? GetRuntimeId(IUiaNode node)
    {
        var element = Unwrap(node);
        Started();
        return UiaComErrors.Run(() => element.GetRuntimeId());
    }

    /// <inheritdoc />
    public bool AreSameElement(IUiaNode first, IUiaNode second)
    {
        var a = Unwrap(first);
        var b = Unwrap(second);
        var client = Started();
        return UiaComErrors.Run(() => client.Automation.CompareElements(a, b) != 0);
    }

    /// <inheritdoc />
    public TPattern? GetPattern<TPattern>(IUiaNode node) where TPattern : class, IUiaPattern
    {
        var element = Unwrap(node);
        Started();
        if (UiaIds.PatternId(typeof(TPattern)) is not { } patternId)
        {
            return null;
        }

        var pattern = UiaComErrors.Run(() => element.GetCurrentPattern(patternId));
        return pattern == null ? null : WrapPattern(typeof(TPattern), pattern) as TPattern;
    }

    /// <inheritdoc />
    public void SetFocus(IUiaNode node)
    {
        var element = Unwrap(node);
        Started();
        UiaComErrors.Run(element.SetFocus);
    }

    /// <inheritdoc />
    /// <remarks>
    /// IUIAutomation.AddStructureChangedEventHandler on the subtree, with no cache request; the client calls the handler on
    /// its own event threads. The connection and transaction timeouts bound the call as any other.
    /// </remarks>
    public IDisposable AddStructureChangedHandler(IUiaNode node, Action changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        var element = Unwrap(node);
        var client = Started();
        var handler = new StructureChangedHandler(changed);
        UiaComErrors.Run(() => client.Automation.AddStructureChangedEventHandler(element, TreeScope.TreeScope_Subtree, null, handler));
        return new HandlerRegistration(() =>
            UiaComErrors.Run(() => client.Automation.RemoveStructureChangedEventHandler(element, handler)));
    }

    /// <inheritdoc />
    /// <remarks>IUIAutomation.AddPropertyChangedEventHandler on the subtree, for the properties' ids, with no cache request.</remarks>
    public IDisposable AddPropertyChangedHandler(IUiaNode node, IReadOnlyCollection<UiaWatchedProperty> properties, Action changed)
    {
        ArgumentNullException.ThrowIfNull(properties);
        ArgumentNullException.ThrowIfNull(changed);
        var element = Unwrap(node);
        var client = Started();
        var handler = new PropertyChangedHandler(changed);
        var ids = properties.Select(PropertyId).ToArray();
        UiaComErrors.Run(() => client.Automation.AddPropertyChangedEventHandler(element, TreeScope.TreeScope_Subtree, null, handler, ids));
        return new HandlerRegistration(() =>
            UiaComErrors.Run(() => client.Automation.RemovePropertyChangedEventHandler(element, handler)));
    }

    private static int PropertyId(UiaWatchedProperty property) => property switch
    {
        UiaWatchedProperty.Name => UiaIds.NameProperty,
        UiaWatchedProperty.IsEnabled => UiaIds.IsEnabledProperty,
        UiaWatchedProperty.IsOffscreen => UiaIds.IsOffscreenProperty,
        UiaWatchedProperty.BoundingRectangle => UiaIds.BoundingRectangleProperty,
        UiaWatchedProperty.HasKeyboardFocus => UiaIds.HasKeyboardFocusProperty,
        UiaWatchedProperty.Value => UiaIds.ValueValueProperty,
        UiaWatchedProperty.ToggleState => UiaIds.ToggleToggleStateProperty,
        _ => throw new ArgumentOutOfRangeException(nameof(property), property, null)
    };

    /// <summary>
    /// Creates the CUIAutomation8 client, one thread at a time, in the multithreaded apartment: the worker threads that
    /// use it are MTA threads, and a client created on an STA thread would belong to that thread's apartment.
    /// </summary>
    private static IUIAutomation2 CreateComClient()
    {
        lock (ComCreationLock)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
            {
                return (IUIAutomation2)new CUIAutomation8Class();
            }

            IUIAutomation2? client = null;
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    client = (IUIAutomation2)new CUIAutomation8Class();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            })
            {
                IsBackground = true,
                Name = "UI Automation client"
            };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            thread.Join();
            return client ?? throw error ?? new InvalidOperationException("The UI Automation client was not created.");
        }
    }

    /// <summary>The client, created, configured and given its first call on first use.</summary>
    private Client Started()
    {
        if (_client is { } started)
        {
            return started;
        }

        lock (_startLock)
        {
            if (_client == null)
            {
                var automation = _createClient();
                automation.ConnectionTimeout = ConnectionTimeoutMs;
                automation.TransactionTimeout = TransactionTimeoutMs;
                TurnOffAutoSetFocus(automation);
                _client = UiaComErrors.Run(() => new Client(automation));
            }

            return _client;
        }
    }

    /// <summary>
    /// Turns off IUIAutomation6.AutoSetFocus (on by default), so a pattern action (Invoke, Toggle, SetValue, ...) does not
    /// first move keyboard focus to its element, which can bring a background window to the front and take the foreground
    /// from the user (roadmap M3.6). Pattern actions are meant to work on background windows; element_action's focus action
    /// and its keyboard path set focus on purpose, after verified activation. A client older than Windows 10 1809 has no
    /// IUIAutomation6 and keeps its behaviour.
    /// </summary>
    private static void TurnOffAutoSetFocus(IUIAutomation2 automation)
    {
        if (automation is IUIAutomation6 six)
        {
            try
            {
                six.AutoSetFocus = 0;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // Not supported by this client: pattern actions may move focus, as with the managed client
            }
        }
    }

    private static Node? Wrap(IUIAutomationElement? element) => element == null ? null : new Node(element);

    private static IUIAutomationElement Unwrap(IUiaNode node) =>
        node is Node own
            ? own.Element
            : throw new ArgumentException($"The node was not created by {nameof(Uia3Tree)}.", nameof(node));

    private static List<IUiaNode> Nodes(IUIAutomationElementArray? array)
    {
        var nodes = new List<IUiaNode>(array?.Length ?? 0);
        for (var i = 0; i < (array?.Length ?? 0); i++)
        {
            nodes.Add(new Node(array!.GetElement(i)));
        }

        return nodes;
    }

    private static List<UiaElement> Elements(IUIAutomationElementArray? array)
    {
        var elements = new List<UiaElement>(array?.Length ?? 0);
        for (var i = 0; i < (array?.Length ?? 0); i++)
        {
            elements.Add(ToElement(array!.GetElement(i)));
        }

        return elements;
    }

    /// <summary>An element whose walk properties were cached by the call that returned it.</summary>
    internal static UiaElement ToElement(IUIAutomationElement element)
    {
        var controlTypeId = CachedInt(element, UiaIds.ControlTypeProperty);
        var localized = CachedString(element, UiaIds.LocalizedControlTypeProperty);
        var controlType = controlTypeId is { } id
            ? UiaControlTypes.GetName(id, localized)
            : UiaControlTypes.GetName(null, localized);

        var properties = new UiaNodeProperties(
            Name: CachedString(element, UiaIds.NameProperty),
            ControlType: controlType,
            AutomationId: CachedString(element, UiaIds.AutomationIdProperty),
            Bounds: ToRect(element.GetCachedPropertyValue(UiaIds.BoundingRectangleProperty)),
            IsEnabled: CachedBool(element, UiaIds.IsEnabledProperty),
            IsOffscreen: CachedBool(element, UiaIds.IsOffscreenProperty),
            FrameworkId: CachedString(element, UiaIds.FrameworkIdProperty));

        return new UiaElement(
            new Node(element),
            properties,
            ClassName: CachedString(element, UiaIds.ClassNameProperty),
            IsKeyboardFocusable: CachedBool(element, UiaIds.IsKeyboardFocusableProperty),
            Patterns: CachedPatterns(element),
            RuntimeId: element.GetCachedPropertyValue(UiaIds.RuntimeIdProperty) as int[],
            ControlTypeId: controlTypeId,
            NativeWindowHandle: CachedInt(element, UiaIds.NativeWindowHandleProperty) ?? 0,
            ProcessId: CachedInt(element, UiaIds.ProcessIdProperty) ?? 0);
    }

    /// <summary>
    /// A BoundingRectangle value: four doubles (left, top, width, height). The COM client reports (0, 0, 0, 0) for an
    /// element without a rectangle, and a value it could not read as the "not supported" object; both become
    /// <see cref="UiaRect.Empty"/>.
    /// </summary>
    internal static UiaRect ToRect(object? value) =>
        value is double[] { Length: 4 } r && !(r[0] == 0 && r[1] == 0 && r[2] == 0 && r[3] == 0)
            ? new UiaRect(r[0], r[1], r[2], r[3])
            : UiaRect.Empty;

    private static UiaPatterns CachedPatterns(IUIAutomationElement element)
    {
        var patterns = UiaPatterns.None;
        foreach (var (property, pattern) in UiaIds.PatternAvailability)
        {
            if (element.GetCachedPropertyValue(property) is true)
            {
                patterns |= pattern;
            }
        }

        return patterns;
    }

    // A property the provider does not support reads as the client's "not supported" object, which none of these match
    private static string? CachedString(IUIAutomationElement element, int property) =>
        element.GetCachedPropertyValue(property) as string;

    private static bool CachedBool(IUIAutomationElement element, int property) =>
        element.GetCachedPropertyValue(property) is true;

    private static int? CachedInt(IUIAutomationElement element, int property) =>
        element.GetCachedPropertyValue(property) is int value ? value : null;

    private static TreeScope ToTreeScope(UiaScope scope) => scope switch
    {
        UiaScope.Children => TreeScope.TreeScope_Children,
        UiaScope.Descendants => TreeScope.TreeScope_Descendants,
        UiaScope.Subtree => TreeScope.TreeScope_Subtree,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown scope.")
    };

    /// <summary>The COM condition for a seam condition.</summary>
    internal static IUIAutomationCondition ToCondition(IUIAutomation2 automation, UiaCondition condition) => condition switch
    {
        UiaTrueCondition => automation.CreateTrueCondition(),
        UiaPropertyCondition property => property.IgnoreCase
            ? automation.CreatePropertyConditionEx(
                UiaIds.PropertyId(property.Property), PropertyValue(property.Property, property.Value),
                PropertyConditionFlags.PropertyConditionFlags_IgnoreCase)
            : automation.CreatePropertyCondition(UiaIds.PropertyId(property.Property), PropertyValue(property.Property, property.Value)),
        UiaPropertyContainsCondition contains => SubstringCondition(automation, contains),
        UiaAndCondition and => and.Conditions.Select(c => ToCondition(automation, c)).Aggregate(automation.CreateAndCondition),
        UiaOrCondition or => or.Conditions.Select(c => ToCondition(automation, c)).Aggregate(automation.CreateOrCondition),
        UiaNotCondition not => automation.CreateNotCondition(ToCondition(automation, not.Condition)),
        _ => throw new ArgumentException($"Unknown condition {condition.GetType().Name}.", nameof(condition))
    };

    /// <summary>
    /// A substring condition (roadmap M3.F12): PropertyConditionFlags_MatchSubstring, with IgnoreCase when asked.
    /// </summary>
    /// <exception cref="UiaConditionNotSupportedException">The client does not know the flag (E_INVALIDARG: Windows before 10
    /// 1809).</exception>
    private static IUIAutomationCondition SubstringCondition(IUIAutomation2 automation, UiaPropertyContainsCondition contains)
    {
        var flags = PropertyConditionFlags.PropertyConditionFlags_MatchSubstring;
        if (contains.IgnoreCase)
        {
            flags |= PropertyConditionFlags.PropertyConditionFlags_IgnoreCase;
        }

        try
        {
            return automation.CreatePropertyConditionEx(UiaIds.PropertyId(contains.Property), contains.Value, flags);
        }
        catch (ArgumentException ex)
        {
            throw SubstringRefused(ex);
        }
    }

    /// <summary>
    /// A condition value as the COM client compares it: a control type name becomes its id, and a runtime id an int array
    /// (a SAFEARRAY of VT_I4, as GetRuntimeId returns it).
    /// </summary>
    private static object PropertyValue(UiaProperty property, object value) => property switch
    {
        UiaProperty.ControlType => UiaControlTypes.GetId((string)value) ??
                                   throw new ArgumentException($"'{value}' is not a control type name.", nameof(value)),
        UiaProperty.RuntimeId => ((IReadOnlyList<int>)value).ToArray(),
        _ => value
    };

    /// <summary>
    /// The wrapper of the pattern <paramref name="type"/> asks for, over the COM pattern object, or null when the object
    /// is not of that pattern. Chosen by the requested type, not by what the object answers QueryInterface for: a table
    /// pattern object is often a grid pattern object too.
    /// </summary>
    private static IUiaPattern? WrapPattern(Type type, object pattern) => type switch
    {
        _ when type == typeof(IUiaInvokePattern) => pattern is IUIAutomationInvokePattern p ? new InvokePattern(p) : null,
        _ when type == typeof(IUiaTogglePattern) => pattern is IUIAutomationTogglePattern p ? new TogglePattern(p) : null,
        _ when type == typeof(IUiaValuePattern) => pattern is IUIAutomationValuePattern p ? new ValuePattern(p) : null,
        _ when type == typeof(IUiaExpandCollapsePattern) =>
            pattern is IUIAutomationExpandCollapsePattern p ? new ExpandCollapsePattern(p) : null,
        _ when type == typeof(IUiaSelectionItemPattern) =>
            pattern is IUIAutomationSelectionItemPattern p ? new SelectionItemPattern(p) : null,
        _ when type == typeof(IUiaScrollItemPattern) => pattern is IUIAutomationScrollItemPattern p ? new ScrollItemPattern(p) : null,
        _ when type == typeof(IUiaScrollPattern) => pattern is IUIAutomationScrollPattern p ? new ScrollPattern(p) : null,
        _ when type == typeof(IUiaRangeValuePattern) => pattern is IUIAutomationRangeValuePattern p ? new RangeValuePattern(p) : null,
        _ when type == typeof(IUiaWindowPattern) => pattern is IUIAutomationWindowPattern p ? new WindowPattern(p) : null,
        _ when type == typeof(IUiaTextPattern) => pattern is IUIAutomationTextPattern p ? new TextPattern(p) : null,
        _ when type == typeof(IUiaGridPattern) => pattern is IUIAutomationGridPattern p ? new GridPattern(p) : null,
        _ when type == typeof(IUiaGridItemPattern) => pattern is IUIAutomationGridItemPattern p ? new GridItemPattern(p) : null,
        _ when type == typeof(IUiaTablePattern) => pattern is IUIAutomationTablePattern p ? new TablePattern(p) : null,
        _ when type == typeof(IUiaItemContainerPattern) =>
            pattern is IUIAutomationItemContainerPattern p ? new ItemContainerPattern(p) : null,
        _ when type == typeof(IUiaVirtualizedItemPattern) =>
            pattern is IUIAutomationVirtualizedItemPattern p ? new VirtualizedItemPattern(p) : null,
        _ when type == typeof(IUiaLegacyIAccessiblePattern) =>
            pattern is IUIAutomationLegacyIAccessiblePattern p ? new LegacyIAccessiblePattern(p) : null,
        _ => null
    };

    /// <summary>The created client and the objects every call shares.</summary>
    private sealed class Client
    {
        public Client(IUIAutomation2 automation)
        {
            Automation = automation;

            // The first call: if UI Automation cannot be used, creating the client fails here
            Root = automation.GetRootElement();
            ControlView = automation.ControlViewCondition;
            ControlViewWalker = automation.ControlViewWalker;

            int[] walkProperties =
            [
                UiaIds.NameProperty, UiaIds.ControlTypeProperty, UiaIds.LocalizedControlTypeProperty,
                UiaIds.AutomationIdProperty, UiaIds.ClassNameProperty, UiaIds.BoundingRectangleProperty,
                UiaIds.IsEnabledProperty, UiaIds.IsOffscreenProperty, UiaIds.IsKeyboardFocusableProperty,
                UiaIds.RuntimeIdProperty, UiaIds.FrameworkIdProperty, UiaIds.NativeWindowHandleProperty,
                UiaIds.ProcessIdProperty, .. UiaIds.PatternAvailability.Select(p => p.Property)
            ];
            WalkRequest = Request(walkProperties);
            SubtreeRequest = Request(walkProperties);
            SubtreeRequest.TreeScope = TreeScope.TreeScope_Subtree;
            InteractionRequest = Request(
            [
                UiaIds.IsKeyboardFocusableProperty, UiaIds.HasKeyboardFocusProperty,
                .. UiaIds.PatternAvailability.Select(p => p.Property)
            ]);
            IdentityRequest = Request(
            [
                UiaIds.ClassNameProperty, UiaIds.FrameworkIdProperty, UiaIds.ProcessIdProperty,
                UiaIds.NativeWindowHandleProperty, UiaIds.IsPasswordProperty
            ]);
            DescriptionRequest = Request(
            [
                UiaIds.HelpTextProperty, UiaIds.AccessKeyProperty, UiaIds.AcceleratorKeyProperty,
                UiaIds.LocalizedControlTypeProperty
            ]);
            PlaceholderRequest = Request(PlaceholderProperties);

            // Made the first time a comparison read asks, so every other read costs what it did
            _stampRequest = new Lazy<IUIAutomationCacheRequest>(() => Request(
            [
                .. walkProperties, UiaIds.IsPasswordProperty, UiaIds.ToggleToggleStateProperty,
                UiaIds.SelectionItemIsSelectedProperty, UiaIds.ExpandCollapseExpandCollapseStateProperty,
                UiaIds.RangeValueValueProperty
            ]));
            _valueRequest = new Lazy<IUIAutomationCacheRequest>(() => Request([UiaIds.RuntimeIdProperty, UiaIds.ValueValueProperty]));
            _valueCondition = new Lazy<IUIAutomationCondition>(() => automation.CreateAndCondition(
                automation.CreateAndCondition(ControlView,
                    automation.CreatePropertyCondition(UiaIds.IsValuePatternAvailableProperty, true)),
                automation.CreatePropertyCondition(UiaIds.IsPasswordProperty, false)));
        }

        private readonly Lazy<IUIAutomationCacheRequest> _stampRequest;
        private readonly Lazy<IUIAutomationCacheRequest> _valueRequest;
        private readonly Lazy<IUIAutomationCondition> _valueCondition;

        /// <summary>The walk's properties, the password flag and the states observe 'changes' compares.</summary>
        public IUIAutomationCacheRequest StampRequest => _stampRequest.Value;

        /// <summary>The runtime id and the Value pattern's value, for <see cref="ValueCondition"/>'s elements only.</summary>
        public IUIAutomationCacheRequest ValueRequest => _valueRequest.Value;

        /// <summary>The control view's elements with a Value pattern that are no password field.</summary>
        public IUIAutomationCondition ValueCondition => _valueCondition.Value;

        public IUIAutomation2 Automation { get; }

        public IUIAutomationElement Root { get; }

        public IUIAutomationCondition ControlView { get; }

        public IUIAutomationTreeWalker ControlViewWalker { get; }

        /// <summary>The walk's properties (UiaElement) of the element itself.</summary>
        public IUIAutomationCacheRequest WalkRequest { get; }

        /// <summary>The walk's properties of the element and its whole subtree.</summary>
        public IUIAutomationCacheRequest SubtreeRequest { get; }

        /// <summary>Focusability, focus and the pattern availability.</summary>
        public IUIAutomationCacheRequest InteractionRequest { get; }

        /// <summary>Class, framework, process, window handle and the password flag.</summary>
        public IUIAutomationCacheRequest IdentityRequest { get; }

        /// <summary>Help text, access and accelerator keys and the localized control type.</summary>
        public IUIAutomationCacheRequest DescriptionRequest { get; }

        /// <summary>What an item its list has not realized usually serves (<see cref="PlaceholderProperties"/>).</summary>
        public IUIAutomationCacheRequest PlaceholderRequest { get; }

        private IUIAutomationCacheRequest Request(IEnumerable<int> properties)
        {
            var request = Automation.CreateCacheRequest();
            foreach (var property in properties)
            {
                request.AddProperty(property);
            }

            request.TreeScope = TreeScope.TreeScope_Element;
            request.TreeFilter = ControlView;
            request.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full;
            return request;
        }
    }

    private sealed class Node(IUIAutomationElement element) : IUiaNode
    {
        public IUIAutomationElement Element { get; } = element;
    }

    /// <summary>
    /// A StructureChanged handler: on the client's event threads it only calls <paramref name="changed"/>, which only
    /// signals, and lets nothing escape to the client.
    /// </summary>
    private sealed class StructureChangedHandler(Action changed) : IUIAutomationStructureChangedEventHandler
    {
        public void HandleStructureChangedEvent(IUIAutomationElement sender, StructureChangeType changeType, int[] runtimeId) =>
            HandlerRegistration.Signal(changed);
    }

    /// <summary>A PropertyChanged handler, as <see cref="StructureChangedHandler"/>.</summary>
    private sealed class PropertyChangedHandler(Action changed) : IUIAutomationPropertyChangedEventHandler
    {
        public void HandlePropertyChangedEvent(IUIAutomationElement sender, int propertyId, object newValue) =>
            HandlerRegistration.Signal(changed);
    }

    /// <summary>An added handler; disposing it removes the handler, once.</summary>
    private sealed class HandlerRegistration(Action remove) : IDisposable
    {
        private int _removed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _removed, 1) == 0)
            {
                remove();
            }
        }

        /// <summary>Calls a handler's callback; nothing may reach UI Automation's event thread.</summary>
        public static void Signal(Action changed)
        {
            try
            {
                changed();
            }
            catch (Exception)
            {
                // The callback only signals a wait; the client must never see its failure
            }
        }
    }

    private sealed class InvokePattern(IUIAutomationInvokePattern pattern) : IUiaInvokePattern
    {
        public void Invoke() => UiaComErrors.Run(pattern.Invoke);
    }

    private sealed class TogglePattern(IUIAutomationTogglePattern pattern) : IUiaTogglePattern
    {
        public UiaToggleState ToggleState => UiaComErrors.Run(() => (UiaToggleState)(int)pattern.CurrentToggleState);

        public void Toggle() => UiaComErrors.Run(pattern.Toggle);
    }

    private sealed class ValuePattern(IUIAutomationValuePattern pattern) : IUiaValuePattern
    {
        public string? Value => UiaComErrors.Run(() => pattern.CurrentValue);

        public bool IsReadOnly => UiaComErrors.Run(() => pattern.CurrentIsReadOnly != 0);

        public void SetValue(string value) => UiaComErrors.Run(() => pattern.SetValue(value));
    }

    private sealed class ExpandCollapsePattern(IUIAutomationExpandCollapsePattern pattern) : IUiaExpandCollapsePattern
    {
        public UiaExpandCollapseState ExpandCollapseState =>
            UiaComErrors.Run(() => (UiaExpandCollapseState)(int)pattern.CurrentExpandCollapseState);

        public void Expand() => UiaComErrors.Run(pattern.Expand);

        public void Collapse() => UiaComErrors.Run(pattern.Collapse);
    }

    private sealed class SelectionItemPattern(IUIAutomationSelectionItemPattern pattern) : IUiaSelectionItemPattern
    {
        public bool IsSelected => UiaComErrors.Run(() => pattern.CurrentIsSelected != 0);

        public void Select() => UiaComErrors.Run(pattern.Select);

        public void AddToSelection() => UiaComErrors.Run(pattern.AddToSelection);

        public void RemoveFromSelection() => UiaComErrors.Run(pattern.RemoveFromSelection);
    }

    private sealed class ScrollItemPattern(IUIAutomationScrollItemPattern pattern) : IUiaScrollItemPattern
    {
        public void ScrollIntoView() => UiaComErrors.Run(pattern.ScrollIntoView);
    }

    private sealed class ScrollPattern(IUIAutomationScrollPattern pattern) : IUiaScrollPattern
    {
        public UiaScrollState State => UiaComErrors.Run(() => new UiaScrollState(
            pattern.CurrentHorizontalScrollPercent,
            pattern.CurrentVerticalScrollPercent,
            pattern.CurrentHorizontalViewSize,
            pattern.CurrentVerticalViewSize,
            pattern.CurrentHorizontallyScrollable != 0,
            pattern.CurrentVerticallyScrollable != 0));

        public void Scroll(UiaScrollAmount horizontal, UiaScrollAmount vertical) =>
            UiaComErrors.Run(() => pattern.Scroll((ScrollAmount)(int)horizontal, (ScrollAmount)(int)vertical));

        public void SetScrollPercent(double horizontalPercent, double verticalPercent) =>
            UiaComErrors.Run(() => pattern.SetScrollPercent(horizontalPercent, verticalPercent));
    }

    private sealed class RangeValuePattern(IUIAutomationRangeValuePattern pattern) : IUiaRangeValuePattern
    {
        public UiaRangeValueState State => UiaComErrors.Run(() => new UiaRangeValueState(
            pattern.CurrentValue,
            pattern.CurrentMinimum,
            pattern.CurrentMaximum,
            pattern.CurrentSmallChange,
            pattern.CurrentLargeChange,
            pattern.CurrentIsReadOnly != 0));

        public void SetValue(double value) => UiaComErrors.Run(() => pattern.SetValue(value));
    }

    private sealed class WindowPattern(IUIAutomationWindowPattern pattern) : IUiaWindowPattern
    {
        public UiaWindowState State => UiaComErrors.Run(() => new UiaWindowState(
            pattern.CurrentIsModal != 0,
            pattern.CurrentIsTopmost != 0,
            pattern.CurrentCanMaximize != 0,
            pattern.CurrentCanMinimize != 0,
            (UiaWindowVisualState)(int)pattern.CurrentWindowVisualState,
            (UiaWindowInteractionState)(int)pattern.CurrentWindowInteractionState));

        public void SetVisualState(UiaWindowVisualState state) =>
            UiaComErrors.Run(() => pattern.SetWindowVisualState((WindowVisualState)(int)state));

        public void Close() => UiaComErrors.Run(pattern.Close);

        public bool WaitForInputIdle(int milliseconds) => UiaComErrors.Run(() => pattern.WaitForInputIdle(milliseconds) != 0);
    }

    private sealed class TextPattern(IUIAutomationTextPattern pattern) : IUiaTextPattern
    {
        public string GetText(int maxLength) => UiaComErrors.Run(() => pattern.DocumentRange.GetText(maxLength) ?? string.Empty);

        public string GetSelectedText(int maxLength) => UiaComErrors.Run(() =>
        {
            var ranges = pattern.GetSelection();
            var texts = new List<string>();
            for (var i = 0; i < (ranges?.Length ?? 0); i++)
            {
                texts.Add(ranges!.GetElement(i).GetText(maxLength) ?? string.Empty);
            }

            var text = string.Join("\n", texts);
            return maxLength >= 0 && text.Length > maxLength ? text[..maxLength] : text;
        });

        // DocumentRange is a new range each time: moving its endpoints changes nothing in the document
        public UiaTextPage GetTextPage(int offset, int maxLength) =>
            UiaComErrors.Run(() => new TextPageReader(pattern.DocumentRange).Read(offset, maxLength));
    }

    /// <summary>The page reader of both engines over a COM text range.</summary>
    private sealed class TextPageReader(IUIAutomationTextRange range) : UiaTextPageReader
    {
        protected override int MoveStart(int count) =>
            range.MoveEndpointByUnit(TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start, TextUnit.TextUnit_Character, count);

        protected override void Collapse() => range.MoveEndpointByRange(
            TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, range, TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start);

        protected override int MoveEnd(int count) =>
            range.MoveEndpointByUnit(TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, TextUnit.TextUnit_Character, count);

        protected override string GetText(int maxLength) => range.GetText(maxLength) ?? string.Empty;

        protected override bool HasCharacterAfterEnd() =>
            range.Clone().MoveEndpointByUnit(TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, TextUnit.TextUnit_Character, 1) > 0;
    }

    private sealed class GridPattern(IUIAutomationGridPattern pattern) : IUiaGridPattern
    {
        public int RowCount => UiaComErrors.Run(() => pattern.CurrentRowCount);

        public int ColumnCount => UiaComErrors.Run(() => pattern.CurrentColumnCount);

        public IUiaNode? GetItem(int row, int column) => UiaComErrors.Run(() => Wrap(pattern.GetItem(row, column)));
    }

    private sealed class GridItemPattern(IUIAutomationGridItemPattern pattern) : IUiaGridItemPattern
    {
        public int Row => UiaComErrors.Run(() => pattern.CurrentRow);

        public int Column => UiaComErrors.Run(() => pattern.CurrentColumn);

        public int RowSpan => UiaComErrors.Run(() => pattern.CurrentRowSpan);

        public int ColumnSpan => UiaComErrors.Run(() => pattern.CurrentColumnSpan);
    }

    private sealed class TablePattern(IUIAutomationTablePattern pattern) : IUiaTablePattern
    {
        public UiaRowOrColumnMajor RowOrColumnMajor =>
            UiaComErrors.Run(() => (UiaRowOrColumnMajor)(int)pattern.CurrentRowOrColumnMajor);

        public IReadOnlyList<IUiaNode> GetColumnHeaders() => UiaComErrors.Run(() => Nodes(pattern.GetCurrentColumnHeaders()));

        public IReadOnlyList<IUiaNode> GetRowHeaders() => UiaComErrors.Run(() => Nodes(pattern.GetCurrentRowHeaders()));
    }

    private sealed class ItemContainerPattern(IUIAutomationItemContainerPattern pattern) : IUiaItemContainerPattern
    {
        public IUiaNode? FindItemByProperty(IUiaNode? startAfter, UiaProperty? property, object? value)
        {
            var start = startAfter == null ? null : Unwrap(startAfter);
            var propertyId = property is { } p ? UiaIds.PropertyId(p) : 0;
            var compared = property is { } q && value != null ? PropertyValue(q, value) : value;
            return UiaComErrors.Run(() => Wrap(pattern.FindItemByProperty(start!, propertyId, compared!)));
        }
    }

    private sealed class VirtualizedItemPattern(IUIAutomationVirtualizedItemPattern pattern) : IUiaVirtualizedItemPattern
    {
        public void Realize() => UiaComErrors.Run(pattern.Realize);
    }

    private sealed class LegacyIAccessiblePattern(IUIAutomationLegacyIAccessiblePattern pattern) : IUiaLegacyIAccessiblePattern
    {
        public string? DefaultAction => UiaComErrors.Run(() => pattern.CurrentDefaultAction);

        public void DoDefaultAction() => UiaComErrors.Run(pattern.DoDefaultAction);
    }
}
