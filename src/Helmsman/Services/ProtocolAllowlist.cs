using System.Text.RegularExpressions;
using Helmsman.Models;

namespace Helmsman.Services;

/// <summary>
/// The URI schemes launch_application hands to their registered app (roadmap M2.7): the built-in ones, plus the
/// schemes the user lists in HELMSMAN_ALLOWED_PROTOCOLS (or an app that embeds the engine gives, <see cref="For"/>). The
/// schemes in <see cref="BlockedSchemes"/> are refused whatever the variable says, and file: URIs are always validated as
/// the path they name.
/// </summary>
public sealed partial class ProtocolAllowlist
{
    /// <summary>The environment variable with the user's extra schemes, such as "vscode,ms-teams,spotify".</summary>
    public const string Variable = SettingNames.AllowedProtocols;

    /// <summary>
    /// Schemes that are always allowed. ms-settings opens a Settings page; Store apps start through
    /// shell:AppsFolder\&lt;AppUserModelID&gt;, which is checked on its own (the rest of shell: stays blocked).
    /// </summary>
    public static readonly IReadOnlyList<string> BuiltInSchemes = ["http", "https", "mailto", "tel", "ms-settings"];

    /// <summary>
    /// Schemes that run script or commands, install packages, or open arbitrary shell locations, diagnostics, compiled
    /// help or the out-of-box experience, each with a history of abuse: refused even when the user lists them. shell: is
    /// refused except for shell:AppsFolder\&lt;AppUserModelID&gt;.
    /// </summary>
    public static readonly IReadOnlyList<string> BlockedSchemes =
    [
        "javascript", "vbscript", "data", "mshta", "cmd", "powershell", "pwsh", "wscript", "cscript",
        "shell", "ms-msdt", "search-ms", "search",
        "ms-appinstaller", "ms-officecmd", "its", "ms-its", "mk", "hcp", "ms-cxh", "ms-cxh-full"
    ];

    /// <summary>Schemes that are handled apart and cannot be listed: file: URIs are validated as the path they name.</summary>
    private static readonly string[] SpecialSchemes = ["file"];

    private readonly HashSet<string> _extra;

    private ProtocolAllowlist(IReadOnlyList<string> extraSchemes, IReadOnlyList<string> ignoredEntries)
    {
        ExtraSchemes = extraSchemes;
        IgnoredEntries = ignoredEntries;
        _extra = new HashSet<string>(extraSchemes, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The built-in schemes only.</summary>
    public static ProtocolAllowlist BuiltIn { get; } = new([], []);

    /// <summary>The schemes the user added, lower case, in the order given.</summary>
    public IReadOnlyList<string> ExtraSchemes { get; }

    /// <summary>The entries of the variable that were not added: blocked schemes, file, and text that is not a scheme name.</summary>
    public IReadOnlyList<string> IgnoredEntries { get; }

    /// <summary>Whether a scheme (without the colon) is allowed: built in, or added by the user and not blocked.</summary>
    public bool Allows(string scheme) =>
        !IsBlocked(scheme) &&
        (BuiltInSchemes.Contains(scheme, StringComparer.OrdinalIgnoreCase) || _extra.Contains(scheme));

    /// <summary>Whether a scheme (without the colon) is refused whatever the user allows.</summary>
    public static bool IsBlocked(string scheme) => BlockedSchemes.Contains(scheme, StringComparer.OrdinalIgnoreCase);

    /// <summary>Every allowed scheme, built-in first, for messages.</summary>
    public IEnumerable<string> AllowedSchemes => BuiltInSchemes.Concat(ExtraSchemes);

    /// <summary>The warning about <see cref="IgnoredEntries"/> (get_server_info and the log at start); null when none was ignored.</summary>
    public string? IgnoredWarning => IgnoredEntries.Count == 0
        ? null
        : $"{Variable}: {string.Join(", ", IgnoredEntries.Select(e => $"'{e}'"))} " +
          $"{(IgnoredEntries.Count == 1 ? "is" : "are")} blocked, file, or not a URI scheme name, so launch_application does not open " +
          $"{(IgnoredEntries.Count == 1 ? "it" : "them")} (UnknownProtocol or BlockedProtocol).";

    /// <summary>Reads <see cref="Variable"/> from the environment (or <paramref name="read"/>).</summary>
    public static ProtocolAllowlist FromEnvironment(Func<string, string?>? read = null) =>
        Parse(SettingNames.Read(read, Variable));

    /// <summary>
    /// Parses a list of scheme names separated by commas, semicolons or whitespace; a trailing colon is allowed
    /// ("vscode:"). Blocked schemes, file, and entries that are not a scheme name (a letter, then at least one letter,
    /// digit, '+', '-' or '.') are ignored and listed in <see cref="IgnoredEntries"/>.
    /// </summary>
    public static ProtocolAllowlist Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return BuiltIn;
        }

        return Build(value.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// The built-in schemes plus <paramref name="extraSchemes"/>, set in code: each entry one scheme name, read as an entry
    /// of <see cref="Variable"/> is (a trailing colon is allowed, "vscode:"; a built-in scheme adds nothing). An entry the
    /// variable would ignore is an error here: code that configures the engine fails at once.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// An entry is a blocked scheme (<see cref="BlockedSchemes"/>), file, or text that is not a scheme name; the message
    /// names every such entry.
    /// </exception>
    public static ProtocolAllowlist For(IEnumerable<string> extraSchemes)
    {
        ArgumentNullException.ThrowIfNull(extraSchemes);

        var allowlist = Build(extraSchemes.Select(entry => entry ?? string.Empty));
        if (allowlist.IgnoredEntries.Count > 0)
        {
            var one = allowlist.IgnoredEntries.Count == 1;
            throw new ArgumentException(
                $"{string.Join(", ", allowlist.IgnoredEntries.Select(e => $"'{e}'"))} {(one ? "is" : "are")} blocked, file, or not a " +
                $"URI scheme name, so launch_application cannot open {(one ? "it" : "them")}.", nameof(extraSchemes));
        }

        return allowlist;
    }

    /// <summary>
    /// The allowlist of <paramref name="entries"/>: blocked schemes, file, and entries that are not a scheme name (a letter,
    /// then at least one letter, digit, '+', '-' or '.') go to <see cref="IgnoredEntries"/>.
    /// </summary>
    private static ProtocolAllowlist Build(IEnumerable<string> entries)
    {
        var extra = new List<string>();
        var ignored = new List<string>();
        foreach (var entry in entries)
        {
            var scheme = entry.TrimEnd(':');
            if (!SchemeName().IsMatch(scheme) || IsBlocked(scheme) || SpecialSchemes.Contains(scheme, StringComparer.OrdinalIgnoreCase))
            {
                ignored.Add(entry);
                continue;
            }

            if (!BuiltInSchemes.Contains(scheme, StringComparer.OrdinalIgnoreCase) &&
                !extra.Contains(scheme, StringComparer.OrdinalIgnoreCase))
            {
                extra.Add(scheme.ToLowerInvariant());
            }
        }

        return new ProtocolAllowlist(extra, ignored);
    }

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9+.-]+$")]
    private static partial Regex SchemeName();
}
