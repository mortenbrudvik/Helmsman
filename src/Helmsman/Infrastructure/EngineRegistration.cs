using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Helmsman.Models;
using Helmsman.Services;
using Helmsman.Services.Interfaces;

namespace Helmsman.Infrastructure;

/// <summary>
/// What an app that hosts the engine in its own process decides. An option left unset (null) is the built-in default, the
/// value helmsman.exe has when no variable is set; with <see cref="ReadEnvironment"/> it is read from the HELMSMAN_* variable
/// (or its WAM_* name) instead, as helmsman.exe reads it. An option that is set always wins over the variable.
/// </summary>
/// <param name="AuditFolder">The folder for the audit log's daily .jsonl files.</param>
public sealed record HelmsmanEngineOptions(string AuditFolder)
{
    /// <summary>What <see cref="SettingsSource"/> is unless the app names its own settings.</summary>
    public const string DefaultSettingsSource = "engine options";

    /// <summary>
    /// The folder for saved layouts, or null for the default (%LOCALAPPDATA%\Helmsman\layouts, or HELMSMAN_LAYOUTS_PATH with
    /// <see cref="ReadEnvironment"/>; <see cref="LayoutStorageOptions.FromEnvironment"/>).
    /// </summary>
    public string? LayoutsFolder { get; init; }

    /// <summary>
    /// True: settings left unset here are read from the HELMSMAN_* variables (and their WAM_* names from before release
    /// 4.0.0), as helmsman.exe reads them, and get_server_info warns about the old names. False (the default): no variable is
    /// read, so the variables a user set for helmsman.exe do not reconfigure the app, and every unset option is the built-in
    /// default.
    /// </summary>
    public bool ReadEnvironment { get; init; }

    /// <summary>
    /// What get_server_info, get_control_status and the log at start report as the source of a setting given here (the
    /// deny list, the destructive chords, takeover detection, the UI Automation engine; the pause hotkey reports the source
    /// given to <see cref="PauseHotkeyOptions.ForChord(string, string?)"/> or <see cref="PauseHotkeyOptions.Off"/>), and what
    /// a refusal by the deny list names: the app's own name for its settings, such as "Glimt settings". Default
    /// <see cref="DefaultSettingsSource"/>.
    /// </summary>
    public string SettingsSource { get; init; } = DefaultSettingsSource;

    /// <summary>
    /// Takeover detection's mode (<see cref="TakeoverOptions"/>): off, warn or stop. Null: off, or HELMSMAN_TAKEOVER_DETECTION
    /// with <see cref="ReadEnvironment"/>.
    /// </summary>
    public TakeoverMode? TakeoverDetection { get; init; }

    /// <summary>
    /// The pause hotkey: <see cref="PauseHotkeyOptions.ForChord(string, string?)"/> or <see cref="PauseHotkeyOptions.Off"/>,
    /// used as given (with the source given there). Null: Ctrl+Alt+Shift+Pause, or HELMSMAN_PAUSE_HOTKEY with
    /// <see cref="ReadEnvironment"/>.
    /// </summary>
    public PauseHotkeyOptions? PauseHotkey { get; init; }

    /// <summary>
    /// The send_keys chords that need an explicit target window (DestructiveChordNeedsTarget), each one chord in send_keys
    /// syntax (<c>%{F4}</c>, <c>^w</c>); add <see cref="InputGuardOptions.DefaultDestructiveChords"/> to keep the defaults. An
    /// empty list turns the rule off. Null: the default list, or HELMSMAN_DESTRUCTIVE_CHORDS with <see cref="ReadEnvironment"/>.
    /// </summary>
    public IReadOnlyList<string>? DestructiveChords { get; init; }

    /// <summary>
    /// True: get_clipboard returns what the user or another app copied without asking (<see cref="ClipboardOptions"/>). Null:
    /// false, or HELMSMAN_ALLOW_USER_CLIPBOARD with <see cref="ReadEnvironment"/>.
    /// </summary>
    public bool? AllowUserClipboard { get; init; }

    /// <summary>
    /// More URI schemes launch_application opens, each a scheme name ("vscode"), besides the built-in ones
    /// (<see cref="ProtocolAllowlist.For"/>). Null: none, or HELMSMAN_ALLOWED_PROTOCOLS with <see cref="ReadEnvironment"/>.
    /// </summary>
    public IReadOnlyList<string>? AllowedProtocols { get; init; }

    /// <summary>
    /// The UI Automation engine of the element tools (<see cref="UiaEngineOptions"/>). Null: uia3, or HELMSMAN_UIA_ENGINE with
    /// <see cref="ReadEnvironment"/>.
    /// </summary>
    public UiaEngine? UiaEngine { get; init; }

    /// <summary>
    /// True: the UIA3 provider narrows a find_ui_elements search with nameMatch contains (<see cref="ProviderContainsOptions"/>).
    /// Null: false, or HELMSMAN_UIA_PROVIDER_CONTAINS with <see cref="ReadEnvironment"/>.
    /// </summary>
    public bool? UiaProviderContains { get; init; }

    /// <summary>
    /// The denied process names (image names, with or without a folder or ".exe"), read at every target policy check, so a
    /// change the app makes applies at the next check. Taken as given: no "default" or "none" keyword; an empty list is no deny
    /// list, and <see cref="TargetPolicySettings.DefaultDeniedProcesses"/> keeps the defaults (and with them the refusal of
    /// Windows' "Open File - Security Warning" prompt). A function that throws, or returns null or a blank name, keeps the last
    /// list read (the default list before the first) and logs a warning (<see cref="LiveTargetPolicy"/>). Null: the default
    /// list, or HELMSMAN_DENY_PROCESSES with <see cref="ReadEnvironment"/>.
    /// </summary>
    public Func<IReadOnlyList<string>>? DeniedProcesses { get; init; }

    /// <summary>
    /// The only process names the agent may act on (the deny list still wins); an empty list allows none. Null: no allow list,
    /// or HELMSMAN_ALLOW_PROCESSES with <see cref="ReadEnvironment"/>.
    /// </summary>
    public IReadOnlyList<string>? AllowedProcesses { get; init; }
}

/// <summary>One registration call for an app that embeds the engine.</summary>
public static class EngineRegistration
{
    /// <summary>
    /// Registers every service and tool class, with the host guard limited to the app's own process
    /// (<see cref="HostGuardMode.OwnProcessOnly"/>), the audit log (and optionally the layouts) in the app's folders, and the
    /// settings <paramref name="options"/> gives. The tools can be served by the app's own in-process MCP server with
    /// <c>AddHelmsmanTools</c>, which takes the toolsets to serve (<see cref="ToolsetSelection.For"/>,
    /// <see cref="ToolsetSelection.Only"/>).
    /// </summary>
    /// <remarks>
    /// <para>The engine reads no environment variable unless <see cref="HelmsmanEngineOptions.ReadEnvironment"/> is true: a
    /// HELMSMAN_* (or WAM_*) variable a user set for helmsman.exe does not reconfigure the app, its safety settings included.
    /// An option left unset is the built-in default; with ReadEnvironment it is read from its variable, and an option that is
    /// set wins over the variable. Each option type is registered once, and a registration the app adds after this call (its
    /// own <see cref="ITargetPolicy"/> or <see cref="TakeoverOptions"/>, say) wins over the engine's, as the last registration
    /// does. The toolsets are not an option: the app passes them to <c>AddHelmsmanTools</c>.</para>
    /// <para>The pause hotkey, the pause shared with the other engines on the desktop and the release of held input on exit
    /// start in the engine's hosted services: run them in a started Generic Host (<c>StartAsync</c> or <c>RunAsync</c>), or
    /// start every registered <c>IHostedService</c> yourself; a provider that is only built leaves them off.</para>
    /// <para>Tool calls made through an MCP server built with <c>AddHelmsmanTools</c> (an in-process server counts) are audited
    /// and gated by its call filters. A service the app calls directly is audited, and run inside the input gate when it asks
    /// (holdInputGate, for IForegroundService, IApplicationLauncher and the window services, which do not take the gate
    /// themselves), only through <see cref="IEngineCalls.RunAsync"/>; a bare direct call is neither. Its arguments are
    /// summarized as a tool's: a string under a name the log keeps (<see cref="AuditRecord.NamedStringArguments"/>) is written as
    /// it is, so pass text under <c>text</c> or <c>value</c>, or only its length. The refusal of undeclared arguments and the
    /// error results stay MCP-only.</para>
    /// </remarks>
    /// <example>
    /// <code>
    /// services.AddHelmsmanEngine(new HelmsmanEngineOptions(auditFolder)
    /// {
    ///     SettingsSource = "MyApp settings",
    ///     TakeoverDetection = TakeoverMode.Warn,
    ///     PauseHotkey = PauseHotkeyOptions.ForChord("Ctrl+Alt+F12", "MyApp settings"),
    ///     DeniedProcesses = () => [.. TargetPolicySettings.DefaultDeniedProcesses, .. settings.BlockedApps],
    /// });
    /// services.AddMcpServer().AddHelmsmanTools(ToolsetSelection.Only(["get_server_info", "find_windows", "focus_window"]));
    ///
    /// // A direct call of IForegroundService through IEngineCalls (both resolved from the provider), audited and inside the gate
    /// var focused = await calls.RunAsync("focus_window", new { windowHandle = window },
    ///     _ => Task.FromResult(foreground.EnsureForeground(window)), cancellationToken,
    ///     holdInputGate: true, outcome: o => new EngineCallOutcome(o.IsForeground, o.ErrorCode.ToString()));
    /// </code>
    /// </example>
    /// <exception cref="ArgumentException">
    /// An option holds a value the engine cannot use: a destructive chord that is not one chord, a blocked or invalid URI
    /// scheme, a blank allowed process name, an undefined takeover mode or UI Automation engine, or a blank
    /// <see cref="HelmsmanEngineOptions.SettingsSource"/> or <see cref="HelmsmanEngineOptions.AuditFolder"/>.
    /// </exception>
    public static IServiceCollection AddHelmsmanEngine(this IServiceCollection services, HelmsmanEngineOptions options) =>
        services.AddHelmsmanEngine(options, environment: null);

    /// <summary>
    /// <see cref="AddHelmsmanEngine(IServiceCollection, HelmsmanEngineOptions)"/>, reading the variables through
    /// <paramref name="environment"/> (null: the process environment) when <see cref="HelmsmanEngineOptions.ReadEnvironment"/>
    /// is true; it is never called when ReadEnvironment is false. Tests pass a reader to set variables without touching the process.
    /// </summary>
    /// <exception cref="ArgumentException">As for <see cref="AddHelmsmanEngine(IServiceCollection, HelmsmanEngineOptions)"/>.</exception>
    public static IServiceCollection AddHelmsmanEngine(
        this IServiceCollection services, HelmsmanEngineOptions options, Func<string, string?>? environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.AuditFolder);
        if (string.IsNullOrWhiteSpace(options.SettingsSource))
        {
            throw new ArgumentException("SettingsSource must name where the settings come from.", nameof(options));
        }

        var source = options.SettingsSource;
        var reader = options.ReadEnvironment ? environment : NoEnvironment;

        // Every value is checked before anything is registered: code that configures the engine fails at once
        var takeover = options.TakeoverDetection is { } mode ? TakeoverOptions.For(mode, source) : null;
        var destructiveChords = options.DestructiveChords is { } chords ? InputGuardOptions.ForChords(chords, source) : null;
        var protocols = options.AllowedProtocols is { } schemes ? ProtocolAllowlist.For(schemes) : null;
        if (options.UiaEngine is { } uiaEngine && !Enum.IsDefined(uiaEngine))
        {
            throw new ArgumentException($"{uiaEngine} is not a UI Automation engine (Uia3 or Uia2).", nameof(options));
        }

        var allowed = options.AllowedProcesses is { } allowList ? CheckedNames(allowList, nameof(options.AllowedProcesses)) : null;

        // Before AddHelmsmanServices: its TryAdd leaves this registration in place
        services.AddSingleton(new HostGuardOptions(HostGuardMode.OwnProcessOnly));
        Func<LayoutStorageOptions>? layouts = string.IsNullOrWhiteSpace(options.LayoutsFolder)
            ? null
            : () => LayoutStorageOptions.ForPath(options.LayoutsFolder);
        services.AddHelmsmanServices(layouts, () => AuditLogOptions.ForFolder(options.AuditFolder), reader);

        // One registration per option type, the explicit value in place of the one read from the variable (or the default)
        if (takeover != null)
        {
            services.Replace(ServiceDescriptor.Singleton(takeover));
        }

        if (options.PauseHotkey is { } hotkey)
        {
            services.Replace(ServiceDescriptor.Singleton(hotkey));
        }

        if (destructiveChords != null)
        {
            services.Replace(ServiceDescriptor.Singleton(destructiveChords));
        }

        if (options.AllowUserClipboard is { } userClipboard)
        {
            services.Replace(ServiceDescriptor.Singleton(new ClipboardOptions(userClipboard)));
        }

        if (protocols != null)
        {
            services.Replace(ServiceDescriptor.Singleton(protocols));
        }

        if (options.UiaEngine is { } engine)
        {
            services.Replace(ServiceDescriptor.Singleton(new UiaEngineOptions(engine, source)));
        }

        if (options.UiaProviderContains is { } providerContains)
        {
            services.Replace(ServiceDescriptor.Singleton(new ProviderContainsOptions(providerContains)));
        }

        if (options.DeniedProcesses != null || allowed != null)
        {
            var denied = options.DeniedProcesses;
            services.Replace(ServiceDescriptor.Singleton<ITargetPolicy>(sp =>
            {
                // The variables (with ReadEnvironment) are read once, as helmsman.exe reads them; the app's lists at every check
                var fromVariables = TargetPolicySettings.FromEnvironment(reader);
                return new LiveTargetPolicy(
                    () => Settings(fromVariables, denied, allowed, source),
                    sp.GetRequiredService<INativeWindowWrapper>(),
                    sp.GetService<ILogger<LiveTargetPolicy>>());
            }));
        }

        if (options.ReadEnvironment)
        {
            // The old names get_server_info warns about, without those of the settings given here, which no variable decides
            var overridden = OverriddenSettings(options);
            services.Replace(ServiceDescriptor.Singleton<OldSettingNames>(_ =>
            {
                var found = SettingNames.FindOld(reader);
                return new OldSettingNames(
                    found.ReadInstead.Where(name => !overridden.Contains(NewNameOf(name))).ToList(),
                    found.Ignored.Where(name => !overridden.Contains(NewNameOf(name))).ToList());
            }));
        }

        return services;
    }

    /// <summary>The engine's environment when <see cref="HelmsmanEngineOptions.ReadEnvironment"/> is false: no variable is set.</summary>
    private static string? NoEnvironment(string name) => null;

    /// <summary>The target policy's settings now: the variables' (or the defaults), with the app's lists in their place.</summary>
    private static TargetPolicySettings Settings(
        TargetPolicySettings fromVariables, Func<IReadOnlyList<string>>? denied, IReadOnlyList<string>? allowed, string source)
    {
        var settings = fromVariables;
        if (denied != null)
        {
            var names = denied() ?? throw new InvalidOperationException("DeniedProcesses returned null.");
            settings = settings with { DeniedProcesses = CheckedNames(names, nameof(HelmsmanEngineOptions.DeniedProcesses)), DenyListSource = source };
        }

        if (allowed != null)
        {
            settings = settings with { AllowedProcesses = allowed };
        }

        return settings;
    }

    /// <summary>The names as given, after checking that none is blank.</summary>
    private static IReadOnlyList<string> CheckedNames(IReadOnlyList<string> names, string option)
    {
        if (names.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException($"{option} holds a blank process name.", option);
        }

        return names.ToList();
    }

    /// <summary>The settings (by their HELMSMAN_ names) that <paramref name="options"/> sets, so no variable decides them.</summary>
    private static HashSet<string> OverriddenSettings(HelmsmanEngineOptions options)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Add(bool set, string name)
        {
            if (set)
            {
                names.Add(name);
            }
        }

        Add(!string.IsNullOrWhiteSpace(options.LayoutsFolder), SettingNames.LayoutsPath);
        Add(true, SettingNames.AuditPath); // AuditFolder is required
        Add(options.TakeoverDetection != null, SettingNames.TakeoverDetection);
        Add(options.PauseHotkey != null, SettingNames.PauseHotkey);
        Add(options.DestructiveChords != null, SettingNames.DestructiveChords);
        Add(options.AllowUserClipboard != null, SettingNames.AllowUserClipboard);
        Add(options.AllowedProtocols != null, SettingNames.AllowedProtocols);
        Add(options.UiaEngine != null, SettingNames.UiaEngine);
        Add(options.UiaProviderContains != null, SettingNames.UiaProviderContains);
        Add(options.DeniedProcesses != null, SettingNames.DenyProcesses);
        Add(options.AllowedProcesses != null, SettingNames.AllowProcesses);
        return names;
    }

    /// <summary>The HELMSMAN_ name of a setting's old WAM_ name.</summary>
    private static string NewNameOf(string oldName) => SettingNames.Prefix + oldName[SettingNames.OldPrefix.Length..];
}
