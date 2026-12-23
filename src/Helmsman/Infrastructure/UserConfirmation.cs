using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Helmsman.Infrastructure;

/// <summary>The user's answer to a confirmation question: confirmed, or why not.</summary>
/// <param name="Confirmed">True when the user accepted and ticked the confirmation.</param>
/// <param name="Reason">Why the action must not go ahead: declined, dismissed, not answered, or not asked; null when confirmed.</param>
/// <param name="NotTicked">True when the user submitted the question with the box unticked: a no like any other, but the one
/// answer that may have been meant as a yes. A tool that does not ask again says so in its own words
/// (<see cref="UserConfirmation.SubmittedUnticked"/>) instead of <see cref="UserConfirmation.NotTickedReason"/>'s advice.</param>
public sealed record ConfirmationAnswer(bool Confirmed, string? Reason, bool NotTicked = false);

/// <summary>
/// Asks the user, not the model, to confirm an irreversible action (roadmap M2.10): the MCP client shows the question
/// (elicitation) and only a ticked "confirm" from the user lets the action go ahead. kill_process and
/// close_windows_batch use it when the client can ask; otherwise they fall back to their confirm argument. allowHostTarget's
/// question (HostTargetConfirmation) has no such fallback: a client that cannot ask gets no input to the agent's host.
/// </summary>
/// <remarks>
/// Never ask while holding the input gate: the user may take minutes to answer, and every input and window call would
/// wait for them (<see cref="InputGateToolFilter.SelfGatedTools"/>).
/// </remarks>
public static class UserConfirmation
{
    /// <summary>The name of the yes/no field in the question.</summary>
    public const string ConfirmField = "confirm";

    /// <summary>How long a tool waits for the user's answer by default.</summary>
    public static readonly TimeSpan DefaultAnswerTimeout = TimeSpan.FromMinutes(2);

    /// <summary>True when the client can ask the user: it advertises form elicitation.</summary>
    public static bool CanAsk(McpServer? server) => server?.ClientCapabilities?.Elicitation?.Form != null;

    /// <summary>
    /// Shows <paramref name="message"/> to the user with a "confirm" checkbox labelled <paramref name="title"/>, and
    /// waits up to <paramref name="timeout"/> for the answer. Anything but an accepted, ticked answer is not a
    /// confirmation, including a client that fails to ask. Cancelling the call cancels the question.
    /// The question ends with how to answer it (<see cref="HowToAnswer"/>), and the reason for a question submitted
    /// with the box unticked says so (<see cref="NotTickedReason"/>): a user who meant yes and only submitted got
    /// "did not confirm" with no way to tell why (M7.15).
    /// </summary>
    /// <exception cref="OperationCanceledException">The call was cancelled.</exception>
    public static async Task<ConfirmationAnswer> AskAsync(
        McpServer server, string message, string title, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);

        var question = new ElicitRequestParams
        {
            Message = $"{message}\n\n{HowToAnswer(title)}",
            RequestedSchema = new ElicitRequestParams.RequestSchema
            {
                Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                {
                    [ConfirmField] = new ElicitRequestParams.BooleanSchema
                    {
                        Title = title,
                        Description = "Tick to let the AI agent do this; leave it unticked or decline to stop it",
                        Default = false
                    }
                },
                Required = [ConfirmField]
            }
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

        if (answer.IsAccepted &&
            answer.Content != null &&
            answer.Content.TryGetValue(ConfirmField, out var value) &&
            (value.ValueKind == JsonValueKind.True ||
             (value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), "true", StringComparison.OrdinalIgnoreCase))))
        {
            return new ConfirmationAnswer(true, null);
        }

        return answer.IsAccepted
            ? new ConfirmationAnswer(false, NotTickedReason(title), NotTicked: true)
            : new ConfirmationAnswer(false, $"The user {(answer.Action == "decline" ? "declined" : "dismissed")} the question.");
    }

    /// <summary>
    /// The last paragraph of every question: what the checkbox labelled <paramref name="title"/> means. The box starts
    /// unticked, so submitting the form as it is shown is a no; a question that ends "Allow it?" does not say that.
    /// </summary>
    public static string HowToAnswer(string title) =>
        $"To allow it, tick '{title}' and submit. Submitting with it unticked, or declining, stops it.";

    /// <summary>
    /// Why a question the user submitted without ticking the checkbox labelled <paramref name="title"/> is no
    /// confirmation. It is still a no: only a ticked box is a yes. Its last sentence holds only for a tool that asks
    /// again on the next call; one that does not (get_clipboard) follows <see cref="SubmittedUnticked"/> with its own.
    /// </summary>
    public static string NotTickedReason(string title) =>
        $"{SubmittedUnticked(title)} If they meant yes, they must tick it before they submit.";

    /// <summary>What the user did when they submitted a question without ticking the checkbox labelled <paramref name="title"/>.</summary>
    public static string SubmittedUnticked(string title) =>
        $"The user did not confirm: the question was submitted with '{title}' unticked, which counts as no.";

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
