using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Helmsman.Infrastructure;
using Helmsman.Models;
using Helmsman.Services.Interfaces;

namespace Helmsman.Services;

/// <summary>file_dialog (roadmap M3.14); see <see cref="IFileDialogService"/> for the steps.</summary>
public sealed class FileDialogService : IFileDialogService
{
    /// <summary>The default bound of the whole call.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The longest bound of one read or action within the call.</summary>
    public static readonly TimeSpan MaxStepTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long the press of the default button may block before the call goes on watching the dialog: a Win32 button's
    /// Invoke returns only when the replace prompt it opened is answered.
    /// </summary>
    public static readonly TimeSpan PressTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The least a save waits for its file once its dialog closed, also when the call's time is used up by then: one look
    /// at the file, in the moment the dialog closes, is no wait.
    /// </summary>
    public static readonly TimeSpan MinWriteWait = TimeSpan.FromMilliseconds(500);

    /// <summary>The bound of the search for the dialog's address bar before a save's press: it only serves the report of a save that went elsewhere.</summary>
    public static readonly TimeSpan AddressBarTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The AutomationIds of the ComboBox that holds the file name Edit, which only file dialogs have: cmb13 = 1148 (an Open
    /// dialog, and an old-style Save As dialog; its Edit is 1148 too) and the Save As dialog's FileNameControlHost (its Edit
    /// is 1001). The Edit inside is taken, whatever its id.
    /// </summary>
    public static IReadOnlyList<string> FileNameComboIds { get; } = ["1148", SaveFileNameComboId];

    /// <summary>
    /// The file name ComboBox only a Save As dialog (Vista style) has; open is refused there. The ComboBox 1148 is no sign of
    /// an Open dialog: the old-style (Explorer) Save As dialog, which apps with hooks or templates still get, has it too.
    /// </summary>
    public const string SaveFileNameComboId = "FileNameControlHost";

    /// <summary>The AutomationId of a file name Edit outside such a ComboBox that marks a file dialog by itself (cmb13's 1148).</summary>
    public const string FileNameEditId = "1148";

    /// <summary>
    /// The old-style (Windows 3.1) file dialog's file name Edit (edt1 = 1152). The id is also the Find What box of the Find
    /// and Replace dialogs and a page box of the old Print dialog, so it counts only next to the old dialog's own file type
    /// or drive ComboBox (<see cref="OldStyleComboIds"/>).
    /// </summary>
    public const string OldStyleEditId = "1152";

    /// <summary>The old-style file dialog's file type (cmb1 = 1136) and drive (cmb2 = 1137) ComboBoxes.</summary>
    public static IReadOnlyList<string> OldStyleComboIds { get; } = ["1136", "1137"];

    /// <summary>The AutomationId of the default button (IDOK): Open or Save, in every language.</summary>
    public const string DefaultButtonId = "1";

    /// <summary>
    /// The failures of typing a save's path after which it is set through the Value pattern instead: the box did not take
    /// keyboard focus, or its window did not come to the front, so typing as a way did not work there. Any other failure
    /// (the user's pause, an elevated or denied target, input in use) is the call's: a refusal is not worked around.
    /// </summary>
    public static IReadOnlyList<string> TypingFailures { get; } =
        [nameof(UIElementErrorCode.FocusNotOnElement), nameof(InputErrorCode.TargetNotForeground)];

    private const int MaxEdits = 20;

    private readonly IDialogService _dialogs;
    private readonly IElementSearchService _search;
    private readonly IElementActionService _actions;
    private readonly IPopupService _popups;
    private readonly INativeWindowWrapper _windows;
    private readonly IInputTargetGuard _guard;
    private readonly IInputSession _session;
    private readonly IWindowService? _windowService;

    /// <param name="dialogs">Finds the dialog, and reads and answers the replace prompt.</param>
    /// <param name="search">Finds the file name box and the default button, as find_ui_elements.</param>
    /// <param name="actions">Sets the path and presses the button, with every guard of element_action.</param>
    /// <param name="popups">The prompt the press opened.</param>
    /// <param name="windows">Whether the dialog closed.</param>
    /// <param name="guard">The target checks of the dialog, before anything is read or typed.</param>
    /// <param name="session">The user's pause; checked before anything is read.</param>
    /// <param name="windowService">Notes the dialog for the audit log line; optional.</param>
    public FileDialogService(
        IDialogService dialogs,
        IElementSearchService search,
        IElementActionService actions,
        IPopupService popups,
        INativeWindowWrapper windows,
        IInputTargetGuard guard,
        IInputSession session,
        IWindowService? windowService = null)
    {
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _search = search ?? throw new ArgumentNullException(nameof(search));
        _actions = actions ?? throw new ArgumentNullException(nameof(actions));
        _popups = popups ?? throw new ArgumentNullException(nameof(popups));
        _windows = windows ?? throw new ArgumentNullException(nameof(windows));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _windowService = windowService;
    }

    /// <summary>How often the dialog is checked while the call waits for it to close.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How long a save waits, after its dialog closed, for the application to write the file at the path before it also
    /// looks for the save elsewhere (a longer name in the path's folder, the same name in another folder); at most what is
    /// left of the call's time. The application writes the file once the dialog returns. The file at the path is waited
    /// for until the call's time is used up.
    /// </summary>
    public TimeSpan WriteWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long one look at files outside the path (another place a save lands in, the path's folder listed) may take; a
    /// place that does not answer in time, such as a folder on a share that cannot be reached, is left out.
    /// </summary>
    public TimeSpan PlaceWait { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Whether a folder exists (Directory.Exists); a test's stand-in for a folder that does not answer.</summary>
    public Func<string, bool> FolderExists { get; init; } = Directory.Exists;

    /// <summary>
    /// The folders applications save in by default, the user's Documents and Desktop folders: where a save is looked for,
    /// besides the folder the dialog showed, when no file was written at the path (see <see cref="NoteOtherPlacesAsync"/>).
    /// </summary>
    public IReadOnlyList<string> UsualSaveFolders { get; init; } =
    [
        .. new[] { Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.DesktopDirectory }
            .Select(Environment.GetFolderPath).Where(folder => folder.Length > 0)
    ];

    /// <inheritdoc />
    public async Task<FileDialogResult> CompleteAsync(FileDialogRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var call = new FileDialogCall(request, Stopwatch.StartNew());
        if (request.Window == nint.Zero)
        {
            // The file dialog in front may be another application's, which would then open the path or save its own
            // document under it: as respond_to_dialog presses only in a dialog named, the file dialog must be named
            return call.Fail(ToolErrorReporting.InvalidArgumentsErrorCode,
                "file_dialog needs the file dialog named: handle (the openedPopup of the menu item or button that opened it, or " +
                "a handle from wait_for_window or get_active_popups) or window (the application's window, whose modal file " +
                "dialog is completed; {\"foreground\": true} alone names none). The file dialog in front is not taken unnamed: " +
                "it may be another application's. Nothing was done.");
        }

        var path = FileDialogPaths.Check(request.Path, request.Action, request.Overwrite);
        if (path.FullPath is not { } fullPath)
        {
            return call.Fail(path.ErrorCode!, path.Error!);
        }

        try
        {
            InputGateToolFilter.ThrowIfPaused(_session);
        }
        catch (ToolErrorException ex)
        {
            return call.Fail(ex.ErrorCode, ex.Message);
        }

        var location = _dialogs.Locate(request.Window);
        if (!location.Found)
        {
            return call.Fail(location.ErrorCode!, location.Error!);
        }

        var dialog = location.Dialog;
        call.Dialog = dialog;
        NoteWindow(dialog);
        var allowed = _guard.CheckTarget(InputTarget.Window(dialog, request.AllowHostTarget) with { ConfirmedHost = request.ConfirmedHost });
        if (!allowed.Allowed)
        {
            return call.Fail(allowed.ErrorCode.ToString(), $"{allowed.Error} Nothing was read or typed.");
        }

        // 1. The file name box, by the control ids only a file dialog has
        var box = await FindFileNameBoxAsync(call, cancellationToken).ConfigureAwait(false);
        if (box.Failure != null)
        {
            return box.Failure;
        }

        // 2. The full path in the file name box, read back
        if (await PutPathAsync(call, box.Ref!, fullPath, cancellationToken).ConfigureAwait(false) is { } notPut)
        {
            return notPut;
        }

        call.FinalPath = fullPath;

        // 3. The default button, by its id
        var button = await FindDefaultButtonAsync(call, cancellationToken).ConfigureAwait(false);
        if (button.Failure != null)
        {
            return button.Failure;
        }

        var before = _popups.GetPopups(dialog).Select(p => p.Handle).ToHashSet();
        call.FileBefore = FileStamp.Of(fullPath);
        if (request.Action == FileDialogAction.Save)
        {
            await NoteOtherPlacesAsync(call, fullPath, cancellationToken).ConfigureAwait(false);
        }

        var pressTimeout = call.StepTimeout < PressTimeout ? call.StepTimeout : PressTimeout;
        var pressed = await _actions.ActAsync(new ElementActionRequest(
            button.Ref!, ElementActionKind.Invoke, AllowHostTarget: request.AllowHostTarget, Timeout: pressTimeout) { ConfirmedHost = request.ConfirmedHost },
            cancellationToken).ConfigureAwait(false);
        nint pending = nint.Zero;
        if (!pressed.Success)
        {
            if (pressed.ErrorCode != nameof(UIElementErrorCode.ActionTimedOut))
            {
                return call.Fail(pressed.ErrorCode ?? nameof(UIElementErrorCode.ActionFailed),
                    $"The dialog's default button was not pressed: {pressed.Error} The path is in its file name box.");
            }

            // Sent, but the press had not returned: the dialog is watched below
            call.Warnings.Add("The default button's press had not returned after " +
                              $"{pressTimeout.TotalMilliseconds:0} ms; the dialog was watched to see whether it closed.");
        }
        else if (pressed.Status == ElementActionStatus.InvokedPendingModal && pressed.OpenedPopup is { } opened)
        {
            // The press waits for the prompt it opened
            pending = (nint)opened.Handle;
        }

        // 4. Wait for the dialog to close, answering one replace prompt
        return await WaitAsync(call, dialog, before, pending, cancellationToken).ConfigureAwait(false);
    }

    private async Task<FileDialogResult> WaitAsync(
        FileDialogCall call, nint dialog, HashSet<nint> before, nint pending, CancellationToken cancellationToken)
    {
        var request = call.Request;
        while (true)
        {
            if (!_windows.IsWindow(dialog) || !_windows.IsWindowVisible(dialog))
            {
                return request.Action == FileDialogAction.Save
                    ? await SavedAsync(call, cancellationToken).ConfigureAwait(false)
                    : call.Succeed();
            }

            var prompt = pending != nint.Zero && _windows.IsWindow(pending) ? pending : NewPromptOf(dialog, before);
            pending = nint.Zero;
            if (prompt != nint.Zero)
            {
                before.Add(prompt);

                // The prompt is checked as a target before it is read, as the dialog was: a prompt of another process (a
                // credential prompt of a network drive) that the user's policy denies is neither read nor answered
                var promptAllowed = _guard.CheckTarget(InputTarget.Window(prompt, request.AllowHostTarget) with { ConfirmedHost = request.ConfirmedHost });
                if (!promptAllowed.Allowed)
                {
                    return call.Fail(promptAllowed.ErrorCode.ToString(),
                        $"The dialog opened a prompt (handle {(long)prompt}) that is refused as a target: {promptAllowed.Error} It was " +
                        "neither read nor answered; the file dialog is still open.");
                }

                var read = await _dialogs.ReadAsync(prompt, call.StepTimeout, cancellationToken).ConfigureAwait(false);
                if (read.Content is not { } content)
                {
                    return call.Fail(nameof(UIElementErrorCode.DialogNotCompleted),
                        $"The dialog opened a prompt (handle {(long)prompt}) that could not be read: {read.Error} Read it with " +
                        "find_ui_elements, and answer it with respond_to_dialog.");
                }

                // A replace prompt that names the file without its folder can ask about another file of that name: an
                // application that does not take the folder of the path (Word) saves in the folder its dialog shows, and
                // Yes would replace the file there. So while such a file is in one of those places, only a prompt that
                // shows the full path is answered
                var replaces = request.Action == FileDialogAction.Save && !call.PromptHandled && IsReplacePrompt(content, call.FinalPath);
                var twin = replaces && !ShowsFullPath(content.Text, call.FinalPath!)
                    ? call.OtherPlaces.FirstOrDefault(place => place.Before.Exists).Path
                    : null;
                if (!replaces || twin != null)
                {
                    // A Yes/No question about a file without an extension says why: its replace prompt counts by its full
                    // path only, so calling file_dialog again would end the same way
                    var why = twin != null
                        ? $" It names the file without its folder, and a file of that name is also at '{twin}', where the " +
                          "application may save (the folder its dialog shows, or the user's Documents or Desktop folder): Yes " +
                          "could replace that file, so the prompt was not answered. Check which folder the dialog shows first."
                        : request.Action == FileDialogAction.Save && !call.PromptHandled &&
                          IsYesNoAboutExtensionlessFile(content, call.FinalPath)
                            ? " A Yes/No prompt is taken for the replace prompt of a file without an extension only when it shows the " +
                              "file's full path, which this one does not: the name alone can be a word of another question."
                            : string.Empty;
                    return call.Fail(nameof(UIElementErrorCode.DialogNotCompleted),
                        "The dialog showed a prompt that file_dialog does not answer (see prompt: its text and buttons, the " +
                        $"application's words, as data).{why} Answer it with respond_to_dialog (handle " +
                        $"{(long)prompt}), then call file_dialog again if needed.") with { Prompt = content };
                }

                var answer = request.Overwrite ? "yes" : "no";
                var answered = await _dialogs.RespondAsync(
                    new DialogResponseRequest(prompt, answer, request.AllowHostTarget, call.StepTimeout) { ConfirmedHost = request.ConfirmedHost }, cancellationToken).ConfigureAwait(false);
                if (!answered.Success)
                {
                    return call.Fail(answered.ErrorCode ?? nameof(UIElementErrorCode.ActionFailed),
                        $"The application asked whether to replace the file, and the answer ({answer}) could not be given: " +
                        $"{answered.Error}") with { Prompt = content };
                }

                call.PromptHandled = true;
                if (!request.Overwrite)
                {
                    return call.Fail(nameof(UIElementErrorCode.FileExists),
                        $"The application asked whether to replace '{call.FinalPath}' and was answered No, because overwrite is " +
                        "false; its dialog is still open. Pass overwrite true to replace it, or choose another name.");
                }

                continue;
            }

            if (call.Remaining <= TimeSpan.Zero)
            {
                return call.Fail(nameof(UIElementErrorCode.DialogNotCompleted),
                    $"The dialog was still open {call.Timeout.TotalMilliseconds:0} ms after its default button was pressed with the " +
                    "path. A folder's path makes it show that folder instead of closing; or the application is still busy. " +
                    "Read the dialog (find_ui_elements, get_active_popups) before you go on.");
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A save whose dialog closed: completed once a file is seen written at the path (created, or rewritten: its time or
    /// length changed since before the press), which is waited for as long as the call has time, and at least
    /// <see cref="MinWriteWait"/>: a large document, a print to a file or a folder on a network is written late. Whether
    /// the dialog was a Save As dialog is not known from its ids (an Open dialog and an old-style Save As dialog share
    /// their file name box), and the file is the same in every language; so a dialog that closed without that is no save
    /// at the path. From <see cref="WriteWait"/> on the save is also looked for elsewhere (<see cref="LookElsewhere"/>),
    /// and the one file found there settles it: a longer name in the path's folder is the save, under the name the
    /// application made of the path's (completed, with that file as finalPath and a warning), and the path's name in
    /// another place a save lands in (<see cref="NoteOtherPlacesAsync"/>: the application did not take the path's folder),
    /// or the name the box held before a path set without typing in the folder the dialog showed (the application did not
    /// take the name), fails with FileSavedElsewhere and the file as savedPath. With several such files, or none when the
    /// time is used up, the call fails with SaveNotConfirmed.
    /// </summary>
    private async Task<FileDialogResult> SavedAsync(FileDialogCall call, CancellationToken cancellationToken)
    {
        var path = call.FinalPath!;
        var remaining = call.Remaining;
        var left = remaining < MinWriteWait ? MinWriteWait : remaining;
        var nextLook = left < WriteWait ? left : WriteWait;
        var looks = true;
        IReadOnlyList<string> found = [];
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var now = FileStamp.Of(path);
            if (now.Exists && now != call.FileBefore)
            {
                return call.Succeed();
            }

            var elapsed = clock.Elapsed;
            var last = elapsed >= left;
            if (looks && (last || elapsed >= nextLook))
            {
                // The path's folder is listed for it, so not at every poll
                nextLook = elapsed + (5 * PollInterval);
                var look = await WithinAsync(() => LookElsewhere(call, path), cancellationToken).ConfigureAwait(false);
                if (look == null)
                {
                    // A place stopped answering: only the path is waited for from here on
                    looks = false;
                }
                else
                {
                    // A name found by its start counts once it is no longer being written: a file that still grows can be
                    // the application's temporary file (report.pdf.part), which it renames to the path when it is done
                    var longer = look.LongerNames;
                    var held = look.HeldNames;
                    if (longer.Count > 0 || held.Count > 0)
                    {
                        await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                        longer = [.. longer.Where(file => FileStamp.Of(file.Path) == file.Stamp)];
                        held = [.. held.Where(file => FileStamp.Of(file.Path) == file.Stamp)];
                    }

                    found = [.. longer.Concat(held).Select(file => file.Path).Concat(look.OtherPlaces).Distinct(StringComparer.OrdinalIgnoreCase)];
                    if (found is [var only] && look.OtherPlaces.Count == 1)
                    {
                        return call.Fail(nameof(UIElementErrorCode.FileSavedElsewhere),
                            $"The dialog closed, but {NotWritten(call, elapsed)}. A file of that name was written at savedPath " +
                            "meanwhile: the application saved in the folder its dialog showed (or its default folder), not in the " +
                            "folder of the path. Use or move that file.") with { SavedPath = only };
                    }

                    if (found is [var saved] && longer.Count == 1)
                    {
                        call.Warnings.Add($"The application added to the file name: {NotWritten(call, elapsed, $"'{path}'")}, and '{saved}' was " +
                                          "written meanwhile, the only file in that folder whose name is the path's file name with " +
                                          "more after a full stop (an extension of the dialog's file type). finalPath is that file.");
                        call.FinalPath = saved;
                        return call.Succeed();
                    }

                    if (found is [var underTheOldName])
                    {
                        return call.Fail(nameof(UIElementErrorCode.FileSavedElsewhere),
                            $"The dialog closed, but {NotWritten(call, elapsed)}. The application ignored the name set in its file " +
                            "name box: it wrote savedPath meanwhile, under the name the box held before the path was set, in the " +
                            "folder its dialog showed. Use or move that file.") with { SavedPath = underTheOldName };
                    }
                }
            }

            if (last)
            {
                break;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        var notWritten = NotWritten(call, left);
        if (found.Count > 1)
        {
            return call.Fail(nameof(UIElementErrorCode.SaveNotConfirmed),
                $"The dialog closed, but {notWritten}. Several files that can be the save were written meanwhile, and which one it " +
                $"is cannot be told: {string.Join(", ", found.Select(file => $"'{file}'"))} (a longer name in the path's folder, " +
                "the path's file name in the folder the dialog showed or a default folder, or the name the file name box held " +
                "before in the folder the dialog showed). This is no confirmed save: check them before you rely on one or save again.");
        }

        return call.Fail(nameof(UIElementErrorCode.SaveNotConfirmed), "The dialog closed, but " + (call.FileBefore.Exists
            ? $"{notWritten}: the dialog may have been an Open dialog, which only read it, or the application writes the file " +
              "later. This is no confirmed save: check the file before you rely on it or save again."
            : $"{notWritten}, and no file that can be the save was found (a longer name in its folder; its name in the folder the " +
              "dialog showed, Documents or Desktop): the application may have saved under another name or in another folder, " +
              "writes the file later, or the dialog was an Open dialog. This is no confirmed save: check the file (or the window " +
              "title) before you rely on it or save again."));
    }

    /// <summary>That the file at the path (named as <paramref name="at"/>) was not seen written in the time waited, for a message.</summary>
    private static string NotWritten(FileDialogCall call, TimeSpan waited, string at = "finalPath") => call.FileBefore.Exists
        ? $"the file at {at} was not rewritten within {waited.TotalMilliseconds:0} ms (its time and length are unchanged)"
        : $"no file was written at {at} within {waited.TotalMilliseconds:0} ms";

    /// <summary>
    /// Notes, before a save's press, what tells afterwards where a save went that is not seen at the path. The other
    /// places a save lands in when the application does not take the folder of the path (Word's Save As dialog saved
    /// under the path's file name in the folder it showed): the path's file name in the folder the dialog shows, when its
    /// address bar names it by its path (<see cref="AddressOf"/>), and in each of <see cref="UsualSaveFolders"/>, with the
    /// file there as it is now. The longer names in the path's folder (<see cref="NamesFrom"/>). And, when the path was
    /// set without typing, the files in the folder the dialog shows under the name its file name box held before, with or
    /// without more after a full stop: where an application saves that ignores a name set that way (Word). None of it is
    /// needed to save, so none of it may hold the press up: the address bar is searched for <see cref="AddressBarTimeout"/>
    /// at most, the places are read side by side off the calling thread (<see cref="WithinAsync"/>), and an address bar
    /// that cannot be read, a folder that does not exist and a place that does not answer in time are left out.
    /// </summary>
    private async Task NoteOtherPlacesAsync(FileDialogCall call, string fullPath, CancellationToken cancellationToken)
    {
        var bars = await _search.FindAsync(new ElementQuery(call.Dialog, ControlTypes: ["ToolBar"], MaxResults: MaxEdits,
            Timeout: AddressBarTimeout, Scope: ElementSearchScope.Window), cancellationToken).ConfigureAwait(false);
        string[] shown = bars.Success ? [.. (bars.Elements ?? []).Select(bar => AddressOf(bar.Name)).OfType<string>()] : [];
        var name = Path.GetFileName(fullPath);
        var places = shown.Concat(UsualSaveFolders)
            .Select(folder => (Folder: folder, Path: Path.Combine(folder, name)))
            .Where(place => !string.Equals(place.Path, fullPath, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(place => place.Path, StringComparer.OrdinalIgnoreCase)
            .Select(place => WithinAsync<OtherPlace?>(
                () => FolderExists(place.Folder) ? new OtherPlace(place.Path, FileStamp.Of(place.Path)) : null, cancellationToken))
            .ToArray();
        var heldNames = shown.Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(folder => call.HeldBefore.Select(held => (Folder: folder, Name: held)))
            .Select(place => WithinAsync(
                () => FolderExists(place.Folder) ? new HeldName(place.Folder, place.Name, NamesFrom(place.Folder, place.Name, itself: true)) : null,
                cancellationToken))
            .ToArray();
        var longerNames = WithinAsync(() => NamesFrom(Path.GetDirectoryName(fullPath)!, name), cancellationToken);
        call.OtherPlaces = [.. (await Task.WhenAll(places).ConfigureAwait(false)).OfType<OtherPlace>()];
        call.HeldNames = [.. (await Task.WhenAll(heldNames).ConfigureAwait(false)).OfType<HeldName>()];
        call.LongerNames = await longerNames.ConfigureAwait(false);
    }

    /// <summary>
    /// A read of files off the calling thread, waited for <see cref="PlaceWait"/> at most: a folder on a share that cannot
    /// be reached holds a read up for far longer than the call may take, and no cancellation ends it. Null when it did not
    /// answer in time; the read then ends by itself, unheeded.
    /// </summary>
    private async Task<T?> WithinAsync<T>(Func<T> read, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(read, CancellationToken.None).WaitAsync(PlaceWait, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return default;
        }
    }

    /// <summary>
    /// The files in a folder whose name is <paramref name="name"/> with more after a full stop ("notes.txt" and
    /// "notes.tar.gz" for "notes"): what an application writes that adds the extension of its file type to the name. With
    /// <paramref name="itself"/> also the file of that very name. None when the folder cannot be read.
    /// </summary>
    private static Dictionary<string, FileStamp> NamesFrom(string folder, string name, bool itself = false)
    {
        var files = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var start = name + ".";
            foreach (var file in Directory.EnumerateFiles(folder, name + "*"))
            {
                var found = Path.GetFileName(file);
                if ((found.StartsWith(start, StringComparison.OrdinalIgnoreCase) || (itself && found.Equals(name, StringComparison.OrdinalIgnoreCase))) &&
                    FileStamp.Of(file) is { Exists: true } stamp)
                {
                    files[file] = stamp;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // What was read so far is what is known
        }

        return files;
    }

    /// <summary>
    /// The files written since the press that can be the save not seen at the path: the longer names in the path's folder
    /// that are new or changed (not looked for when they could not be read before the press), the other places whose
    /// file is new or changed, and the new or changed files under a name the file name box held before
    /// (<see cref="HeldName"/>).
    /// </summary>
    private static Elsewhere LookElsewhere(FileDialogCall call, string path) => new(
        call.LongerNames is { } before ? WrittenSince(before, Path.GetDirectoryName(path)!, Path.GetFileName(path), path) : [],
        [.. call.OtherPlaces.Where(place => FileStamp.Of(place.Path) is { Exists: true } now && now != place.Before).Select(place => place.Path)],
        [.. call.HeldNames.SelectMany(held => WrittenSince(held.Before, held.Folder, held.Name, path, itself: true))]);

    /// <summary>The files of <see cref="NamesFrom"/> that are new or changed since <paramref name="before"/>, the path's own file left out.</summary>
    private static (string Path, FileStamp Stamp)[] WrittenSince(
        IReadOnlyDictionary<string, FileStamp> before, string folder, string name, string path, bool itself = false) =>
    [
        .. NamesFrom(folder, name, itself)
            .Where(file => !string.Equals(file.Key, path, StringComparison.OrdinalIgnoreCase) &&
                           (!before.TryGetValue(file.Key, out var was) || was != file.Value))
            .Select(file => (file.Key, file.Value))
    ];

    /// <summary>
    /// The folder a file dialog's address bar names: its name ends in the folder's path ("Address: C:\Users\me\Documents",
    /// the word in front in the dialog's language), from the drive letter on. Null for another toolbar, and for an address
    /// shown as a name only ("Address: Documents"): only a path on a drive letter counts. Whether the folder exists is for
    /// the caller to read.
    /// </summary>
    private static string? AddressOf(string? toolBarName)
    {
        if (toolBarName == null)
        {
            return null;
        }

        var colon = toolBarName.IndexOf(":\\", StringComparison.Ordinal);
        return colon < 1 || !char.IsAsciiLetter(toolBarName[colon - 1]) ? null : toolBarName[(colon - 1)..].Trim();
    }

    /// <summary>
    /// Puts the path in the file name box and reads it back; the call's failure, with nothing pressed, when the box does
    /// not hold it then. A save types the path (focus, select all, the path as keys), as a person enters it: Word's Save As
    /// dialog reads a path set through the Value pattern back as held and still saves under the name and in the folder it
    /// showed, so for a save a box that holds a name set that way proves nothing. An open sets it through the Value
    /// pattern, which Open dialogs take (Word's too). The other way is the second try when the first left the box without
    /// the path; for a save also when the path could not be typed for one of <see cref="TypingFailures"/>. A save whose
    /// path was set without typing says so in a warning unless it is then seen at the path, and notes the name the box
    /// held before (<see cref="FileDialogCall.HeldBefore"/>). Nothing is typed into a dialog of the agent's host: the
    /// user's yes was to the path set directly.
    /// </summary>
    private async Task<FileDialogResult?> PutPathAsync(FileDialogCall call, string box, string fullPath, CancellationToken cancellationToken)
    {
        var request = call.Request;
        var save = request.Action == FileDialogAction.Save;
        ElementValueMode[] ways = request.ConfirmedHost != null ? [ElementValueMode.Value]
            : save ? [ElementValueMode.Type, ElementValueMode.Value]
            : [ElementValueMode.Value, ElementValueMode.Type];
        var heldBefore = new List<string>();
        var without = new List<string>();
        foreach (var way in ways)
        {
            var put = await SetPathAsync(call, box, fullPath, way, cancellationToken).ConfigureAwait(false);
            if (put.Before is { Value: { } before, ValueTruncated: not true })
            {
                heldBefore.Add(before.Trim());
            }

            var how = way == ElementValueMode.Type ? "typed into it" : "set through its Value pattern";
            if (!put.Success)
            {
                if (way == ElementValueMode.Type && way != ways[^1] && TypingFailures.Contains(put.ErrorCode))
                {
                    without.Add($"the path could not be {how} ({put.ErrorCode}: {put.Error})");
                    continue;
                }

                return call.Fail(put.ErrorCode ?? nameof(UIElementErrorCode.ActionFailed), without.Count == 0
                    ? $"The path could not be put in the dialog's file name box: {put.Error} Nothing was pressed."
                    : $"The dialog's file name box does not hold the path ({string.Join(", and ", without)}), and the path could " +
                      $"not be {how} instead: {put.Error} Nothing was pressed.");
            }

            if (put.OutcomeVerified != true)
            {
                without.Add($"the box {Held(put)} after the path was {how}");
                continue;
            }

            if (save && way == ElementValueMode.Value)
            {
                call.SetWithoutTyping =
                    "The path was put in the dialog's file name box through its Value pattern, not typed: " +
                    $"{(without.Count == 0 ? "nothing is typed into a dialog of the agent's host" : string.Join(", and ", without))}. " +
                    "Some applications (Microsoft Word) ignore a name set that way and save under the name and in the folder " +
                    "their dialog showed.";
                call.HeldBefore = [.. heldBefore.Where(IsFileName).Distinct(StringComparer.OrdinalIgnoreCase)];
            }
            else if (without.Count > 0)
            {
                call.Warnings.Add($"The dialog's file name box did not hold the path at first ({string.Join(", and ", without)}), so " +
                                  $"the path was {how}; it holds the path now.");
            }

            return null;
        }

        return call.Fail(nameof(UIElementErrorCode.FileNameNotSet),
            $"The dialog's file name box does not hold the path: {string.Join(", and ", without)}. The default button was not " +
            $"pressed.{(request.ConfirmedHost != null ? " The path is not typed into a dialog of the agent's host." : string.Empty)} " +
            "Read the dialog (find_ui_elements) before you go on.");
    }

    /// <summary>Whether a text the file name box held is a file's name alone, with no folder in front: what a save under it in the folder shown is looked for by.</summary>
    private static bool IsFileName(string held) => held.Length > 0 && held.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    /// <summary>
    /// What the file name box held after the path was put in it, for a message: "holds '...'" (the application's text, as
    /// data; the first 200 characters of a longer one), or that it could not be read back.
    /// </summary>
    private static string Held(ElementActionResult put) =>
        put.OutcomeVerified == null || put.After?.Value is not { } value
            ? "could not be read back"
            : $"holds '{value}'{(put.After.ValueTruncated == true ? " (its first 200 characters)" : string.Empty)}";

    /// <summary>Puts the path in the file name box one way: through its Value pattern, or typed (focus, select all, the path as keys).</summary>
    private Task<ElementActionResult> SetPathAsync(
        FileDialogCall call, string box, string fullPath, ElementValueMode mode, CancellationToken cancellationToken) =>
        _actions.ActAsync(
            new ElementActionRequest(box, ElementActionKind.SetValue, fullPath, mode, AllowHostTarget: call.Request.AllowHostTarget,
                Timeout: call.StepTimeout) { ConfirmedHost = call.Request.ConfirmedHost },
            cancellationToken);

    /// <summary>A dialog the file dialog opened after the press (not one seen before), or zero.</summary>
    private nint NewPromptOf(nint dialog, IReadOnlySet<nint> before) =>
        _popups.GetPopups(dialog).FirstOrDefault(p => p.Kind == PopupKind.Dialog && !before.Contains(p.Handle))?.Handle ?? nint.Zero;

    /// <summary>
    /// The replace prompt: a dialog with the standard Yes and No buttons (by id, so in every language), while the file the
    /// path names exists, whose text names that file (<see cref="NamesFile"/>: "report.txt already exists", in any
    /// language). Another Yes/No question (a folder the user may not write to: save in Documents instead?, or an
    /// application's own question) does not name the file, so it is not taken for it: it is handed back, neither answered
    /// Yes with overwrite nor reported as FileExists.
    /// </summary>
    private static bool IsReplacePrompt(DialogContent content, string? path) =>
        path != null && File.Exists(path) && AsksYesOrNo(content) && NamesFile(content.Text, path);

    /// <summary>
    /// A Yes/No question while a file without an extension (<see cref="HasExtension"/>) is at the path: its replace prompt
    /// if it shows the full path (<see cref="NamesFile"/>), and else handed back with the reason, since its name alone does
    /// not count.
    /// </summary>
    private static bool IsYesNoAboutExtensionlessFile(DialogContent content, string? path) =>
        path != null && !HasExtension(path) && File.Exists(path) && AsksYesOrNo(content);

    /// <summary>Whether the prompt has the standard Yes and No buttons (by id, so in every language).</summary>
    private static bool AsksYesOrNo(DialogContent content) =>
        content.Buttons.Any(b => b.Standard == "yes") && content.Buttons.Any(b => b.Standard == "no");

    /// <summary>
    /// Whether the text names the file: its name with its extension ("report.txt already exists", the prompt of a Save As
    /// dialog), or its full path, with or without the extension ("C:\Users\me\report.txt", an old-style dialog's prompt; a
    /// hidden extension leaves the folder in front), as a whole name (not part of a longer one such as "myreport.txt",
    /// "report.txtx" or "report.txt.bak"), ignoring case. A file name is the same in every language, unlike the prompt's
    /// words, which are never read. The name without its extension alone ("report"), quoted or not, does not count: it can be
    /// a word of another question ("save", "Documents", "a", "instead": the words of "save in the Documents folder instead?"
    /// that a file can be named), and no length or quoting tells such a word from a file's name. A replace prompt that shows
    /// only that is handed back unanswered, as any other prompt. For the same reason a file without an extension counts only
    /// by its full path: its name is such a bare word ("save" in C:\Program Files\X\save), and so is a name whose
    /// "extension" holds a blank (<see cref="HasExtension"/>).
    /// </summary>
    private static bool NamesFile(IReadOnlyList<string> text, string path) =>
        ShowsFullPath(text, path) || (HasExtension(path) && text.Any(line => HasWholeName(line, Path.GetFileName(path))));

    /// <summary>
    /// Whether the text shows the file's full path, with or without its extension, as a whole name: the one way a prompt
    /// tells the file from a file of the same name in another folder.
    /// </summary>
    private static bool ShowsFullPath(IReadOnlyList<string> text, string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var pathWithoutExtension = HasExtension(path) && stem.Length > 0 ? Path.Join(Path.GetDirectoryName(path), stem) : null;
        return text.Any(line => HasWholeName(line, path) || (pathWithoutExtension != null && HasWholeName(line, pathWithoutExtension)));
    }

    /// <summary>
    /// Whether the file's name ends in an extension that keeps it from being a run of a prompt's words: a full stop and
    /// something after it with no blank in it ("report.txt"). Not a name without one ("save"; "save." ends in a full stop
    /// only), nor one whose "extension" holds a blank: "location. Contact" is words of the permission prompt ("save in this
    /// location. Contact the administrator").
    /// </summary>
    private static bool HasExtension(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Length > 1 && !extension.Any(char.IsWhiteSpace);
    }

    private static bool HasWholeName(string text, string name)
    {
        if (name.Length == 0)
        {
            return false;
        }

        for (var at = text.IndexOf(name, StringComparison.OrdinalIgnoreCase); at >= 0;
             at = text.IndexOf(name, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            if (!ContinuesBefore(text, at) && !ContinuesAfter(text, at + name.Length))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the name that starts at <paramref name="at"/> is the end of a longer one: "my" in "myreport.txt", "my." in
    /// "my.report.txt", "新" in "新報告書.txt", "नया" in "नयारिपोर्ट.txt". Any letter, digit or combining mark continues it, in
    /// every script (<see cref="IsNamePart"/>): no prompt writes its words onto the front of a name, so the exception
    /// <see cref="ContinuesNameAfter"/> makes for scripts written without spaces holds only after it, and before it would take
    /// a longer name that ends with the file's for the file.
    /// </summary>
    private static bool ContinuesBefore(string text, int at) =>
        at > 0 && (ContinuesNameBefore(text, at) || (text[at - 1] == '.' && at > 1 && ContinuesNameBefore(text, at - 1)));

    /// <summary>
    /// Whether the character in front of <paramref name="at"/> continues the name that starts there (<see cref="IsNamePart"/>),
    /// read as a whole code point, so a letter outside the Basic Multilingual Plane (a surrogate pair, no letter as two
    /// halves) counts as the letter it is. Half of a pair cannot be told, so it continues the name.
    /// </summary>
    private static bool ContinuesNameBefore(string text, int at) =>
        Rune.DecodeLastFromUtf16(text.AsSpan(0, at), out var rune, out _) == OperationStatus.Done
            ? IsNamePart(rune)
            : char.IsSurrogate(text[at - 1]);

    /// <summary>
    /// Whether the name that ends at <paramref name="end"/> is the start of a longer one: "x" in "report.txtx", ".bak" in
    /// "report.txt.bak", ".docx" after the path without the extension. A full stop that ends the sentence is no part of it.
    /// </summary>
    private static bool ContinuesAfter(string text, int end) =>
        end < text.Length &&
        (ContinuesNameAfter(text, end) || (text[end] == '.' && end + 1 < text.Length && ContinuesNameAfter(text, end + 1)));

    /// <summary>
    /// Whether the character at <paramref name="at"/> continues a name in front of it (<see cref="IsNamePart"/>), read as a
    /// whole code point as <see cref="ContinuesNameBefore"/> reads it (half of a pair continues it). Not a letter of a script
    /// written without spaces between words (Chinese, Japanese) or one whose particles are written onto the noun (Korean):
    /// there the prompt's next word follows the name at once ("report.txtは既に存在します", "report.txt이(가) 이미 있습니다").
    /// </summary>
    private static bool ContinuesNameAfter(string text, int at) =>
        Rune.DecodeFromUtf16(text.AsSpan(at), out var rune, out _) == OperationStatus.Done
            ? IsNamePart(rune) && !IsWrittenWithoutSpaces(rune)
            : char.IsSurrogate(text[at]);

    /// <summary>
    /// A character that is part of a file name next to it: a letter, a digit, '_' or '-', or a combining mark, which belongs
    /// to the letter in front of it (a vowel sign of Devanagari, a tone mark of Thai, an accent written as a mark of its own).
    /// </summary>
    private static bool IsNamePart(Rune rune) =>
        Rune.IsLetterOrDigit(rune) || rune.Value is '_' or '-' ||
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark;

    /// <summary>
    /// Hangul Jamo, the CJK and kana blocks with their symbols (U+2E80 to U+9FFF), Hangul syllables and Jamo extensions, the
    /// CJK compatibility ideographs, the full-width and half-width forms, and the CJK ideographs outside the Basic
    /// Multilingual Plane (planes 2 and 3).
    /// </summary>
    private static bool IsWrittenWithoutSpaces(Rune rune) =>
        rune.IsBmp ? IsWrittenWithoutSpaces((char)rune.Value) : rune.Value is >= 0x20000 and <= 0x3FFFF;

    private static bool IsWrittenWithoutSpaces(char c) =>
        c is (>= '\u1100' and <= '\u11FF') or (>= '\u2E80' and <= '\u9FFF') or (>= '\uA960' and <= '\uA97F') or
            (>= '\uAC00' and <= '\uD7FF') or (>= '\uF900' and <= '\uFAFF') or (>= '\uFF00' and <= '\uFFEF');

    /// <summary>
    /// The ref of the file name box, found by the control ids that mark a file dialog, so the path is never typed into
    /// another dialog's Edit (a rename box, a Find What box): the Edit inside the file name ComboBox (1148 or
    /// FileNameControlHost; that ComboBox when it has none), else an Edit 1148, else an old-style dialog's Edit 1152 next to
    /// its file type or drive ComboBox. DialogNotFound, with nothing typed, otherwise.
    /// </summary>
    private async Task<Found> FindFileNameBoxAsync(FileDialogCall call, CancellationToken cancellationToken)
    {
        var dialog = call.Dialog;
        var combos = await FindAsync(new ElementQuery(dialog, ControlTypes: ["ComboBox"], MaxResults: MaxEdits, Timeout: call.StepTimeout,
            Scope: ElementSearchScope.Window), call, cancellationToken).ConfigureAwait(false);
        if (combos.Failure != null)
        {
            return combos;
        }

        var comboList = combos.Result!.Elements ?? [];
        foreach (var id in FileNameComboIds)
        {
            if (comboList.FirstOrDefault(e => e.AutomationId == id && e.Ref != null) is not { } combo)
            {
                continue;
            }

            if (id == SaveFileNameComboId && call.Request.Action == FileDialogAction.Open)
            {
                // Only a Save As dialog has this box (an Open dialog's is 1148, which an old-style Save As dialog shares, so
                // only this direction is known): its default button would save over the file to open
                var saveTitle = _windows.GetWindowText(dialog);
                return new Found(null, call.Fail(nameof(UIElementErrorCode.DialogNotFound),
                    $"Window {(long)dialog}{(string.IsNullOrEmpty(saveTitle) ? string.Empty : $" ('{Cut(saveTitle, DialogService.MaxTitleLength)}')")} " +
                    $"is a Save As dialog (its file name box is {SaveFileNameComboId}), not an Open dialog: its default button would " +
                    "save over the file to open. Nothing was typed. Pass action save to save under the path, or name the Open " +
                    "dialog."));
            }

            var inner = await FindAsync(new ElementQuery(dialog, WithinRef: combo.Ref, ControlTypes: ["Edit"], MaxResults: 2,
                Timeout: call.StepTimeout), call, cancellationToken).ConfigureAwait(false);
            return inner.Result?.Elements?.FirstOrDefault(e => e.Ref != null) is { } innerEdit
                ? new Found(innerEdit.Ref, null)
                : new Found(combo.Ref, null);
        }

        var edits = await FindAsync(new ElementQuery(dialog, ControlTypes: ["Edit"], MaxResults: MaxEdits, Timeout: call.StepTimeout,
            Scope: ElementSearchScope.Window), call, cancellationToken).ConfigureAwait(false);
        if (edits.Failure != null)
        {
            return edits;
        }

        var editList = edits.Result!.Elements ?? [];
        if (editList.FirstOrDefault(e => e.AutomationId == FileNameEditId && e.Ref != null) is { } edit)
        {
            return new Found(edit.Ref, null);
        }

        if (comboList.Any(c => OldStyleComboIds.Contains(c.AutomationId)) &&
            editList.FirstOrDefault(e => e.AutomationId == OldStyleEditId && e.Ref != null) is { } oldStyle)
        {
            return new Found(oldStyle.Ref, null);
        }

        var title = _windows.GetWindowText(dialog);
        return new Found(null, call.Fail(nameof(UIElementErrorCode.DialogNotFound),
            $"Window {(long)dialog}{(string.IsNullOrEmpty(title) ? string.Empty : $" ('{Cut(title, DialogService.MaxTitleLength)}')")} " +
            $"has no file name box of a file dialog (the Edit of ComboBox {string.Join(" or ", FileNameComboIds)}, an Edit " +
            $"{FileNameEditId}, or an old-style dialog's Edit {OldStyleEditId}), so it is no Open or Save As dialog file_dialog " +
            "can fill. Nothing was typed. Name the file dialog (wait_for_window, get_active_popups), or fill this dialog with " +
            "element_action."));
    }

    /// <summary>The start of a title quoted in a message, at most <paramref name="length"/> characters, never half of a surrogate pair.</summary>
    private static string Cut(string text, int length) => text[..TextPages.FittingLength(text, length, int.MaxValue)];

    /// <summary>The ref of the default button (AutomationId 1, IDOK), which must be the only one.</summary>
    private async Task<Found> FindDefaultButtonAsync(FileDialogCall call, CancellationToken cancellationToken)
    {
        var buttons = await FindAsync(new ElementQuery(call.Dialog, AutomationId: DefaultButtonId, ControlTypes: ["Button", "SplitButton"],
            MaxResults: 2, Timeout: call.StepTimeout, Scope: ElementSearchScope.Window), call, cancellationToken).ConfigureAwait(false);
        if (buttons.Failure != null)
        {
            return buttons;
        }

        var found = buttons.Result!;
        return found.MatchCount == 1 && found.Elements is [{ Ref: { } buttonRef }]
            ? new Found(buttonRef, null)
            : new Found(null, call.Fail(nameof(UIElementErrorCode.ElementNotFound),
                $"The dialog has {(found.MatchCount == 0 ? "no" : found.MatchCount.ToString(System.Globalization.CultureInfo.InvariantCulture))} " +
                $"button with AutomationId {DefaultButtonId} (its Open or Save button), so it was not pressed. The path is in its file " +
                "name box: press the button with element_action."));
    }

    private async Task<Found> FindAsync(ElementQuery query, FileDialogCall call, CancellationToken cancellationToken)
    {
        var result = await _search.FindAsync(query, cancellationToken).ConfigureAwait(false);
        return result.Success
            ? new Found(null, null) { Result = result }
            : new Found(null, call.Fail(result.ErrorCode.ToString(), $"The dialog could not be read: {result.Error}"));
    }

    private void NoteWindow(nint dialog)
    {
        if (_windowService == null)
        {
            return;
        }

        try
        {
            AuditScope.NoteWindow(_windowService.GetWindowInfo(dialog));
        }
        catch (Exception)
        {
            // Only the audit line's title and process depend on it
        }
    }

    /// <summary>What a save can change of the file at a path: whether it exists, its last write time and its length.</summary>
    private readonly record struct FileStamp(bool Exists, DateTime LastWriteTimeUtc, long Length)
    {
        /// <summary>The file's stamp now; none (not existing) when it cannot be read.</summary>
        public static FileStamp Of(string path)
        {
            try
            {
                var file = new FileInfo(path);
                return file.Exists ? new FileStamp(true, file.LastWriteTimeUtc, file.Length) : default;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return default;
            }
        }
    }

    /// <summary>Another place a save can land in, and the file there before the default button was pressed.</summary>
    private readonly record struct OtherPlace(string Path, FileStamp Before);

    /// <summary>
    /// A name the file name box held before a save's path was set without typing, in a folder the dialog showed, and the
    /// files there under it (the name, or the name with more after a full stop) before the default button was pressed.
    /// </summary>
    private sealed record HeldName(string Folder, string Name, IReadOnlyDictionary<string, FileStamp> Before);

    /// <summary>
    /// What <see cref="LookElsewhere"/> found written since the press: longer names in the path's folder, as they are,
    /// other places, and files under a name the box held before, as they are.
    /// </summary>
    private sealed record Elsewhere(
        IReadOnlyList<(string Path, FileStamp Stamp)> LongerNames, IReadOnlyList<string> OtherPlaces,
        IReadOnlyList<(string Path, FileStamp Stamp)> HeldNames);

    /// <summary>A search's result, the ref it found, or the call's failure.</summary>
    private sealed record Found(string? Ref, FileDialogResult? Failure)
    {
        public FindElementsResult? Result { get; init; }
    }

    /// <summary>One call: its request, what it did so far, and its deadline.</summary>
    private sealed class FileDialogCall(FileDialogRequest request, Stopwatch stopwatch)
    {
        public FileDialogRequest Request { get; } = request;

        public TimeSpan Timeout { get; } = request.Timeout ?? DefaultTimeout;

        public nint Dialog { get; set; }

        public string? FinalPath { get; set; }

        public bool PromptHandled { get; set; }

        /// <summary>
        /// Save: the warning that the path was set through the Value pattern, not typed, which an application may ignore
        /// (<see cref="PutPathAsync"/>); null when it was typed. Part of every result but a save seen written.
        /// </summary>
        public string? SetWithoutTyping { get; set; }

        /// <summary>Save, with <see cref="SetWithoutTyping"/>: the file names the box held before the path was put in it.</summary>
        public IReadOnlyList<string> HeldBefore { get; set; } = [];

        /// <summary>Save: where a file under one of <see cref="HeldBefore"/> can be written, as the files there were then (<see cref="NoteOtherPlacesAsync"/>).</summary>
        public IReadOnlyList<HeldName> HeldNames { get; set; } = [];

        /// <summary>The file at the path just before the default button was pressed, to see whether a save wrote it.</summary>
        public FileStamp FileBefore { get; set; }

        /// <summary>Save: where else a file of the path's name can be written, as those files were then (<see cref="NoteOtherPlacesAsync"/>).</summary>
        public IReadOnlyList<OtherPlace> OtherPlaces { get; set; } = [];

        /// <summary>Save: the longer names in the path's folder just before the press (<see cref="NamesFrom"/>); null when they could not be read in time.</summary>
        public IReadOnlyDictionary<string, FileStamp>? LongerNames { get; set; }

        public List<string> Warnings { get; } = [];

        public TimeSpan Remaining => Timeout - stopwatch.Elapsed;

        /// <summary>The bound of one read or action: what is left of the call, at least a second and at most <see cref="MaxStepTimeout"/>.</summary>
        public TimeSpan StepTimeout
        {
            get
            {
                var remaining = Remaining;
                return remaining > MaxStepTimeout ? MaxStepTimeout : remaining < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : remaining;
            }
        }

        private string Action => ToolEnum<FileDialogAction>.Name(Request.Action);

        public FileDialogResult Fail(string code, string error) => new(
            false, Action, (long)Dialog, Completed: false, FinalPath, PromptHandled: PromptHandled,
            Warnings: SetWithoutTyping != null ? [.. Warnings, SetWithoutTyping] : Warnings.Count == 0 ? null : [.. Warnings],
            Error: error, ErrorCode: code, ElapsedMilliseconds: Elapsed);

        public FileDialogResult Succeed() => new(
            true, Action, (long)Dialog, Completed: true, FinalPath, PromptHandled: PromptHandled,
            Warnings: Warnings.Count == 0 ? null : [.. Warnings], ElapsedMilliseconds: Elapsed);

        private double Elapsed => Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2);
    }
}
