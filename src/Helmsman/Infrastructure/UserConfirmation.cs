using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Helmsman.Infrastructure;

/// <summary>The user's answer to a confirmation question: confirmed, or why not.</summary>
/// <param name="Confirmed">True when the user said yes: accepted the question, and for a question with a yes field, set it to yes.</param>
/// <param name="Reason">Why the action must not go ahead: declined, dismissed, accepted with the yes field left at no, not answered, or not asked; null when confirmed.</param>
public sealed record ConfirmationAnswer(bool Confirmed, string? Reason);

/// <summary>
/// Asks the user, not the model, to confirm an irreversible action (roadmap M2.10): the MCP client shows the question
/// (elicitation) and only the user's Accept lets the action go ahead. kill_process and close_windows_batch use it when the
/// client can ask; otherwise they fall back to their confirm argument. allowHostTarget's question (HostTargetConfirmation)
/// has no such fallback: a client that cannot ask gets no input to the agent's host. It is also asked in the stricter form
/// (<see cref="AskWithYesFieldAsync"/>), where Accept alone is not a yes.
/// </summary>
/// <remarks>
/// Never ask while holding the input gate: the user may take minutes to answer, and every input and window call would
/// wait for them (<see cref="InputGateToolFilter.SelfGatedTools"/>).
/// </remarks>
public static class UserConfirmation
{
    /// <summary>The name of the yes/no field in a question that has one (<see cref="AskWithYesFieldAsync"/>).</summary>
    public const string ConfirmField = "confirm";

    /// <summary>How long a tool waits for the user's answer by default.</summary>
    public static readonly TimeSpan DefaultAnswerTimeout = TimeSpan.FromMinutes(2);

    /// <summary>True when the client can ask the user: it advertises form elicitation.</summary>
    public static bool CanAsk(McpServer? server) => server?.ClientCapabilities?.Elicitation?.Form != null;

    /// <summary>
    /// The last paragraph of a question without a field: the client's Accept is the yes. A client need not name its
    /// buttons in the question, and a question that ends "Allow it?" does not say which one allows it.
    /// </summary>
    public const string HowToAnswer = "Accept to allow it. Decline to stop it.";

    /// <summary>
    /// Shows <paramref name="message"/> to the user as a question without fields, and waits up to
    /// <paramref name="timeout"/> for the answer. Accepting it is the yes, whatever content the client sends along;
    /// declining, dismissing, no answer in time and a client that fails to ask are not. Cancelling the call cancels the
    /// question. The question ends with how to answer it (<see cref="HowToAnswer"/>).
    /// </summary>
    /// <remarks>
    /// The question had one required yes/no field that started at no (until M7.16). Claude Code draws such a field as a
    /// line "title*: No", not as a checkbox, so a user who chose Accept to say yes was refused every time.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The call was cancelled.</exception>
    public static Task<ConfirmationAnswer> AskAsync(McpServer server, string message, TimeSpan timeout, CancellationToken cancellationToken) =>
        AskAsync(server, message, yesFieldTitle: null, timeout, cancellationToken);

    /// <summary>
    /// As <see cref="AskAsync(McpServer, string, TimeSpan, CancellationToken)"/>, in the stricter form for a question
    /// whose yes lets the agent act on itself (allowHostTarget): the question has one required yes/no field labelled
    /// <paramref name="title"/> that starts at no, and only accepting with it set to yes is a confirmation. The question
    /// ends with how to do that (<see cref="HowToAnswerWithYesField"/>), and the reason for a question accepted with the
    /// field left at no says so (<see cref="LeftAtNoReason"/>).
    /// </summary>
    /// <exception cref="OperationCanceledException">The call was cancelled.</exception>
    public static Task<ConfirmationAnswer> AskWithYesFieldAsync(
        McpServer server, string message, string title, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(title);
        return AskAsync(server, message, title, timeout, cancellationToken);
    }

    private static async Task<ConfirmationAnswer> AskAsync(
        McpServer server, string message, string? yesFieldTitle, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);

        // Without a yes field the form is empty: {"type":"object","properties":{}}, with no required field
        var schema = new ElicitRequestParams.RequestSchema { Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>() };
        if (yesFieldTitle != null)
        {
            schema.Properties[ConfirmField] = new ElicitRequestParams.BooleanSchema
            {
                Title = yesFieldTitle,
                Description = YesFieldDescription,
                Default = false
            };
            schema.Required = [ConfirmField];
        }

        var question = new ElicitRequestParams
        {
            Message = $"{message}\n\n{(yesFieldTitle == null ? HowToAnswer : HowToAnswerWithYesField(yesFieldTitle))}",
            RequestedSchema = schema
        };

        ElicitResult answer;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            deadline.CancelAfter(timeout);
            try
            {
                answer = await server.ElicitAsync(question, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new ConfirmationAnswer(false, NoAnswerReason(timeout));
            }
            catch (Exception ex) when (ex is InvalidOperationException or McpException)
            {
                return new ConfirmationAnswer(false, $"The user could not be asked ({ex.Message}).");
            }
        }

        if (!answer.IsAccepted)
        {
            return new ConfirmationAnswer(false, $"The user {(answer.Action == "decline" ? "declined" : "dismissed")} the question.");
        }

        // No field was asked for, so Accept is the whole answer: whatever content comes with it is not read
        if (yesFieldTitle == null || SaysYes(answer, ConfirmField))
        {
            return new ConfirmationAnswer(true, null);
        }

        return new ConfirmationAnswer(false, LeftAtNoReason(yesFieldTitle));
    }

    /// <summary>
    /// True when an accepted <paramref name="answer"/> has <paramref name="field"/> set to yes: true, or the string
    /// "true". An accepted answer without the field, or without content, is not a yes.
    /// </summary>
    public static bool SaysYes(ElicitResult answer, string field)
    {
        ArgumentNullException.ThrowIfNull(answer);
        return answer.IsAccepted &&
               answer.Content != null &&
               answer.Content.TryGetValue(field, out var value) &&
               (value.ValueKind == JsonValueKind.True ||
                (value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), "true", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// How a yes field is set, for a question's last paragraph: clients draw the field differently (a checkbox, or in
    /// Claude Code a line "title*: No" that Space switches), so the texts say "set to yes" and name both.
    /// </summary>
    public const string HowToSetYes = "(a checkbox: tick it; in Claude Code: press Space on it)";

    /// <summary>The description of a question's yes field, which a client shows next to it.</summary>
    public const string YesFieldDescription = "Set to yes to let the AI agent do this; leave it at no or decline to stop it";

    /// <summary>
    /// The last paragraph of a question with a yes field labelled <paramref name="title"/>: what the field means. It
    /// starts at no, so accepting the form as it is shown is a no; a question that ends "Allow it?" does not say that.
    /// </summary>
    public static string HowToAnswerWithYesField(string title) =>
        $"To allow it, set '{title}' to yes before you accept {HowToSetYes}. Accepting with it left at no, or declining, stops it.";

    /// <summary>
    /// Why a question the user accepted without setting the field labelled <paramref name="title"/> to yes is no
    /// confirmation. It is still a no: only a field set to yes is a yes. It is the one answer that may have been meant
    /// as a yes, so the reason says what to do then.
    /// </summary>
    public static string LeftAtNoReason(string title) =>
        $"The user did not confirm: the question was accepted with '{title}' left at no, which counts as no. " +
        "If they meant yes, they must set it to yes before they accept.";

    /// <summary>
    /// Why a question that got no answer within <paramref name="timeout"/> is no confirmation, with the wait in seconds below
    /// a minute and in minutes from one, to one decimal, the same in every culture: in minutes alone, a wait under three
    /// seconds read "within 0 minutes".
    /// </summary>
    public static string NoAnswerReason(TimeSpan timeout)
    {
        var (amount, unit) = timeout < TimeSpan.FromMinutes(1) ? (timeout.TotalSeconds, "second") : (timeout.TotalMinutes, "minute");
        var rounded = Math.Round(amount, 1, MidpointRounding.AwayFromZero);
        var number = rounded.ToString("0.#", CultureInfo.InvariantCulture);
        return $"The user did not answer within {number} {unit}{(rounded == 1 ? string.Empty : "s")}.";
    }

    /// <summary>The longest text from another app, such as a window title, that a question shows (<see cref="Quote"/>).</summary>
    public const int MaxQuotedLength = 80;

    /// <summary>
    /// The single quote and the characters that look like it: left and right single quotation marks, the low-9 and
    /// reversed-9 ones, prime, modifier-letter apostrophe and turned comma, grave and acute accents, and the fullwidth
    /// apostrophe.
    /// </summary>
    private static readonly HashSet<char> QuoteLookAlikes =
        ['\'', '\u2018', '\u2019', '\u201A', '\u201B', '\u2032', '\u02BC', '\u02BB', '`', '\u00B4', '\uFF07'];

    /// <summary>
    /// Text another app chose, such as a window title, as a question shows it: in single quotes, on one line (each
    /// control character and line or paragraph separator, line breaks and tabs included, becomes a space), without
    /// format characters (the bidirectional overrides and isolates that reorder what follows, zero-width characters), with
    /// each single quote or look-alike inside it shown as a double quote (so the title cannot close the quotes and
    /// append a fake process and PID), and at most <see cref="MaxQuotedLength"/> characters, cut with an ellipsis. An
    /// app's title must not be able to rewrite the question the user answers. The text is read as Unicode code points,
    /// so format characters outside the Basic Multilingual Plane (the tag characters U+E0000 to U+E007F, for example)
    /// are removed too; a lone surrogate, which is no character, is removed, and the cut never splits a surrogate pair.
    /// </summary>
    public static string Quote(string? text) => Quote(text, MaxQuotedLength);

    /// <summary>As <see cref="Quote(string?)"/>, cut at <paramref name="maxLength"/> characters instead.</summary>
    public static string Quote(string? text, int maxLength)
    {
        var source = (text ?? string.Empty).AsSpan();
        var line = new StringBuilder(source.Length);
        Span<char> units = stackalloc char[2];
        while (!source.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(source, out var rune, out var consumed) != OperationStatus.Done)
            {
                // A lone surrogate
                source = source[consumed..];
                continue;
            }

            source = source[consumed..];
            var category = Rune.GetUnicodeCategory(rune);
            if (category == UnicodeCategory.Format)
            {
                continue;
            }

            if (Rune.IsControl(rune) || category is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                line.Append(' ');
            }
            else if (rune.IsBmp && QuoteLookAlikes.Contains((char)rune.Value))
            {
                line.Append('"');
            }
            else
            {
                line.Append(units[..rune.EncodeToUtf16(units)]);
            }
        }

        var quoted = line.ToString();
        if (quoted.Length > maxLength)
        {
            var cut = maxLength - 1;
            if (char.IsHighSurrogate(quoted[cut - 1]))
            {
                cut--;
            }

            quoted = quoted[..cut].TrimEnd() + "…";
        }

        return $"'{quoted}'";
    }

    /// <summary>The longest program path a question shows (<see cref="QuotePath"/>).</summary>
    public const int MaxQuotedPathLength = 160;

    /// <summary>
    /// A program's path as a question shows it (review M6.5 #2): cleaned as <see cref="Quote(string?)"/> cleans a text, its
    /// file name always whole, and when the path is longer than <see cref="MaxQuotedPathLength"/>, the middle of its folder
    /// shortened to an ellipsis (the drive and the start of the folder, and the folder the file is in, stay).
    /// </summary>
    public static string QuotePath(string path)
    {
        var clean = Quote(path, int.MaxValue)[1..^1];
        var separator = clean.LastIndexOf('\\');
        if (clean.Length <= MaxQuotedPathLength || separator <= 0)
        {
            return $"'{clean}'";
        }

        var folder = clean[..separator];
        var name = clean[separator..];
        var room = Math.Max(MaxQuotedPathLength - name.Length - 1, 20);
        var head = folder[..Math.Min(folder.Length, (room + 1) / 2)];
        var tail = folder[^Math.Min(folder.Length - head.Length, room / 2)..];
        return $"'{head}…{tail}{name}'";
    }
}
