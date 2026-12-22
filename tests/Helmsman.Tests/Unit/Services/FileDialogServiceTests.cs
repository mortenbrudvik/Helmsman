namespace Helmsman.Tests.Unit.Services;

/// <summary>
/// file_dialog's service (roadmap M3.14): the file name box and the default button found by their control ids (never a
/// caption), the path set and the button pressed only through element_action's service, the replace prompt answered by
/// overwrite through respond_to_dialog's service, other prompts handed back, and the refusals before anything is typed.
/// M7.9: a save's path is typed (Word ignores a name set through the Value pattern, though its box reads back as
/// holding it) and set through the Value pattern only where it cannot be typed, with a warning; an open's is set
/// through the Value pattern and typed when the box does not hold it; a box that holds the path neither way is never
/// confirmed; a save not seen at the path fails, with the file written instead when it is found (under the path's name
/// in another folder, or under the name the box held before a path set without typing), and is completed under the
/// longer name the application made of the path's; a replace prompt that can ask about another file of the name is not
/// answered.
/// Windows, popups, the search, the action and the dialog service are fakes; the paths are in a temporary folder.
/// </summary>
public sealed class FileDialogServiceTests : IDisposable
{
    private static readonly nint Dialog = 0x5000;
    private static readonly nint Prompt = 0x6000;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "HelmsmanFileDialog", Guid.NewGuid().ToString("N"));
    private readonly Mock<IDialogService> _dialogs = new();
    private readonly Mock<IElementSearchService> _search = new();
    private readonly Mock<IElementActionService> _actions = new();
    private readonly Mock<IPopupService> _popups = new();
    private readonly Mock<INativeWindowWrapper> _windows = new();
    private readonly Mock<IInputTargetGuard> _guard = new();
    private readonly Mock<IInputSession> _session = new();
    private readonly HashSet<nint> _open = [Dialog];
    private readonly List<ElementActionRequest> _acted = [];
    private readonly List<ElementQuery> _queries = [];
    private readonly List<DialogResponseRequest> _answers = [];
    // A Save As dialog: the file name Edit (1001) inside the ComboBox FileNameControlHost; a search box elsewhere
    private IReadOnlyList<FoundElement> _edits = [Element("w2e2", "Search", "SearchEditBox", "Edit")];
    private IReadOnlyList<FoundElement> _combos = [Element("w2e4", "File name:", "FileNameControlHost", "ComboBox")];
    // The dialog's toolbars (its address bar is one), and the folders a save is looked for in besides the dialog's
    private IReadOnlyList<FoundElement> _toolbars = [];
    private IReadOnlyList<string> _usualSaveFolders = [];
    // A folder that does not answer whether it exists (a share that cannot be reached), and how long a place is waited for
    private Func<string, bool> _folderExists = Directory.Exists;
    private TimeSpan _placeWait = TimeSpan.FromSeconds(5);
    private Func<ElementActionRequest, ElementActionResult>? _set;
    private Func<ElementActionRequest, ElementActionResult>? _press;
    private DialogContent? _promptContent;
    private FileDialogAction _action;
    private bool _applicationSaves = true;
    // The folder the application saves in whatever folder the path names (Word's Save As dialog: the folder it shows)
    private string? _savesIn;
    // The name the file name box holds when the dialog opens, and an application that takes a name only from typed input
    // (Word's Save As dialog): a path set through the Value pattern reads back as held, and the file is saved under the
    // name the box held before, with the extension of the dialog's file type when it has none
    private string? _heldBefore;
    private bool _takesOnlyATypedName;

    public FileDialogServiceTests()
    {
        Directory.CreateDirectory(_folder);
        _dialogs.Setup(d => d.Locate(It.IsAny<nint>())).Returns(new DialogLocation(Dialog));
        _dialogs.Setup(d => d.ReadAsync(Prompt, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new DialogRead(_promptContent));
        _dialogs.Setup(d => d.RespondAsync(It.IsAny<DialogResponseRequest>(), It.IsAny<CancellationToken>()))
            .Callback((DialogResponseRequest request, CancellationToken _) => _answers.Add(request))
            .ReturnsAsync((DialogResponseRequest request, CancellationToken _) =>
            {
                // Yes replaces the file: the prompt and the file dialog close; No closes only the prompt
                _open.Remove(Prompt);
                if (request.Button == "yes")
                {
                    DialogCloses();
                }

                return new DialogResponseResult(true, (long)Prompt, DialogClosed: true);
            });
        _search.Setup(s => s.FindAsync(It.IsAny<ElementQuery>(), It.IsAny<CancellationToken>()))
            .Callback((ElementQuery query, CancellationToken _) => _queries.Add(query))
            .ReturnsAsync((ElementQuery query, CancellationToken _) =>
            {
                IReadOnlyList<FoundElement> found = query switch
                {
                    { AutomationId: FileDialogService.DefaultButtonId } => [Element("w2e9", "Speichern", "1", "Button")],
                    { WithinRef: not null } => [Element("w2e5", null, "1001", "Edit")],
                    { ControlTypes: ["ComboBox"] } => _combos,
                    { ControlTypes: ["ToolBar"] } => _toolbars,
                    _ => _edits
                };
                return new FindElementsResult(true, (long)query.WindowHandle, "Speichern unter", found.Count, false, found, 1);
            });
        _actions.Setup(a => a.ActAsync(It.IsAny<ElementActionRequest>(), It.IsAny<CancellationToken>()))
            .Callback((ElementActionRequest request, CancellationToken _) => _acted.Add(request))
            .ReturnsAsync((ElementActionRequest request, CancellationToken _) => request.Action == ElementActionKind.SetValue
                ? _set?.Invoke(request) ?? PathSet(request, true)
                : Press(request));
        _windows.Setup(w => w.IsWindow(It.IsAny<nint>())).Returns((nint h) => _open.Contains(h));
        _windows.Setup(w => w.IsWindowVisible(It.IsAny<nint>())).Returns((nint h) => _open.Contains(h));
        _popups.Setup(p => p.GetPopups(Dialog)).Returns(() => _open.Contains(Prompt)
            ? [new PopupWindow(Prompt, PopupKind.Dialog, "Speichern unter bestätigen", "#32770", 4242, Dialog, PopupRelation.Owned, null, true)]
            : []);
        _guard.Setup(g => g.CheckTarget(It.IsAny<InputTarget>()))
            .Returns((InputTarget target) => InputGuardResult.Allow(target, target.WindowHandle ?? 0, null, target.WindowHandle ?? 0));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ElementActionResult Press(ElementActionRequest request)
    {
        if (_press != null)
        {
            return _press(request);
        }

        DialogCloses();
        return new ElementActionResult(true, "invoke", request.Ref, (long)Dialog, ElementActionStatus.Done, ElementActionMethod.Invoke);
    }

    /// <summary>
    /// The file dialog closes; after a save the application writes the file at the path put in the box (or under its name
    /// in the folder a test says it saves in), unless a test says it does not. One that takes only a typed name writes it
    /// at the path when the path was typed, and else under the name the box held before, in the folder it saves in.
    /// </summary>
    private void DialogCloses()
    {
        _open.Remove(Dialog);
        if (_applicationSaves && _action == FileDialogAction.Save &&
            _acted.LastOrDefault(a => a.Action == ElementActionKind.SetValue) is { Value: { } path } set)
        {
            var name = _takesOnlyATypedName ? Path.HasExtension(_heldBefore) ? _heldBefore! : _heldBefore + ".docx" : Path.GetFileName(path);
            File.WriteAllText(
                _takesOnlyATypedName && set.Mode == ElementValueMode.Type ? path : Path.Combine(_savesIn ?? Path.GetDirectoryName(path)!, name),
                "saved by the application");
        }
    }

    /// <summary>What the file name box held before the path was put in it, as element_action read it.</summary>
    private ElementState? HeldBefore => _heldBefore == null ? null : new ElementState("File name:", true, false, Value: _heldBefore);

    /// <summary>
    /// set_value's result: whether the box read back as the path (null: it could not be read), and what it held. The
    /// method is the one the request's mode asks for.
    /// </summary>
    private ElementActionResult PathSet(ElementActionRequest request, bool? holdsThePath, string? held = null) => new(
        true, "set_value", request.Ref, (long)Dialog, ElementActionStatus.Done,
        request.Mode == ElementValueMode.Type ? ElementActionMethod.Keyboard : ElementActionMethod.Value,
        Before: HeldBefore,
        After: holdsThePath == null ? null : new ElementState("File name:", true, false, Value: holdsThePath == true ? request.Value : held),
        OutcomeVerified: holdsThePath);

    /// <summary>
    /// The path cannot be typed for <paramref name="code"/>; set through the Value pattern, the box holds it. With
    /// FocusNotOnElement, the default, file_dialog sets it that way instead.
    /// </summary>
    private void ThePathCannotBeTyped(string code = nameof(UIElementErrorCode.FocusNotOnElement)) => _set = request =>
        request.Mode == ElementValueMode.Type
            ? new ElementActionResult(false, "set_value", request.Ref, Before: HeldBefore, Error: "The path was not typed.", ErrorCode: code)
            : PathSet(request, true);

    /// <summary>Word's Save As dialog: it shows another folder than the path's, its box holds a name, and only a typed name is taken.</summary>
    private string WordsSaveAsDialog(string heldBefore = "Alpha needle gammaa")
    {
        _heldBefore = heldBefore;
        _takesOnlyATypedName = true;
        return _savesIn = AnotherFolder(addressBar: true);
    }

    private FileDialogService CreateSut(IWindowService? windowService = null, TimeSpan? writeWait = null) => new(
        _dialogs.Object, _search.Object, _actions.Object, _popups.Object, _windows.Object, _guard.Object, _session.Object, windowService)
    {
        PollInterval = TimeSpan.FromMilliseconds(5),
        WriteWait = writeWait ?? TimeSpan.FromMilliseconds(300),
        PlaceWait = _placeWait,
        FolderExists = _folderExists,
        UsualSaveFolders = _usualSaveFolders
    };

    /// <summary>The call's time for a save that ends unconfirmed, which is waited out: short, so the wait is <see cref="FileDialogService.MinWriteWait"/>.</summary>
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(300);

    /// <summary>The press closes the dialog, and the application then does what a test says (writes a file, or starts to).</summary>
    private void PressCloses(Action thenTheApplication) => _press = request =>
    {
        _open.Remove(Dialog);
        thenTheApplication();
        return new ElementActionResult(true, "invoke", request.Ref, (long)Dialog, ElementActionStatus.Done, ElementActionMethod.Invoke);
    };

    /// <summary>A folder other than the path's, such as the one a dialog shows; <paramref name="addressBar"/> makes it the dialog's.</summary>
    private string AnotherFolder(bool addressBar = false)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "Documents")).FullName;
        if (addressBar)
        {
            _toolbars = [Element("w2e6", "Up band toolbar", "1001", "ToolBar"), Element("w2e7", $"Adresse: {folder}", "1001", "ToolBar")];
        }

        return folder;
    }

    private static FoundElement Element(string elementRef, string? name, string automationId, string controlType) =>
        new(elementRef, name, controlType, automationId, null, null, null, true, false, []);

    private static DialogContent PromptContent(params DialogButton[] buttons) =>
        new((long)Prompt, "Speichern unter bestätigen", "#32770", ["report.txt ist bereits vorhanden. Möchten Sie sie ersetzen?"], buttons);

    /// <summary>A Yes/No prompt with <paramref name="text"/>, as the dialog's Text elements read.</summary>
    private static DialogContent YesNoPrompt(params string[] text) => new((long)Prompt, "Speichern unter bestätigen", "#32770", text, [Yes, No]);

    private static readonly DialogButton Yes = new("w3e1", "Ja", "CommandButton_6", "yes", true);
    private static readonly DialogButton No = new("w3e2", "Nein", "CommandButton_7", "no", true);

    private string NewFile => Path.Combine(_folder, "report.txt");

    private string ExistingFile(string name = "report.txt")
    {
        var file = Path.Combine(_folder, name);
        File.WriteAllText(file, "x");
        return file;
    }

    /// <summary>Whether <paramref name="text"/> holds half of a surrogate pair without the other half (UTF-8 replaces it).</summary>
    private static bool HasLoneSurrogate(string text) => System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(text)) != text;

    private Task<FileDialogResult> CompleteAsync(string path, FileDialogAction action = FileDialogAction.Save, bool overwrite = false,
        TimeSpan? timeout = null)
    {
        _action = action;
        return CreateSut().CompleteAsync(new FileDialogRequest(Dialog, path, action, overwrite, Timeout: timeout ?? TimeSpan.FromSeconds(5)));
    }

    /// <summary>The press waits for the replace prompt it opened (a Win32 button's Invoke); the file may appear meanwhile.</summary>
    private void PressOpensThePrompt(bool fileAppears = false) => _press = request =>
    {
        if (fileAppears)
        {
            File.WriteAllText(NewFile, "x");
        }

        _open.Add(Prompt);
        return new ElementActionResult(true, "invoke", request.Ref, (long)Dialog, ElementActionStatus.InvokedPendingModal,
            ElementActionMethod.Invoke, OpenedPopup: new OpenedWindow((long)Prompt, "Speichern unter bestätigen", "#32770", 4242, "notepad"));
    };

    [Fact]
    public async Task Save_TypesTheFullPathIntoTheBoxFoundByItsId_PressesButtonOne_AndWaitsForTheDialogToClose()
    {
        var result = await CompleteAsync(NewFile);

        result.Success.Should().BeTrue(result.Error);
        (result.Action, result.Completed, result.FinalPath, result.PromptHandled).Should().Be(("save", true, NewFile, false));
        result.DialogHandle.Should().Be((long)Dialog);
        _acted.Select(a => (a.Ref, a.Action, a.Value)).Should().Equal(
            ("w2e5", ElementActionKind.SetValue, NewFile), ("w2e9", ElementActionKind.Invoke, null));
        _acted[0].Mode.Should().Be(ElementValueMode.Type, "a save dialog can ignore a name set through the Value pattern");
        result.Warnings.Should().BeNull();
        _acted[1].Timeout.Should().BeLessThanOrEqualTo(FileDialogService.PressTimeout);
        _queries.Should().OnlyContain(q => q.WindowHandle == Dialog);
        _queries.Should().Contain(q => q.WithinRef == "w2e4");
        _queries.Should().Contain(q => q.AutomationId == "1" && q.ControlTypes!.Contains("Button"));
        _answers.Should().BeEmpty();
    }

    [Fact]
    public async Task AnOpenDialogsEdit1148_IsUsed_WithoutItsComboBox()
    {
        _combos = [];
        _edits = [Element("w2e2", "Search", "SearchEditBox", "Edit"), Element("w2e1", "File name:", "1148", "Edit")];

        var result = await CompleteAsync(NewFile);

        result.Success.Should().BeTrue(result.Error);
        _acted[0].Ref.Should().Be("w2e1");
    }

    [Fact]
    public async Task ADialogWithoutAFileNameBox_IsDialogNotFound_AndNothingIsTyped()
    {
        _combos = [];
        _edits = [];

        var result = await CompleteAsync(NewFile);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotFound));
        result.Error.Should().Contain("no file name box");
        _acted.Should().BeEmpty();
    }

    [Theory]
    [InlineData(FileDialogAction.Save)]
    [InlineData(FileDialogAction.Open)]
    public async Task ALongTitleInAMessage_IsNeverCutBetweenTheHalvesOfASurrogatePair(FileDialogAction action)
    {
        // Arrange - an emoji (two UTF-16 units) across the title's cut at 200 characters; save: no file name box; open: a Save
        // As dialog
        var start = new string('t', DialogService.MaxTitleLength - 1);
        _windows.Setup(w => w.GetWindowText(Dialog)).Returns(start + "\U0001F600 and more");
        if (action == FileDialogAction.Save)
        {
            _combos = [];
            _edits = [];
        }

        // Act
        var result = await CompleteAsync(action == FileDialogAction.Save ? NewFile : ExistingFile(), action);

        // Assert
        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotFound));
        result.Error.Should().Contain($"('{start}')");
        HasLoneSurrogate(result.Error!).Should().BeFalse();
    }

    [Fact]
    public async Task AnOrdinaryDialogWithAnEdit1001AndAnOkButton_IsNoFileDialog_AndNothingIsTyped()
    {
        // A rename or enter-a-value dialog: resource ids start at 1000, and its OK is id 1 as well
        _combos = [];
        _edits = [Element("w2e1", "New name:", "1001", "Edit")];

        var result = await CompleteAsync(NewFile);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotFound));
        _acted.Should().BeEmpty();
    }

    [Fact]
    public async Task AFindDialogsEdit1152_IsNoFileDialog_ButAnOldStyleFileDialogsIs()
    {
        // The common Find dialog's Find What box is edt1 (1152) too; its IDOK is Find Next
        _combos = [];
        _edits = [Element("w2e1", "Find what:", "1152", "Edit")];

        var find = await CompleteAsync(NewFile);

        find.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotFound));
        _acted.Should().BeEmpty();

        // The old-style file dialog has it next to its drive ComboBox (cmb2 = 1137)
        _combos = [Element("w2e7", "Drives:", "1137", "ComboBox")];

        var old = await CompleteAsync(NewFile);

        old.Success.Should().BeTrue(old.Error);
        _acted[0].Ref.Should().Be("w2e1");
    }

    [Fact]
    public async Task ADialogTheGuardRefuses_IsStillNotedForTheAuditLine()
    {
        var windowService = new Mock<IWindowService>();
        _guard.Setup(g => g.CheckTarget(It.IsAny<InputTarget>())).Returns((InputTarget target) =>
            InputGuardResult.Refuse(InputErrorCode.TargetDeniedByPolicy, "Denied.", target));

        await CreateSut(windowService.Object).CompleteAsync(new FileDialogRequest(Dialog, NewFile, FileDialogAction.Save, Timeout: TimeSpan.FromSeconds(5)));

        windowService.Verify(w => w.GetWindowInfo(Dialog), Times.Once);
    }

    [Fact]
    public async Task ASaveThatClosesTheDialog_WithNoFileWrittenAtThePath_IsNoSuccess_ButSaveNotConfirmed()
    {
        // The application added its default extension, or writes the file later
        _applicationSaves = false;
        AnotherFolder(addressBar: true);

        var result = await CompleteAsync(NewFile, timeout: ShortTimeout);

        result.Success.Should().BeFalse("a save whose file is not where it was asked for is no success");
        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.SaveNotConfirmed));
        result.Completed.Should().BeFalse("the dialog closed, but no save was seen");
        (result.FinalPath, result.SavedPath).Should().Be((NewFile, null));
        result.Error.Should().Contain("no file was written at finalPath").And.Contain("no confirmed save").And.Contain("check the file");
        result.Warnings.Should().BeNull();
    }

    [Fact]
    public async Task ASaveWrittenInTheFolderTheDialogShows_IsFileSavedElsewhere_WithTheFileWritten()
    {
        // Word's Save As dialog: the name of the path, in the folder the dialog showed (its address bar names it)
        _savesIn = AnotherFolder(addressBar: true);

        var result = await CompleteAsync(NewFile);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.FileSavedElsewhere));
        (result.Completed, result.FinalPath, result.SavedPath).Should().Be((false, NewFile, Path.Combine(_savesIn, "report.txt")));
        result.Error.Should().Contain("no file was written at finalPath").And.Contain("savedPath");
        File.Exists(NewFile).Should().BeFalse();
        _queries.Should().OnlyContain(q => q.WindowHandle == Dialog);
    }

    [Fact]
    public async Task ASaveThatRewritesAFileInAUsualSaveFolder_IsFileSavedElsewhere_ThoughTheAddressBarNamesNoFolder()
    {
        // The address bar shows a name only ("Address: Documents"); the application rewrote its file in Documents
        _savesIn = AnotherFolder();
        _toolbars = [Element("w2e7", "Address: Documents", "1001", "ToolBar")];
        _usualSaveFolders = [_savesIn, _folder];
        var other = Path.Combine(_savesIn, "report.txt");
        File.WriteAllText(other, "x");
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddHours(-1));

        var result = await CompleteAsync(NewFile);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.FileSavedElsewhere));
        result.SavedPath.Should().Be(other);
    }

    [Fact]
    public async Task AFileOfThePathsName_ThatWasInTheDialogsFolderBefore_IsNotTakenForTheSave()
    {
        _applicationSaves = false;
        var folder = AnotherFolder(addressBar: true);
        File.WriteAllText(Path.Combine(folder, "report.txt"), "an older file of the same name");

        var result = await CompleteAsync(NewFile, timeout: ShortTimeout);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.SaveNotConfirmed));
        result.SavedPath.Should().BeNull();
    }

    [Fact]
    public async Task ASaveSeenAtThePath_IsCompleted_WhateverFolderTheDialogShowed()
    {
        var folder = AnotherFolder(addressBar: true);
        _usualSaveFolders = [folder];
        File.WriteAllText(Path.Combine(folder, "report.txt"), "an older file of the same name");

        var result = await CompleteAsync(NewFile);

        result.Success.Should().BeTrue(result.Error);
        (result.Completed, result.FinalPath, result.SavedPath).Should().Be((true, NewFile, null));
        result.Warnings.Should().BeNull();
    }

    [Fact]
    public async Task AnAddressBarThatCannotBeRead_LeavesTheSaveAsItIs()
    {
        _search.Setup(s => s.FindAsync(It.Is<ElementQuery>(q => q.ControlTypes != null && q.ControlTypes.Contains("ToolBar")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FindElementsResult(false, (long)Dialog, null, 0, false, null, 1, Error: "The search timed out.",
                ErrorCode: UIElementErrorCode.OperationTimedOut));

        var result = await CompleteAsync(NewFile);

        result.Success.Should().BeTrue(result.Error);
        result.Completed.Should().BeTrue();
    }

    [Fact]
    public async Task AnOpen_LooksForNoOtherPlaces()
    {
        _combos = [Element("w2e4", "File name:", "1148", "ComboBox")];

        var result = await CompleteAsync(ExistingFile(), FileDialogAction.Open);

        result.Success.Should().BeTrue(result.Error);
        _queries.Should().NotContain(q => q.ControlTypes != null && q.ControlTypes.Contains("ToolBar"));
    }

    [Fact]
    public async Task ASaveIntoAnOpenDialog_ThatClosesWithoutRewritingTheFile_IsSaveNotConfirmed()
    {
        // An Open dialog (or an old-style Save As dialog: both have the ComboBox 1148) took the path; Open read the file
        _combos = [Element("w2e4", "File name:", "1148", "ComboBox")];
        var file = ExistingFile();
        _applicationSaves = false;

        var result = await CompleteAsync(file, overwrite: true, timeout: ShortTimeout);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.SaveNotConfirmed));
        result.Completed.Should().BeFalse();
        result.Error.Should().Contain("not rewritten").And.Contain("Open dialog");
    }

    [Fact]
    public async Task ASaveOfAnExistingFile_IsConfirmedWhenTheApplicationRewritesIt_AfterTheDialogClosed()
    {
        var file = ExistingFile();
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
        var write = Task.CompletedTask;
        _press = request =>
        {
            _open.Remove(Dialog);
            write = Task.Delay(50).ContinueWith(_ => File.WriteAllText(file, "x"), TaskScheduler.Default);
            return new ElementActionResult(true, "invoke", request.Ref, (long)Dialog, ElementActionStatus.Done, ElementActionMethod.Invoke);
        };

        // The wait for the write is seconds, not the other tests' 300 ms: the write comes from a timer and a thread-pool
        // thread, which a loaded machine can delay past 300 ms. The service stops waiting once it sees the write
        _action = FileDialogAction.Save;
        var result = await CreateSut(writeWait: TimeSpan.FromSeconds(8))
            .CompleteAsync(new FileDialogRequest(Dialog, file, FileDialogAction.Save, true, Timeout: TimeSpan.FromSeconds(10)));

        // The service sees the write as it starts; the test's folder is deleted only once the write has ended
        await write.WaitAsync(TimeSpan.FromSeconds(10));

        result.Success.Should().BeTrue(result.Error);
        result.Completed.Should().BeTrue("the file's time changed after the press, although its length did not");
        result.Warnings.Should().BeNull();
    }

    [Fact]
    public async Task ASaveWrittenLaterThanTheShortWait_IsStillConfirmed_WhileTheCallHasTime()
    {
        // A large document, a print to a file, a folder on a network: nothing is at the path, or anywhere else, when the
        // short wait ends
        var write = Task.CompletedTask;
        PressCloses(() => write = Task.Delay(200).ContinueWith(_ => File.WriteAllText(NewFile, "x"), TaskScheduler.Default));

        _action = FileDialogAction.Save;
        var result = await CreateSut(writeWait: TimeSpan.FromMilliseconds(20))
            .CompleteAsync(new FileDialogRequest(Dialog, NewFile, FileDialogAction.Save, Timeout: TimeSpan.FromSeconds(10)));
        await write.WaitAsync(TimeSpan.FromSeconds(10));

        result.Success.Should().BeTrue(result.Error);
        (result.Completed, result.FinalPath).Should().Be((true, NewFile));
        result.Warnings.Should().BeNull();
    }

    [Fact]
    public async Task ASaveWhoseDialogClosesWhenTheCallsTimeIsUsedUp_IsStillWaitedForItsFile()
    {
        // One look at the file in the moment the dialog closes is no wait: the application writes it after that
        _applicationSaves = false;

        var result = await CompleteAsync(NewFile, timeout: TimeSpan.FromMilliseconds(1));

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.SaveNotConfirmed));
        result.Error.Should().Contain($"within {FileDialogService.MinWriteWait.TotalMilliseconds:0} ms");
        result.ElapsedMilliseconds.Should().BeGreaterThanOrEqualTo(FileDialogService.MinWriteWait.TotalMilliseconds - 50);
    }

    [Fact]
    public async Task ASaveUnderThePathsNameWithAnExtensionAdded_IsCompleted_WithThatFileAsFinalPath_AndAWarning()
    {
        // Notepad adds .txt to a name without an extension; an older file of a longer name is not the save
        var path = Path.Combine(_folder, "notes");
        File.WriteAllText(path + ".bak", "an older file");
        PressCloses(() => File.WriteAllText(path + ".txt", "saved by the application"));

        var result = await CompleteAsync(path);

        result.Success.Should().BeTrue(result.Error);
        (result.Completed, result.FinalPath, result.SavedPath).Should().Be((true, path + ".txt", null));
        result.Warnings.Should().ContainSingle(w => w.Contains("added to the file name") && w.Contains($"'{path}'") && w.Contains($"'{path}.txt'"));
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task SeveralFilesWrittenUnderLongerNames_AreNoConfirmedSave_AndAreNamed()
    {
        var path = Path.Combine(_folder, "notes");
        PressCloses(() =>
        {
            File.WriteAllText(path + ".txt", "saved by the application");
            File.WriteAllText(path + ".txt.tmp", "written by the application too");
        });

        var result = await CompleteAsync(path, timeout: ShortTimeout);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.SaveNotConfirmed));
        (result.Completed, result.FinalPath, result.SavedPath).Should().Be((false, path, null));
        result.Error.Should().Contain($"'{path}.txt'").And.Contain($"'{path}.txt.tmp'").And.Contain("no confirmed save");
    }

    [Fact]
    public async Task AnAddressBarThatNamesAFolderThatDoesNotExist_IsNoOtherPlace()
    {
        _applicationSaves = false;
        var missing = Path.Combine(_folder, "Gone");
        var asked = new System.Collections.Concurrent.ConcurrentBag<string>();
        _folderExists = folder =>
        {
            asked.Add(folder);
            return Directory.Exists(folder);
        };
        _toolbars = [Element("w2e7", $"Adresse: {missing}", "1001", "ToolBar")];
        PressCloses(() =>
        {
            // The folder made after the press, and a file of the path's name in it: not looked at
            Directory.CreateDirectory(missing);
            File.WriteAllText(Path.Combine(missing, "report.txt"), "x");
        });

        var result = await CompleteAsync(NewFile, timeout: ShortTimeout);

        asked.Should().Contain(missing);
        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.SaveNotConfirmed));
        result.SavedPath.Should().BeNull();
    }

    [Fact]
    public async Task APlaceThatDoesNotAnswerInTime_IsLeftOut_AndHoldsNeitherThePressNorTheOtherPlacesUp()
    {
        // The folder the dialog shows is on a share that cannot be reached; the application saved on the Desktop
        var shown = AnotherFolder(addressBar: true);
        _savesIn = Directory.CreateDirectory(Path.Combine(_folder, "Desktop")).FullName;
        _usualSaveFolders = [_savesIn];
        _placeWait = TimeSpan.FromMilliseconds(50);
        using var reached = new ManualResetEventSlim();
        _folderExists = folder =>
        {
            if (folder == shown)
            {
                reached.Wait(TimeSpan.FromSeconds(30));
            }

            return Directory.Exists(folder);
        };

        FileDialogResult result;
        try
        {
            result = await CompleteAsync(NewFile);
        }
        finally
        {
            reached.Set();
        }

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.FileSavedElsewhere));
        result.SavedPath.Should().Be(Path.Combine(_savesIn, "report.txt"));
        result.ElapsedMilliseconds.Should().BeLessThan(10_000, "the folder that does not answer is waited for 50 ms, not until it answers");
        _queries.Single(q => q.ControlTypes is ["ToolBar"]).Timeout.Should().Be(FileDialogService.AddressBarTimeout);
    }

    [Fact]
    public async Task AnOpen_InASaveAsDialog_IsRefusedBeforeAnythingIsTyped()
    {
        // FileNameControlHost is the Save As dialog's box: its default button would save over the file to open
        var file = ExistingFile();

        var result = await CompleteAsync(file, FileDialogAction.Open);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotFound));
        result.Error.Should().Contain("Save As dialog").And.Contain("Nothing was typed");
        _acted.Should().BeEmpty();
        File.ReadAllText(file).Should().Be("x");
    }

    [Fact]
    public async Task Save_WithOverwrite_AnswersTheReplacePromptYes_AndCompletes()
    {
        var file = ExistingFile();
        PressOpensThePrompt();
        _promptContent = PromptContent(Yes, No);

        var result = await CompleteAsync(file, overwrite: true);

        result.Success.Should().BeTrue(result.Error);
        result.Completed.Should().BeTrue();
        result.PromptHandled.Should().BeTrue();
        _answers.Should().ContainSingle().Which.Should().Be(new DialogResponseRequest(Prompt, "yes", false, _answers[0].Timeout));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Save_WithOverwrite_DoesNotAnswerAReplacePromptThatNamesNoFolder_WhileAnotherPlaceHoldsAFileOfThatName(bool inTheFolderShown)
    {
        // The application may not take the folder of the path (Word): its prompt then asks about the file of that name in
        // the folder its dialog shows, or in its default folder, and Yes would replace that file
        var file = ExistingFile();
        var folder = AnotherFolder(addressBar: inTheFolderShown);
        _usualSaveFolders = inTheFolderShown ? [] : [folder];
        var twin = Path.Combine(folder, "report.txt");
        File.WriteAllText(twin, "another report");
        PressOpensThePrompt();
        _promptContent = PromptContent(Yes, No);

        var result = await CompleteAsync(file, overwrite: true);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotCompleted));
        result.Prompt.Should().Be(_promptContent);
        result.PromptHandled.Should().BeFalse();
        result.Error.Should().Contain($"'{twin}'").And.Contain("not answered").And.Contain("respond_to_dialog");
        _answers.Should().BeEmpty();
        File.ReadAllText(twin).Should().Be("another report");
    }

    [Fact]
    public async Task Save_WithOverwrite_AnswersAReplacePromptThatShowsTheFullPath_ThoughAnotherPlaceHoldsAFileOfThatName()
    {
        var file = ExistingFile();
        var twin = Path.Combine(AnotherFolder(addressBar: true), "report.txt");
        File.WriteAllText(twin, "another report");
        PressOpensThePrompt();
        _promptContent = YesNoPrompt($"{file} ist bereits vorhanden.", "Möchten Sie sie ersetzen?");

        var result = await CompleteAsync(file, overwrite: true);

        result.Success.Should().BeTrue(result.Error);
        (result.Completed, result.PromptHandled).Should().Be((true, true));
        _answers.Should().ContainSingle().Which.Button.Should().Be("yes");
        File.ReadAllText(twin).Should().Be("another report");
    }

    [Fact]
    public async Task AUsualSaveFolderThatIsThePathsFolder_IsNoOtherPlace_SoItsFileKeepsNoReplacePromptFromItsAnswer()
    {
        // The path is in Documents: the file there is the file to replace, not another file of its name
        var file = ExistingFile();
        _usualSaveFolders = [_folder, _folder.ToUpperInvariant() + Path.DirectorySeparatorChar];
        PressOpensThePrompt();
        _promptContent = PromptContent(Yes, No);

        var result = await CompleteAsync(file, overwrite: true);

        result.Success.Should().BeTrue(result.Error);
        (result.Completed, result.PromptHandled).Should().Be((true, true));
        _answers.Should().ContainSingle().Which.Button.Should().Be("yes");
    }

    [Fact]
    public async Task Save_WithoutOverwrite_AnswersAReplacePromptNo_AndReportsFileExists()
    {
        // The server saw no file when it checked the path, but the file was written before the application asked
        PressOpensThePrompt(fileAppears: true);
        _promptContent = PromptContent(Yes, No);

        var result = await CompleteAsync(NewFile);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.FileExists));
        (result.Completed, result.PromptHandled).Should().Be((false, true));
        _answers.Should().ContainSingle().Which.Button.Should().Be("no");
    }

    [Fact]
    public async Task Save_OfAnExistingFile_WithoutOverwrite_IsRefusedBeforeAnythingIsTyped()
    {
        var result = await CompleteAsync(ExistingFile());

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.FileExists));
        _dialogs.Verify(d => d.Locate(It.IsAny<nint>()), Times.Never);
        _acted.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AYesNoPrompt_WhileNoFileIsAtThePath_IsNoReplacePrompt_AndIsHandedBackUnanswered(bool overwrite)
    {
        // "You don't have permission to save in this location. Save in the Pictures folder instead?"
        PressOpensThePrompt();
        _promptContent = PromptContent(Yes, No);

        var result = await CompleteAsync(NewFile, overwrite: overwrite);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotCompleted));
        result.Prompt.Should().Be(_promptContent);
        result.PromptHandled.Should().BeFalse();
        _answers.Should().BeEmpty();
    }

    [Theory]
    [InlineData("You don't have permission to save in this location. Contact the administrator to obtain permission.",
        "Would you like to save in the Documents folder instead?")]
    [InlineData("myreport.txt ist bereits vorhanden.", "Möchten Sie sie ersetzen?")]
    [InlineData("report2.txt ist bereits vorhanden.", "Möchten Sie sie ersetzen?")]
    [InlineData("report.txtx ist bereits vorhanden.", "Möchten Sie sie ersetzen?")]
    [InlineData("report.txt.bak ist bereits vorhanden.", "Möchten Sie sie ersetzen?")]
    [InlineData("my.report.txt ist bereits vorhanden.", "Möchten Sie sie ersetzen?")]
    [InlineData("{folder}\\report.docx already exists.", "Do you want to replace it?")]
    // The name without its extension, alone or quoted, is no proof: it can be a word of another question (see below)
    [InlineData("report already exists.", "Do you want to replace it?")]
    [InlineData("'report' already exists.", "Do you want to replace it?")]
    public async Task AYesNoPrompt_ThatDoesNotNameTheFile_IsNoReplacePrompt_EvenWithOverwrite(string first, string second)
    {
        // The file exists, but the question is another one (or about another file): Yes would answer it blind
        var file = ExistingFile();
        PressOpensThePrompt();
        _promptContent = YesNoPrompt(first.Replace("{folder}", _folder, StringComparison.Ordinal), second);

        var result = await CompleteAsync(file, overwrite: true);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotCompleted));
        result.Error.Should().NotContain("without an extension");
        result.Prompt.Should().Be(_promptContent);
        result.PromptHandled.Should().BeFalse();
        _answers.Should().BeEmpty();
    }

    [Theory]
    [InlineData("save.txt")]
    [InlineData("documents.txt")]
    [InlineData("a.txt")]
    [InlineData("instead.txt")]
    public async Task APermissionPrompt_HoldingTheFilesNameWithoutItsExtension_IsNoReplacePrompt_EvenWithOverwrite(string name)
    {
        // Saving C:\Program Files\X\save.txt over an existing file: Windows asks whether to save in Documents instead, and
        // its words hold "save", "Documents", "a" and "instead" as whole words. Yes would answer that question blind.
        var file = ExistingFile(name);
        PressOpensThePrompt();
        _promptContent = YesNoPrompt("You don't have permission to save in this location. Contact the administrator to obtain permission.",
            "Would you like to save in the Documents folder instead? It is a folder you can write to.");

        var result = await CompleteAsync(file, overwrite: true);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotCompleted));
        result.PromptHandled.Should().BeFalse();
        _answers.Should().BeEmpty();
    }

    [Theory]
    [InlineData("save")]
    [InlineData("documents")]
    [InlineData("a")]
    [InlineData("instead")]
    [InlineData("folder")]
    // An "extension" with a blank in it is a run of the prompt's words too ("this location. Contact the administrator")
    [InlineData("location. Contact")]
    [InlineData("save in this location. Contact the administrator")]
    public async Task APermissionPrompt_HoldingAnExtensionlessFilesName_IsNoReplacePrompt_EvenWithOverwrite(string name)
    {
        // Saving C:\Program Files\X\save, a file without an extension, over an existing one: its name with its extension is
        // the bare word "save", which the permission prompt holds as a whole word. Yes would answer that question blind.
        var file = ExistingFile(name);
        PressOpensThePrompt();
        _promptContent = YesNoPrompt("You don't have permission to save in this location. Contact the administrator to obtain permission.",
            "Would you like to save in the Documents folder instead? It is a folder you can write to.");

        var result = await CompleteAsync(file, overwrite: true);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotCompleted));
        result.Prompt.Should().Be(_promptContent);
        result.PromptHandled.Should().BeFalse();
        _answers.Should().BeEmpty();
    }

    [Theory]
    [InlineData("save already exists.", "Do you want to replace it?")]
    [InlineData("'save' already exists.", "Do you want to replace it?")]
    [InlineData("save ist bereits vorhanden.", "Möchten Sie sie ersetzen?")]
    public async Task AReplacePrompt_NamingAnExtensionlessFileWithoutItsFolder_IsHandedBackUnanswered(string first, string second)
    {
        // Without an extension the file's name is a bare word, which no length or quoting tells from a word of another question
        var file = ExistingFile("save");
        PressOpensThePrompt();
        _promptContent = YesNoPrompt(first, second);

        var result = await CompleteAsync(file, overwrite: true);

        // The result says why, so the agent reads the prompt and answers it itself rather than call file_dialog again
        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotCompleted));
        result.Error.Should().Contain("without an extension").And.Contain("full path").And.Contain("respond_to_dialog");
        result.PromptHandled.Should().BeFalse();
        _answers.Should().BeEmpty();
    }

    [Theory]
    [InlineData("save", "{folder}\\save already exists.\nDo you want to replace it?")]
    [InlineData("save", "{folder}\\SAVE ist bereits vorhanden.")]
    [InlineData("location. Contact", "{folder}\\location. Contact already exists.\nDo you want to replace it?")]
    public async Task Save_WithOverwrite_AnswersAPromptThatNamesAnExtensionlessFile_ByItsFullPath(string name, string text)
    {
        var file = ExistingFile(name);
        PressOpensThePrompt();
        _promptContent = YesNoPrompt(text.Replace("{folder}", _folder, StringComparison.Ordinal));

        var result = await CompleteAsync(file, overwrite: true);

        result.PromptHandled.Should().BeTrue(result.Error);
        _answers.Should().ContainSingle().Which.Button.Should().Be("yes");
    }

    [Theory]
    [InlineData("新報告書.txt は既に存在します。")] // a longer name that ends with the file's: 新 continues it
    [InlineData("新.報告書.txt は既に存在します。")]
    [InlineData("\U00020BB7報告書.txt は既に存在します。")] // an ideograph outside the Basic Multilingual Plane continues it too
    [InlineData("ファイル報告書.txt は既に存在します。")]
    public async Task AYesNoPrompt_NamingALongerNameThatEndsWithTheFiles_IsNoReplacePrompt_InAnyScript(string text)
    {
        // Before the name any letter or digit continues it: only after it does a CJK, kana or Hangul letter end it
        var file = ExistingFile("報告書.txt");
        PressOpensThePrompt();
        _promptContent = YesNoPrompt(text, "上書きしますか?");

        var result = await CompleteAsync(file, overwrite: true);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotCompleted));
        result.PromptHandled.Should().BeFalse();
        _answers.Should().BeEmpty();
    }

    [Theory]
    // A combining mark continues the letter in front of it: न+य+ा ("नया", new) and ใ+ห+ม+่ ("ใหม่") end in one
    [InlineData("रिपोर्ट.txt", "नयारिपोर्ट.txt पहले से मौजूद है।")]
    [InlineData("รายงาน.txt", "ใหม่รายงาน.txt มีอยู่แล้ว")]
    // After the name, a letter outside the Basic Multilingual Plane (a surrogate pair) continues it, as any letter does
    [InlineData("report.txt", "report.txt\U0001D41A already exists.")]
    [InlineData("report.txt", "report.txt\U00010428 already exists.")]
    [InlineData("report.txt", "report.txt.\U0001D41A already exists.")]
    // A half of a pair ({half}, put in below: test data must be valid text) is no character that can be told: it continues
    // the name, failing closed; and so does a combining mark, which changes the letter in front of it
    [InlineData("report.txt", "report.txt{half} already exists.")]
    [InlineData("report.txt", "report.txt́ already exists.")]
    public async Task AYesNoPrompt_NamingALongerName_IsNoReplacePrompt_WhateverItIsWrittenWith(string name, string text)
    {
        var file = ExistingFile(name);
        PressOpensThePrompt();
        _promptContent = YesNoPrompt(text.Replace("{half}", "\uD835", StringComparison.Ordinal));

        var result = await CompleteAsync(file, overwrite: true);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotCompleted));
        result.PromptHandled.Should().BeFalse();
        _answers.Should().BeEmpty();
    }

    [Theory]
    [InlineData("報告書.txtは既に存在します。")]
    [InlineData("「報告書.txt」は既に存在します。")]
    [InlineData("報告書.txt이(가) 이미 있습니다.")]
    // A CJK ideograph outside the Basic Multilingual Plane ends the name as one inside it does
    [InlineData("報告書.txt\U00020BB7は既に存在します。")]
    public async Task Save_WithOverwrite_AnswersAPromptThatWritesTheNextWordOntoTheName(string text)
    {
        var file = ExistingFile("報告書.txt");
        PressOpensThePrompt();
        _promptContent = YesNoPrompt(text);

        var result = await CompleteAsync(file, overwrite: true);

        result.PromptHandled.Should().BeTrue(result.Error);
        _answers.Should().ContainSingle().Which.Button.Should().Be("yes");
    }

    [Theory]
    [InlineData("report.txt ist bereits vorhanden.")]
    [InlineData("REPORT.TXT already exists.")]
    [InlineData("report.txtは既に存在します。")]
    [InlineData("report.txt이(가) 이미 있습니다.")]
    [InlineData("文件“report.txt”已存在。")]
    [InlineData("«report.txt» existe déjà.")]
    [InlineData("{folder}\\report.txt already exists.\nDo you want to replace it?")] // the old-style dialog shows the full path
    [InlineData("{folder}\\report already exists.")] // the full path without the extension, which Explorer may hide
    public async Task Save_WithOverwrite_AnswersAYesNoPromptThatNamesTheFile_InAnyLanguage(string text)
    {
        var file = ExistingFile();
        PressOpensThePrompt();
        _promptContent = YesNoPrompt(text.Replace("{folder}", _folder, StringComparison.Ordinal));

        var result = await CompleteAsync(file, overwrite: true);

        result.PromptHandled.Should().BeTrue(result.Error);
        _answers.Should().ContainSingle().Which.Button.Should().Be("yes");
    }

    [Fact]
    public async Task APromptTheGuardRefuses_IsNeitherReadNorAnswered()
    {
        // A credential prompt of another process, on the user's deny list
        PressOpensThePrompt();
        _guard.Setup(g => g.CheckTarget(It.IsAny<InputTarget>())).Returns((InputTarget target) => target.WindowHandle == Prompt
            ? InputGuardResult.Refuse(InputErrorCode.TargetDeniedByPolicy, "The user's policy denies CredentialUIBroker.", target)
            : InputGuardResult.Allow(target, target.WindowHandle ?? 0, null, target.WindowHandle ?? 0));

        var result = await CompleteAsync(NewFile);

        result.ErrorCode.Should().Be(nameof(InputErrorCode.TargetDeniedByPolicy));
        result.Error.Should().Contain("neither read nor answered");
        result.Prompt.Should().BeNull();
        _dialogs.Verify(d => d.ReadAsync(It.IsAny<nint>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
        _answers.Should().BeEmpty();
    }

    [Fact]
    public async Task AnotherPrompt_IsHandedBack_Unanswered()
    {
        // An error box with only OK: "The file name is not valid", in the user's language
        PressOpensThePrompt();
        _promptContent = PromptContent(new DialogButton("w3e3", "OK", "2", "cancel", true));

        var result = await CompleteAsync(NewFile);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotCompleted));
        result.Prompt.Should().Be(_promptContent);
        result.Error.Should().Contain("respond_to_dialog");
        _answers.Should().BeEmpty();
    }

    [Fact]
    public async Task Open_NeverAnswersAYesNoPrompt()
    {
        // The ComboBox 1148: an Open dialog, or an old-style Save As dialog, whose replace prompt names the file
        _combos = [Element("w2e4", "File name:", "1148", "ComboBox")];
        File.WriteAllText(NewFile, "x");
        PressOpensThePrompt();
        _promptContent = PromptContent(Yes, No);

        var result = await CompleteAsync(NewFile, FileDialogAction.Open);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotCompleted));
        _answers.Should().BeEmpty();
    }

    [Fact]
    public async Task ADialogThatStaysOpen_IsDialogNotCompleted_AfterTheTimeout()
    {
        _press = request => new ElementActionResult(true, "invoke", request.Ref, (long)Dialog, ElementActionStatus.Done, ElementActionMethod.Invoke);

        var result = await CompleteAsync(_folder + @"\new.txt", timeout: TimeSpan.FromMilliseconds(300));

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotCompleted));
        result.Error.Should().Contain("still open");
        result.FinalPath.Should().Be(Path.Combine(_folder, "new.txt"));
    }

    [Fact]
    public async Task APressStillRunningAtItsTimeout_IsWatched_AndCompletesWhenTheDialogCloses()
    {
        _press = request =>
        {
            DialogCloses();
            return new ElementActionResult(false, "invoke", request.Ref, (long)Dialog, Error: "Invoke had not returned.", ErrorCode: "ActionTimedOut");
        };

        var result = await CompleteAsync(NewFile);

        result.Success.Should().BeTrue(result.Error);
        result.Warnings.Should().ContainSingle(w => w.Contains("had not returned"));
    }

    [Fact]
    public async Task ATargetTheGuardRefuses_IsNeitherReadNorTyped()
    {
        _guard.Setup(g => g.CheckTarget(It.IsAny<InputTarget>())).Returns((InputTarget target) =>
            InputGuardResult.Refuse(InputErrorCode.TargetIsAgentHost, "The dialog belongs to the agent's host.", target));

        var result = await CompleteAsync(NewFile);

        result.ErrorCode.Should().Be(nameof(InputErrorCode.TargetIsAgentHost));
        _search.VerifyNoOtherCalls();
        _acted.Should().BeEmpty();
    }

    [Fact]
    public async Task AFailedSetValue_PressesNothing()
    {
        _actions.Setup(a => a.ActAsync(It.IsAny<ElementActionRequest>(), It.IsAny<CancellationToken>()))
            .Callback((ElementActionRequest request, CancellationToken _) => _acted.Add(request))
            .ReturnsAsync((ElementActionRequest request, CancellationToken _) =>
                new ElementActionResult(false, "set_value", request.Ref, Error: "Input is paused.", ErrorCode: "PausedByUser"));

        var result = await CompleteAsync(NewFile);

        result.ErrorCode.Should().Be("PausedByUser");
        _acted.Should().ContainSingle();
    }

    [Fact]
    public async Task AnApplicationThatTakesOnlyATypedName_SavesAtThePath_BecauseASavesPathIsTyped()
    {
        // Word's Save As dialog, measured: a path its box's Value pattern set reads back as held and is ignored; typed, it is taken
        WordsSaveAsDialog();

        var result = await CompleteAsync(NewFile);

        result.Success.Should().BeTrue(result.Error);
        (result.Completed, result.FinalPath, result.SavedPath).Should().Be((true, NewFile, null));
        _acted.Where(a => a.Action == ElementActionKind.SetValue).Should().ContainSingle().Which.Mode.Should().Be(ElementValueMode.Type);
        File.Exists(NewFile).Should().BeTrue();
        result.Warnings.Should().BeNull();
    }

    [Fact]
    public async Task AnOpen_SetsThePathThroughTheValuePattern()
    {
        _combos = [Element("w2e4", "File name:", "1148", "ComboBox")];

        var result = await CompleteAsync(ExistingFile(), FileDialogAction.Open);

        result.Success.Should().BeTrue(result.Error);
        _acted.Select(a => (a.Action, a.Mode)).Should().Equal(
            (ElementActionKind.SetValue, ElementValueMode.Value), (ElementActionKind.Invoke, ElementValueMode.Value));
        result.Warnings.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task AnOpenDialogsBoxThatDoesNotHoldThePathItsPatternSet_GetsThePathTyped_AndIsThenConfirmed(bool? heldAfterTheSet)
    {
        _combos = [Element("w2e4", "File name:", "1148", "ComboBox")];
        _set = request => request.Mode == ElementValueMode.Type ? PathSet(request, true) : PathSet(request, heldAfterTheSet, "ive ");
        var file = ExistingFile();

        var result = await CompleteAsync(file, FileDialogAction.Open);

        result.Success.Should().BeTrue(result.Error);
        _acted.Select(a => (a.Ref, a.Action, a.Value, a.Mode)).Should().Equal(
            ("w2e5", ElementActionKind.SetValue, file, ElementValueMode.Value),
            ("w2e5", ElementActionKind.SetValue, file, ElementValueMode.Type),
            ("w2e9", ElementActionKind.Invoke, null, ElementValueMode.Value));
        result.Warnings.Should().ContainSingle(w =>
            w.Contains(heldAfterTheSet == null ? "could not be read back" : "holds 'ive '") && w.Contains("was typed into it"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task ASaveDialogsBoxThatDoesNotHoldThePathTyped_GetsItSetThroughItsValuePattern_AndASaveSeenAtThePathIsCompleted(bool? heldAfterTyping)
    {
        _set = request => request.Mode == ElementValueMode.Type ? PathSet(request, heldAfterTyping, "ive ") : PathSet(request, true);

        var result = await CompleteAsync(NewFile);

        result.Success.Should().BeTrue(result.Error);
        (result.Completed, result.FinalPath).Should().Be((true, NewFile));
        _acted.Select(a => (a.Ref, a.Action, a.Value, a.Mode)).Should().Equal(
            ("w2e5", ElementActionKind.SetValue, NewFile, ElementValueMode.Type),
            ("w2e5", ElementActionKind.SetValue, NewFile, ElementValueMode.Value),
            ("w2e9", ElementActionKind.Invoke, null, ElementValueMode.Value));
        result.Warnings.Should().BeNull("the file was seen written at the path, so the name set without typing was taken");
    }

    [Theory]
    [InlineData(nameof(UIElementErrorCode.FocusNotOnElement))]
    [InlineData(nameof(InputErrorCode.TargetNotForeground))]
    public async Task APathThatCouldNotBeTyped_BecauseTheBoxTookNoFocus_IsSetThroughTheValuePattern_AndASaveNotSeenSaysSo(string code)
    {
        FileDialogService.TypingFailures.Should().Contain(code);
        ThePathCannotBeTyped(code);
        _applicationSaves = false;

        var result = await CompleteAsync(NewFile, timeout: ShortTimeout);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.SaveNotConfirmed));
        _acted.Select(a => (a.Action, a.Mode)).Should().Equal(
            (ElementActionKind.SetValue, ElementValueMode.Type), (ElementActionKind.SetValue, ElementValueMode.Value),
            (ElementActionKind.Invoke, ElementValueMode.Value));
        result.Warnings.Should().ContainSingle(w =>
            w.Contains("not typed") && w.Contains(code) && w.Contains("The path was not typed.") && w.Contains("Microsoft Word") &&
            w.Contains("ignore a name set that way"));
    }

    [Fact]
    public async Task APathThatCouldNotBeTyped_AndIsSetThroughTheValuePattern_IsCompletedWithoutAWarning_WhenTheSaveIsSeenAtThePath()
    {
        ThePathCannotBeTyped();

        var result = await CompleteAsync(NewFile);

        result.Success.Should().BeTrue(result.Error);
        (result.Completed, result.FinalPath).Should().Be((true, NewFile));
        result.Warnings.Should().BeNull();
    }

    [Fact]
    public async Task APathThatCouldBeNeitherTypedNorSet_PressesNothing_AndKeepsTheSetsErrorCode()
    {
        _set = request => new ElementActionResult(false, "set_value", request.Ref,
            Error: request.Mode == ElementValueMode.Type ? "Keyboard focus is elsewhere." : "The element is read-only.",
            ErrorCode: request.Mode == ElementValueMode.Type ? nameof(UIElementErrorCode.FocusNotOnElement) : nameof(UIElementErrorCode.ActionFailed));

        var result = await CompleteAsync(NewFile);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.ActionFailed));
        result.Error.Should().Contain("Keyboard focus is elsewhere.").And.Contain("The element is read-only.").And.Contain("Nothing was pressed");
        _acted.Should().HaveCount(2).And.OnlyContain(a => a.Action == ElementActionKind.SetValue);
        result.Warnings.Should().BeNull();
    }

    [Fact]
    public async Task ABoxThatNeverHoldsThePath_IsFileNameNotSet_SaysWhatItHeld_AndNothingIsPressed()
    {
        _set = request => PathSet(request, false, request.Mode == ElementValueMode.Type ? "ive " + request.Value : "ive ");

        var result = await CompleteAsync(NewFile);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.FileNameNotSet));
        result.Error.Should().Contain("holds 'ive '").And.Contain($"holds 'ive {NewFile}'").And.Contain("not pressed");
        (result.Completed, result.FinalPath).Should().Be((false, null));
        _acted.Select(a => (a.Action, a.Mode)).Should().Equal(
            (ElementActionKind.SetValue, ElementValueMode.Type), (ElementActionKind.SetValue, ElementValueMode.Value));
        File.Exists(NewFile).Should().BeFalse();
        result.Warnings.Should().BeNull();
    }

    [Fact]
    public async Task ABoxThatCannotBeReadBackEitherWay_IsFileNameNotSet_AndNothingIsPressed()
    {
        _set = request => PathSet(request, null);

        var result = await CompleteAsync(NewFile);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.FileNameNotSet));
        result.Error.Should().Contain("could not be read back");
        _acted.Should().HaveCount(2).And.OnlyContain(a => a.Action == ElementActionKind.SetValue);
    }

    [Theory]
    [InlineData(nameof(InputErrorCode.PausedByUser))]
    [InlineData(nameof(InputErrorCode.TargetElevated))]
    [InlineData(nameof(InputErrorCode.TargetDeniedByPolicy))]
    [InlineData(nameof(InputErrorCode.TargetIsAgentHost))]
    [InlineData(nameof(InputErrorCode.UserInterrupted))]
    [InlineData(nameof(InputErrorCode.BlockedByModal))]
    [InlineData(nameof(InputErrorCode.TargetLostFocus))]
    public async Task APathThatMayNotBeTyped_IsRefused_AndIsNotSetThroughTheValuePatternInstead(string code)
    {
        // A refusal of typed input is the call's answer: the Value pattern is no way around it
        ThePathCannotBeTyped(code);

        var result = await CompleteAsync(NewFile);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(code);
        result.Error.Should().Contain("The path was not typed.").And.Contain("Nothing was pressed");
        _acted.Should().ContainSingle().Which.Mode.Should().Be(ElementValueMode.Type);
        File.Exists(NewFile).Should().BeFalse();
    }

    [Theory]
    [InlineData("Alpha needle gammaa")]
    [InlineData("Alpha needle gammaa.docx")]
    public async Task AnApplicationThatIgnoresANameSetWithoutTyping_IsFileSavedElsewhere_WithTheFileUnderTheNameTheBoxHeld(string heldBefore)
    {
        // Word, measured: the box reads back as holding the path its Value pattern set, and the document is saved under
        // the name the box held before, in the folder the address bar showed
        var shown = WordsSaveAsDialog(heldBefore);
        ThePathCannotBeTyped();

        var result = await CompleteAsync(NewFile, timeout: TimeSpan.FromSeconds(30));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.FileSavedElsewhere));
        (result.Completed, result.FinalPath, result.SavedPath).Should().Be((false, NewFile, Path.Combine(shown, "Alpha needle gammaa.docx")));
        result.Error.Should().Contain("ignored the name set in its file name box").And.Contain("savedPath");
        result.Warnings.Should().ContainSingle(w => w.Contains("not typed") && w.Contains("Microsoft Word"));
        result.ElapsedMilliseconds.Should().BeLessThan(15_000, "the file is looked for from the short wait on, not when the call's time is used up");
        File.Exists(NewFile).Should().BeFalse();
    }

    [Fact]
    public async Task InADialogOfTheAgentsHost_ASaveUnderTheNameTheBoxHeld_IsFileSavedElsewhere_AndWarnsThatThePathWasNotTyped()
    {
        var shown = WordsSaveAsDialog();
        _action = FileDialogAction.Save;

        var result = await CreateSut().CompleteAsync(
            new FileDialogRequest(Dialog, NewFile, FileDialogAction.Save, AllowHostTarget: true, Timeout: TimeSpan.FromSeconds(30))
            {
                ConfirmedHost = new HostTargetApproval(Dialog, 4242)
            });

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.FileSavedElsewhere));
        result.SavedPath.Should().Be(Path.Combine(shown, "Alpha needle gammaa.docx"));
        _acted.Where(a => a.Action == ElementActionKind.SetValue).Should().ContainSingle().Which.Mode.Should().Be(ElementValueMode.Value);
        result.Warnings.Should().ContainSingle(w => w.Contains("not typed") && w.Contains("agent's host") && w.Contains("Microsoft Word"));
    }

    [Fact]
    public async Task ASaveUnderTheNameTheBoxHeld_InThePathsOwnFolder_IsFileSavedElsewhere()
    {
        // The dialog shows the path's folder: the application ignored only the name
        _heldBefore = "Alpha needle gammaa";
        _takesOnlyATypedName = true;
        _toolbars = [Element("w2e7", $"Address: {_folder}", "1001", "ToolBar")];
        ThePathCannotBeTyped();

        var result = await CompleteAsync(NewFile, timeout: TimeSpan.FromSeconds(30));

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.FileSavedElsewhere));
        result.SavedPath.Should().Be(Path.Combine(_folder, "Alpha needle gammaa.docx"));
    }

    [Fact]
    public async Task AFileUnderTheNameTheBoxHeld_ThatWasInTheDialogsFolderBefore_IsNotTakenForTheSave()
    {
        var shown = WordsSaveAsDialog();
        ThePathCannotBeTyped();
        _applicationSaves = false;
        File.WriteAllText(Path.Combine(shown, "Alpha needle gammaa.docx"), "an older document of that name");

        var result = await CompleteAsync(NewFile, timeout: ShortTimeout);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.SaveNotConfirmed));
        result.SavedPath.Should().BeNull();
        result.Warnings.Should().ContainSingle(w => w.Contains("not typed"));
    }

    [Fact]
    public async Task SeveralFilesWrittenUnderTheNameTheBoxHeld_AreNoConfirmedSave_AndAreNamed()
    {
        var shown = WordsSaveAsDialog();
        ThePathCannotBeTyped();
        PressCloses(() =>
        {
            File.WriteAllText(Path.Combine(shown, "Alpha needle gammaa.docx"), "x");
            File.WriteAllText(Path.Combine(shown, "Alpha needle gammaa.pdf"), "x");
        });

        var result = await CompleteAsync(NewFile, timeout: ShortTimeout);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.SaveNotConfirmed));
        result.SavedPath.Should().BeNull();
        result.Error.Should().Contain(Path.Combine(shown, "Alpha needle gammaa.docx")).And.Contain(Path.Combine(shown, "Alpha needle gammaa.pdf"));
    }

    [Fact]
    public async Task AFileUnderTheNameTheBoxHeld_IsNotLookedFor_WhenThePathWasTyped()
    {
        // Typed, the name is the application's to take; a file under the old name then is another's (an automatic save)
        var shown = WordsSaveAsDialog();
        PressCloses(() => File.WriteAllText(Path.Combine(shown, "Alpha needle gammaa.docx"), "x"));

        var result = await CompleteAsync(NewFile, timeout: ShortTimeout);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.SaveNotConfirmed));
        result.SavedPath.Should().BeNull();
        result.Warnings.Should().BeNull();
    }

    [Fact]
    public async Task ABoxThatHeldAPathBefore_GivesNoNameToLookFor()
    {
        // What the box held is a file's name only when it has no folder in it
        var shown = WordsSaveAsDialog(@"C:\Elsewhere\Alpha.docx");
        ThePathCannotBeTyped();
        _applicationSaves = false;

        var result = await CompleteAsync(NewFile, timeout: ShortTimeout);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.SaveNotConfirmed));
        Directory.EnumerateFiles(shown).Should().BeEmpty();
    }

    [Fact]
    public async Task InADialogOfTheAgentsHost_ThePathIsNotTyped()
    {
        // The user's yes was to the path set directly (the tool's question says so), not to keys typed into the host
        _set = request => PathSet(request, false, "ive ");
        _action = FileDialogAction.Save;
        var approval = new HostTargetApproval(Dialog, 4242);

        var result = await CreateSut().CompleteAsync(
            new FileDialogRequest(Dialog, NewFile, FileDialogAction.Save, AllowHostTarget: true, Timeout: TimeSpan.FromSeconds(5)) { ConfirmedHost = approval });

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.FileNameNotSet));
        result.Error.Should().Contain("holds 'ive '").And.Contain("not typed");
        _acted.Should().ContainSingle().Which.Mode.Should().Be(ElementValueMode.Value);
    }

    [Fact]
    public async Task InADialogOfTheAgentsHost_ABoxThatCannotBeReadBack_IsNotTypedIntoEither()
    {
        _set = request => PathSet(request, null);
        _action = FileDialogAction.Save;
        var approval = new HostTargetApproval(Dialog, 4242);

        var result = await CreateSut().CompleteAsync(
            new FileDialogRequest(Dialog, NewFile, FileDialogAction.Save, AllowHostTarget: true, Timeout: TimeSpan.FromSeconds(5)) { ConfirmedHost = approval });

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.FileNameNotSet));
        result.Error.Should().Contain("could not be read back").And.Contain("not typed").And.Contain("not pressed");
        _acted.Should().ContainSingle().Which.Mode.Should().Be(ElementValueMode.Value);
        File.Exists(NewFile).Should().BeFalse();
    }

    [Fact]
    public async Task WhileInputIsPaused_NothingIsRead()
    {
        _session.Setup(s => s.IsPaused).Returns(true);

        var result = await CompleteAsync(NewFile);

        result.ErrorCode.Should().Be(nameof(WindowErrorCode.PausedByUser));
        _dialogs.Verify(d => d.Locate(It.IsAny<nint>()), Times.Never);
    }

    [Theory]
    [InlineData(FileDialogAction.Save)]
    [InlineData(FileDialogAction.Open)]
    public async Task WithoutNamingTheDialog_IsInvalidArguments_AndNothingIsLocatedOrTyped(FileDialogAction action)
    {
        // The file dialog in front may be another application's, which would then save its document under the path
        File.WriteAllText(NewFile, "x");

        var result = await CreateSut().CompleteAsync(new FileDialogRequest(0, NewFile, action, Overwrite: true, Timeout: TimeSpan.FromSeconds(5)));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("InvalidArguments");
        result.Error.Should().Contain("handle").And.Contain("window").And.Contain("Nothing was done");
        _dialogs.Verify(d => d.Locate(It.IsAny<nint>()), Times.Never);
        _acted.Should().BeEmpty();
    }

    [Fact]
    public async Task TheWindowNamed_IsWhereTheFileDialogIsLocated()
    {
        await CompleteAsync(NewFile);

        _dialogs.Verify(d => d.Locate(Dialog), Times.Once);
    }

    [Fact]
    public async Task NoFileDialog_IsTheLocatorsError()
    {
        _dialogs.Setup(d => d.Locate(It.IsAny<nint>())).Returns(DialogLocation.Failed(nameof(UIElementErrorCode.DialogNotFound), "No dialog."));

        var result = await CompleteAsync(NewFile);

        result.ErrorCode.Should().Be(nameof(UIElementErrorCode.DialogNotFound));
    }
}
