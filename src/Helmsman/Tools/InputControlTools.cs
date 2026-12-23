using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Helmsman.Models;
using Helmsman.Services;
using Helmsman.Services.Interfaces;

namespace Helmsman.Tools;

/// <summary>
/// MCP tools for the user's control over the server's input (roadmap M1.10): the pause hotkey's state,
/// resuming after a pause (only with the user's confirmation), and releasing stuck keys and buttons.
/// </summary>
[McpServerToolType]
public class InputControlTools
{
    /// <summary>How long resume_input waits for the user to answer the confirmation question.</summary>
    public static readonly TimeSpan DefaultAnswerTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The name of the yes/no field in the confirmation question.</summary>
    public const string ResumeField = "resume";

    /// <summary>The title of that field, a checkbox that starts unticked. The question and the error for an unticked answer name it.</summary>
    public const string ResumeTitle = "Resume input";

    private readonly IInputSession _session;
    private readonly IPauseHotkey _hotkey;
    private readonly TimeSpan _answerTimeout;
    private readonly ITakeoverMonitor _takeover;
    private readonly IProcessSecurityProbe _securityProbe;

    /// <param name="session">The input session.</param>
    /// <param name="hotkey">The pause hotkey.</param>
    /// <param name="takeover">Takeover detection (roadmap M7.4), whose mode and state get_control_status reports.</param>
    /// <param name="securityProbe">Whether the session is locked, which get_control_status' message adds (issue #18).</param>
    /// <param name="answerTimeout">How long resume_input waits for the user; default <see cref="DefaultAnswerTimeout"/>.</param>
    public InputControlTools(
        IInputSession session,
        IPauseHotkey hotkey,
        ITakeoverMonitor takeover,
        IProcessSecurityProbe securityProbe,
        TimeSpan? answerTimeout = null)
    {
        _takeover = takeover ?? throw new ArgumentNullException(nameof(takeover));
        _securityProbe = securityProbe ?? throw new ArgumentNullException(nameof(securityProbe));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _hotkey = hotkey ?? throw new ArgumentNullException(nameof(hotkey));
        _answerTimeout = answerTimeout ?? DefaultAnswerTimeout;
    }

    /// <summary>
    /// The clock of the answer timeout; the system clock by default. A test seam: the SDK creates this class for every call
    /// with the server's services, which serve no clock.
    /// </summary>
    public TimeProvider AnswerClock { get; init; } = TimeProvider.System;

    [McpServerTool(Name = "get_control_status", Title = "Get Input Control Status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Whether input is paused (how, by whom and since when), whether the pause hotkey is registered, the keys or " +
                 "buttons the server could not release and the modifier keys that are down, and takeover detection's mode (off, warn or stop: " +
                 "whether type_text, drag and run_steps stop when the user uses the keyboard or mouse). Reads only. While paused is true, every input tool " +
                 "(mouse_click, type_text, send_keys, ...) and every tool that changes windows or starts or stops processes return " +
                 "PausedByUser: stop, tell the user, and wait for them. Never try to resume input yourself.")]
    public ControlStatusResult GetControlStatus()
    {
        var state = _session.PauseState;
        var hotkey = _hotkey.Status;
        var shared = _session.SharesDesktopPause;
        var serverHeld = _session.ServerHeld.Select(h => h.Name).ToList();
        var modifiersDown = _session.ReadModifiersDown().Select(k => k.Name).ToList();

        // The server's own pause, when the shared one could not be read, is not the user's: the agent must not say it is,
        // nor that one press of the hotkey resumes it. While the shared pause cannot be read, another server's hotkey
        // neither pauses nor resumes this server, whoever paused it
        var selfPaused = state.PausedBy == InputControlSources.SharedPauseUnreadable;
        var unreadable = _session.IsSharedPauseUnreadable;
        var pausedHow = selfPaused
            ? $"by this server ({state.PausedBy}{Since(state.PausedAt)}): {InputControlSources.PauseCause(state.PausedBy, null)}"
            : $"by the user ({state.PausedBy}{Since(state.PausedAt)})";
        const string byResumeInput = "by confirming resume_input when you call it at the user's request";
        var resumeHow = HotkeyResumes(state, hotkey) switch
        {
            HotkeyResume.Press =>
                $"Only the user can resume: {(hotkey.Chord is { } chord ? $"{chord} again, or " : string.Empty)}{byResumeInput}.",
            HotkeyResume.SecondPress =>
                $"Only the user can resume, {byResumeInput}. {hotkey.Chord ?? "The pause hotkey"} does not resume it at once: " +
                $"{SelfPauseHotkeyPresses()}.",
            _ => $"Only the user can resume, {byResumeInput}. The pause hotkey does not resume it: {WhyTheHotkeyCannotResume(hotkey)}."
        };
        var message = state.Paused
            ? $"Input is paused {pausedHow}. Every input tool and every tool that changes windows " +
              $"or starts or stops processes returns PausedByUser. Stop and ask the user how to continue. {resumeHow}"
            : hotkey.State switch
            {
                PauseHotkeyState.Registered => $"Input is running. The user can pause it at any time with {hotkey.Chord}.",
                PauseHotkeyState.OtherServer when unreadable =>
                    $"Input is running. Another Helmsman server has registered {hotkey.Chord}, and this server cannot read the " +
                    "pause they share, so the hotkey does not pause this server. Tell the user.",
                PauseHotkeyState.OtherServer when shared =>
                    $"Input is running. The user can pause it at any time with {hotkey.Chord}, which another Helmsman server on this " +
                    "desktop has registered; it pauses every server.",
                PauseHotkeyState.OtherServer =>
                    $"Input is running. Another Helmsman server has registered {hotkey.Chord}, and this server could not share its " +
                    "pause, so the hotkey does not pause this server. Tell the user.",
                _ => $"Input is running. The pause hotkey is not available ({hotkey.State}){(hotkey.Error is { } error ? $": {error}" : ".")}"
            };
        if (!state.Paused && unreadable && hotkey.State != PauseHotkeyState.OtherServer)
        {
            message += " This server cannot read the pause it shares with the other Helmsman servers on this desktop, so a " +
                       "pause made in another one does not reach it.";
        }

        if (serverHeld.Count > 0)
        {
            message += $" The server could not release {string.Join(", ", serverHeld)}; call release_all_input.";
        }

        if (modifiersDown.Count > 0)
        {
            message += $" {string.Join(", ", modifiersDown)} {(modifiersDown.Count == 1 ? "is" : "are")} down: input tools return " +
                       "ModifiersHeld until it is released.";
        }

        // 'Input is running' says nothing of a lock, and an agent took it for an unlocked desktop (issue #18)
        if (_securityProbe.GetSessionLock() == SessionLockState.Locked)
        {
            message += " The session is locked: input tools return SessionLocked until the user unlocks it.";
        }

        return new ControlStatusResult(
            state.Paused,
            state.PausedBy,
            state.PausedAt,
            state.ResumedBy,
            state.ResumedAt,
            hotkey,
            shared,
            new HeldInputStatus(serverHeld, modifiersDown, _session.LastRelease),
            message,
            _takeover.Status);
    }

    [McpServerTool(Name = "resume_input", Title = "Resume Input (Asks the User)", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Resume the server's input after it was paused, but only if the user confirms: the server asks " +
                 "the user directly through the MCP client (elicitation), and input resumes only when they answer yes. Call it only when " +
                 "the user has asked you to continue, and only once at a time. ResumeNeedsUser: this client cannot ask the user, so only " +
                 "the user can resume; the error says how. ResumeDeclined: the user said no or did not answer, input was paused again meanwhile, or " +
                 "another resume_input is already waiting for the answer; input stays paused. Never try to resume any other way, and " +
                 "never send the pause hotkey's keys.")]
    public async Task<ResumeInputResult> ResumeInput(McpServer server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);

        var state = _session.PauseState;
        if (!state.Paused)
        {
            return new ResumeInputResult(Success: true, WasPaused: false);
        }

        // One question at a time: several open questions would give a careless "yes" several chances. The guard is the
        // session's, not this instance's: the SDK builds a new InputControlTools for every call.
        using var question = _session.TryOpenResumeQuestion();
        if (question == null)
        {
            return Declined("Another resume_input call is already waiting for the user's answer. Input stays paused; wait for that " +
                            "answer instead of asking again.");
        }

        return await AskToResumeAsync(server, state, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ResumeInputResult> AskToResumeAsync(McpServer server, InputPauseState state, CancellationToken cancellationToken)
    {
        var chord = _session.PauseChord;
        var selfPaused = state.PausedBy == InputControlSources.SharedPauseUnreadable;
        if (server.ClientCapabilities?.Elicitation?.Form == null)
        {
            var pausedHow = $"Input is paused: {InputControlSources.PauseCause(state.PausedBy, chord)}. This";
            var resumeHow = ResumeWithoutQuestion(state, chord, "So, with this client, only restarting this server resumes input.");
            return new ResumeInputResult(false, WasPaused: true,
                Error: $"{pausedHow} MCP client cannot ask the user to confirm a resume (it does not support elicitation). " +
                       $"{resumeHow} Tell the user and wait.",
                ErrorCode: InputErrorCode.ResumeNeedsUser);
        }

        var everyServer = _session.SharesDesktopPause
            ? " The pause is shared: resuming lets every Helmsman server on this desktop send input again."
            : string.Empty;
        // The user did not make the server's own pause, and after a resume a pause made in another server does not
        // reach this one while the shared pause cannot be read (InputSession.SyncLocked), whoever paused it: the user hears both
        var pausedBy = selfPaused
            ? $"This Helmsman server paused it itself{Since(state.PausedAt)}, not you: it could not read the pause it " +
              "shares with the other servers on this desktop, so it cannot tell whether you paused input in another one."
            : $"You paused it{(chord == null ? string.Empty : $" with {chord}")}{Since(state.PausedAt)}.";
        var afterResume = string.Empty;
        if (_session.IsSharedPauseUnreadable)
        {
            afterResume = (selfPaused
                              ? string.Empty
                              : " This server cannot read the pause it shares with the other servers on this desktop now.") +
                          (_hotkey.Status.State == PauseHotkeyState.Registered
                              ? $" After a resume, {chord ?? "the pause hotkey"} still pauses this server, but while it cannot read the shared " +
                                "pause, a pause made in another server does not."
                              : $" After a resume, the pause hotkey{(chord == null ? string.Empty : $" ({chord})")} does not pause this server " +
                                "while it cannot read the shared pause.");
        }
        var question = new ElicitRequestParams
        {
            // The last paragraph says what the box means: it starts unticked, and submitting it so is a no (M7.15)
            Message = $"The AI agent asks to resume keyboard and mouse input. {pausedBy}{everyServer}{afterResume} Resume only if you " +
                      "want the agent to send input to your desktop again.\n\n" +
                      $"To resume, tick '{ResumeTitle}' and submit. Submitting with it unticked, or declining, leaves input paused.",
            RequestedSchema = new ElicitRequestParams.RequestSchema
            {
                Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                {
                    [ResumeField] = new ElicitRequestParams.BooleanSchema
                    {
                        Title = ResumeTitle,
                        Description = "Let the agent send keyboard and mouse input again",
                        Default = false
                    }
                },
                Required = [ResumeField]
            }
        };

        ElicitResult answer;
        using (var deadline = new CancellationTokenSource(_answerTimeout, AnswerClock))
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token))
        {
            try
            {
                answer = await server.ElicitAsync(question, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Declined($"The user did not answer within {_answerTimeout.TotalMinutes:0.#} minutes. Input stays paused; ask the user.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or McpException)
            {
                var resumeHow = ResumeWithoutQuestion(state, chord,
                    "So only a resume_input the user confirms, or restarting this server, resumes input.");
                return new ResumeInputResult(false, WasPaused: true,
                    Error: $"Input is paused: {InputControlSources.PauseCause(state.PausedBy, chord)}. The user could not be asked " +
                           $"to confirm a resume ({ex.Message}), so input was not resumed. {resumeHow}",
                    ErrorCode: InputErrorCode.ResumeNeedsUser);
            }
        }

        // The user may have pressed the hotkey meanwhile: to resume, or to resume and pause again
        var now = _session.PauseState;
        if (!now.Paused)
        {
            return new ResumeInputResult(true, WasPaused: true, ResumedBy: now.ResumedBy);
        }

        // A new pause: the user's hotkey, or this server's own after another server resumed (SyncLocked); the cause says which
        if (now.PauseNumber != state.PauseNumber)
        {
            return Declined($"Input was paused again while the question was open: {InputControlSources.PauseCause(now.PausedBy, chord)}. " +
                            "The answer was for the earlier pause, so input stays paused; ask the user what to do.");
        }

        if (!Confirmed(answer))
        {
            return Declined(answer.IsAccepted
                ? $"The user did not confirm the resume: the question was submitted with '{ResumeTitle}' unticked, which counts as " +
                  "no. If they meant yes, they must tick it before they submit. Input stays paused; ask the user what to do."
                : $"The user {(answer.Action == "decline" ? "declined" : "dismissed")} the resume. Input stays paused; ask the user what to do.");
        }

        // Only the pause the user was asked about; a newer one stays
        if (!_session.Resume(InputControlSources.ResumeInput, state.PauseNumber))
        {
            var after = _session.PauseState;
            return after.Paused
                ? Declined($"Input was paused again while the question was answered: {InputControlSources.PauseCause(after.PausedBy, chord)}. " +
                           "Input stays paused; ask the user what to do.")
                : new ResumeInputResult(true, WasPaused: true, ResumedBy: after.ResumedBy);
        }

        return new ResumeInputResult(true, WasPaused: true, ResumedBy: InputControlSources.ResumeInput);
    }

    [McpServerTool(Name = "release_all_input", Title = "Release Stuck Keys and Buttons", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Release keys and mouse buttons that are stuck down: sends the up event of every key and button the server pressed and " +
                 "could not release (normally none; every input call releases its own). With releaseHeldModifiers: true it also " +
                 "releases every modifier key (Shift, Ctrl, Alt, Windows) that is down although the server did not press it; use that " +
                 "only when an input tool returned ModifiersHeld and nobody is pressing the key, or the user asked. Works while input is " +
                 "paused, except for releaseHeldModifiers. While any modifier that is down belongs to the pause hotkey's chord, no " +
                 "modifier the server did not press is released (ModifiersHeld): the user may be pressing the hotkey, so ask the user to " +
                 "press and release the key; the keys and buttons the server pressed are still released.")]
    public ReleaseInputResult ReleaseAllInput(
        [Description("Also release modifier keys that are down although the server did not press them (the user's, or stuck). Default: false")]
        bool releaseHeldModifiers = false)
    {
        var own = _session.ReleaseHeldInput("release_all_input");
        var released = own.Released.ToList();
        var stillHeld = own.StillHeld.ToList();
        string? error = own.Error;
        var errorCode = own.Complete ? InputErrorCode.None : InputErrorCode.SendInputFailed;

        if (releaseHeldModifiers)
        {
            var down = _session.ReadModifiersDown();
            var modifiers = _session.IsPauseChordHeld(down)
                ? null
                : _session.ReleaseModifiers(down, "release_all_input with releaseHeldModifiers");
            if (modifiers == null)
            {
                // One modifier of the chord is enough: the user may be pressing the hotkey one key after another
                var one = down.Count == 1;
                errorCode = errorCode == InputErrorCode.None ? InputErrorCode.ModifiersHeld : errorCode;
                error = Join(error, $"{string.Join(", ", down.Select(k => k.Name))} {(one ? "is" : "are")} down, and the pause hotkey " +
                                    $"({_session.PauseChord}) uses {(one ? "it" : "at least one of them")}. The user may be pressing the " +
                                    $"hotkey, so no modifier the server did not press was released. Ask the user to press and release " +
                                    $"{(one ? "it" : "them")} if {(one ? "it stays" : "they stay")} down.");
            }
            else if (modifiers.PausedByUser)
            {
                errorCode = errorCode == InputErrorCode.None ? InputErrorCode.PausedByUser : errorCode;
                error = Join(error, $"Input is paused: {InputControlSources.PauseCause(_session.PauseState?.PausedBy, _session.PauseChord)}. " +
                                    "Modifier keys the server did not press were left alone.");
            }
            else
            {
                released.AddRange(modifiers.Released);
                stillHeld.AddRange(modifiers.StillHeld);
                error = Join(error, modifiers.Error);
                if (!modifiers.Complete)
                {
                    errorCode = InputErrorCode.SendInputFailed;
                }
            }
        }

        if (stillHeld.Count > 0)
        {
            error = Join(error, $"{string.Join(", ", stillHeld)} could not be released. Ask the user to press and release {(stillHeld.Count == 1 ? "it" : "them")}.");
        }

        var modifiersDown = _session.ReadModifiersDown().Select(k => k.Name).ToList();
        return new ReleaseInputResult(errorCode == InputErrorCode.None, released, stillHeld, modifiersDown, error, errorCode);
    }

    private ResumeInputResult Declined(string error) =>
        new(false, WasPaused: true, Error: error, ErrorCode: InputErrorCode.ResumeDeclined);

    /// <summary>
    /// How the user resumes when resume_input cannot ask them (ResumeNeedsUser): a press of the hotkey, or, after the
    /// server paused itself (<see cref="InputControlSources.SharedPauseUnreadable"/>), a second press, since the first one
    /// only makes the pause the user's own (InputSession.TogglePauseByHotkey); or, when no press reaches this server's pause
    /// (<see cref="HotkeyResumes"/>), what does instead.
    /// </summary>
    /// <param name="state">The pause the user would resume.</param>
    /// <param name="chord">The pause hotkey's chord; null when it is not known.</param>
    /// <param name="withoutHotkey">What resumes input when the hotkey cannot, on this path.</param>
    private string ResumeWithoutQuestion(InputPauseState state, string? chord, string withoutHotkey)
    {
        var hotkey = _hotkey.Status;
        return HotkeyResumes(state, hotkey) switch
        {
            HotkeyResume.Press => $"Only the user can resume, by pressing {chord ?? "the pause hotkey"} again.",
            HotkeyResume.SecondPress =>
                $"Only the user can resume, with {chord ?? "the pause hotkey"}: since this server paused itself, {SelfPauseHotkeyPresses()}.",
            _ => $"The pause hotkey cannot resume it: {WhyTheHotkeyCannotResume(hotkey)}. {withoutHotkey}"
        };
    }

    /// <summary>What a press of the pause hotkey does to the pause this server is in.</summary>
    private enum HotkeyResume
    {
        /// <summary>A press resumes, as after any pause the user made.</summary>
        Press,

        /// <summary>
        /// The server paused itself (<see cref="InputControlSources.SharedPauseUnreadable"/>): the first press keeps the pause,
        /// as the user's own, and a second one resumes.
        /// </summary>
        SecondPress,

        /// <summary>No press reaches this server's pause.</summary>
        Never
    }

    /// <summary>
    /// What a press of the pause hotkey does to <paramref name="state"/>. The server that registered the chord toggles its own
    /// pause (InputSession.TogglePauseByHotkey). Another server's presses reach this one only through the shared pause, so not
    /// while it cannot be read (<see cref="IInputSession.IsSharedPauseUnreadable"/>), whoever paused; once it can, a press there
    /// sets it, which makes the pause the server made itself the user's (InputSession.SyncLocked), so the next press resumes,
    /// and a pause the user made there meanwhile is the user's already. Without a server that registered the chord, a pause
    /// the server made itself has no press that resumes it.
    /// </summary>
    private HotkeyResume HotkeyResumes(InputPauseState state, PauseHotkeyStatus hotkey)
    {
        var selfPaused = state.PausedBy == InputControlSources.SharedPauseUnreadable;
        if (hotkey.State == PauseHotkeyState.Registered)
        {
            return selfPaused ? HotkeyResume.SecondPress : HotkeyResume.Press;
        }

        if (_session.IsSharedPauseUnreadable)
        {
            return HotkeyResume.Never;
        }

        return !selfPaused ? HotkeyResume.Press
            : hotkey.State == PauseHotkeyState.OtherServer ? HotkeyResume.SecondPress
            : HotkeyResume.Never;
    }

    /// <summary>What the presses of the hotkey do to the server's own pause.</summary>
    private static string SelfPauseHotkeyPresses() =>
        "the first press keeps the pause, as the user's own (and pauses every Helmsman server on this desktop), and a " +
        $"second press {InputSession.HotkeyResumeDelay.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} seconds or more " +
        "later resumes";

    /// <summary>
    /// Why no press of the hotkey reaches this server's pause (<see cref="HotkeyResume.Never"/>): another server registered the
    /// chord and the shared pause cannot be read, or this server has not registered it.
    /// </summary>
    private static string WhyTheHotkeyCannotResume(PauseHotkeyStatus hotkey) => hotkey.State == PauseHotkeyState.OtherServer
        ? $"another Helmsman server has registered {hotkey.Chord ?? "it"}, and its presses reach this server only " +
          "through the shared pause, which this server cannot read (a press pauses or resumes only the other servers)"
        : $"this server has not registered it ({hotkey.State})";

    /// <summary>The user accepted and ticked the resume field.</summary>
    private static bool Confirmed(ElicitResult answer) =>
        answer.IsAccepted &&
        answer.Content != null &&
        answer.Content.TryGetValue(ResumeField, out var value) &&
        (value.ValueKind == JsonValueKind.True ||
         (value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), "true", StringComparison.OrdinalIgnoreCase)));

    private static string Since(DateTimeOffset? at) =>
        at is { } time ? $" at {time.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}" : string.Empty;

    private static string? Join(string? first, string? second) =>
        first == null ? second : second == null ? first : $"{first} {second}";
}
