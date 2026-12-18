using Helmsman.Tools;

namespace Helmsman.Tests.Unit.Tools;

/// <summary>
/// observe 'changes': two of get_desktop_state's reads compared into lines added, removed and changed (matched by ref), the
/// window's title, the window in front, the popups and the focus; a line that only moved is counted, not listed.
/// </summary>
public class DesktopStateChangesTests
{
    private const long Window = 0x1A0B2C;
    private static readonly DesktopWindow Notepad = new(Window, "notes.txt - Notepad", "notepad", 4242);

    private const string Form =
        "w1e1 Window 'Form' @0,0 800x600\n" +
        "  w1e2 Edit 'Name' aid=name @10,10 200x20\n" +
        "  w1e3 Button 'Save' aid=save @10,40 80x24 [disabled]\n" +
        "  w1e4 CheckBox 'Remember' @10,70 80x20";

    [Fact]
    public void Compare_SameReads_IsUnchanged()
    {
        var changes = DesktopStateChanges.Compare(Read(Form), Read(Form), beforeWindowGone: false);

        Assert.False(changes.Changed);
        Assert.Null(changes.Warning);
        Assert.Equal(Window, changes.WindowHandle);
        Assert.Null(changes.Added);
        Assert.Null(changes.Removed);
        Assert.Null(changes.Updated);
        Assert.Null(changes.Moved);
        Assert.Null(changes.Foreground);
        Assert.Null(changes.Focus);
        Assert.Null(changes.TitleWas);
    }

    [Fact]
    public void Compare_LineOnlyMoved_IsCountedNotListed()
    {
        var after = Form.Replace("@10,40 80x24", "@12,44 90x24", StringComparison.Ordinal);

        var changes = DesktopStateChanges.Compare(Read(Form), Read(after), beforeWindowGone: false);

        Assert.False(changes.Changed);
        Assert.Equal(1, changes.Moved);
        Assert.Null(changes.Updated);
    }

    [Fact]
    public void Compare_EnabledAndRenamed_ListsTheNewLineAndWhatItWas()
    {
        var after = Form
            .Replace("80x24 [disabled]", "80x24", StringComparison.Ordinal)
            .Replace("'Remember'", "'Remember me'", StringComparison.Ordinal);

        var changes = DesktopStateChanges.Compare(State(Form), State(after), beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal(
            "w1e3 Button 'Save' aid=save (now enabled)\n" +
            "w1e4 CheckBox 'Remember me' (was 'Remember')",
            changes.Updated);
    }

    [Fact]
    public void Compare_NewAndGoneLines_ListedWithoutIndentation_GoneWithoutBounds()
    {
        var after = "w1e1 Window 'Form' @0,0 800x600\n" +
                    "  w1e2 Edit 'Name' aid=name @10,10 200x20\n" +
                    "  w1e3 Button 'Save' aid=save @10,40 80x24 [disabled]\n" +
                    "  w1e9 Text 'Saved' @10,100 80x20";

        var changes = DesktopStateChanges.Compare(State(Form), State(after), beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w1e9 Text 'Saved' @10,100 80x20", changes.Added);
        Assert.Equal("w1e4 CheckBox 'Remember'", changes.Removed);
        Assert.Null(changes.AddedMore);
    }

    [Fact]
    public void Compare_ManyNewLines_CapsAndCountsTheRest()
    {
        var after = Form + string.Concat(Enumerable.Range(10, 40).Select(i => $"\n  w1e{i} ListItem 'Item {i}' @0,{i} 10x10"));
        var gone = "w1e1 Window 'Form' @0,0 800x600";
        var many = gone + string.Concat(Enumerable.Range(10, 15).Select(i => $"\n  w1e{i} ListItem 'Item {i}' @0,{i} 10x10"));

        var added = DesktopStateChanges.Compare(State(Form), State(after), beforeWindowGone: false);
        var removed = DesktopStateChanges.Compare(State(many), State(gone), beforeWindowGone: false);

        Assert.Equal(DesktopStateChanges.MaxAdded, added.Added!.Split('\n').Length);
        Assert.Equal(40 - DesktopStateChanges.MaxAdded, added.AddedMore);
        Assert.Equal(DesktopStateChanges.MaxRemoved, removed.Removed!.Split('\n').Length);
        Assert.Equal(15 - DesktopStateChanges.MaxRemoved, removed.RemovedMore);
    }

    [Fact]
    public void Compare_LinesWithoutRef_MatchedByText()
    {
        var before = "w1e1 Window 'Form' @0,0 800x600\n  Text 'Hello' @1,1 5x5\n  Text 'Hello' @1,9 5x5";
        var after = "w1e1 Window 'Form' @0,0 800x600\n  Text 'Hello' @1,2 5x5\n  Text 'Bye' @1,9 5x5";

        var changes = DesktopStateChanges.Compare(State(before), State(after), beforeWindowGone: false);

        Assert.Equal("Text 'Bye' @1,9 5x5", changes.Added);
        Assert.Equal("Text 'Hello'", changes.Removed);
    }

    [Fact]
    public void Compare_PopupOpened_AddsItsLinesUnderItsHeader_AndNamesIt()
    {
        var popup = new ActivePopup("w1e50", 0x9000, PopupKind.Menu, "Context", "#32768", 4242, "notepad", Window, null);
        var after = "# popup 36864 Menu 'Context'\n  w1e51 MenuItem 'Copy' @5,5 50x20\n# window 1706796 'notes.txt - Notepad'\n" + Form;

        var changes = DesktopStateChanges.Compare(State(Form), State(after) with { Popups = [popup] }, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w1e50 36864 Menu 'Context'", changes.PopupsOpened);
        Assert.Equal("# popup 36864 Menu 'Context'\nw1e51 MenuItem 'Copy' @5,5 50x20", changes.Added);
    }

    [Fact]
    public void Compare_PopupClosed_ListsItsHandle()
    {
        var popup = new ActivePopup(null, 0x9000, PopupKind.Menu, null, "#32768", 4242, "notepad", Window, null);

        var changes = DesktopStateChanges.Compare(State(Form) with { Popups = [popup] }, State(Form), beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal([0x9000L], changes.PopupsClosed);
    }

    [Fact]
    public void Compare_FocusMoved_GivesTheFocusLine()
    {
        var before = State(Form) with { Focus = Focus("w1e2", "Edit", "Name", "name") };
        var after = State(Form) with { Focus = Focus("w1e3", "Button", "Save", "save") };

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w1e3 Button 'Save' aid=save", changes.Focus);
        Assert.Null(changes.FocusValueChanged);
    }

    [Fact]
    public void Compare_FocusedValueChanged_SaysSoWithoutTheValue()
    {
        var before = State(Form) with { Focus = Focus("w1e2", "Edit", "Name", "name") with { ValueStamp = 1 } };
        var after = State(Form) with { Focus = Focus("w1e2", "Edit", "Name", "name") with { ValueStamp = 2 } };

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.True(changes.FocusValueChanged);
        Assert.Null(changes.Focus);
    }

    [Fact]
    public void Compare_FocusedPasswordField_NothingElseDiffers_IsUnknownNotUnchanged()
    {
        // A password's value is never read, so typing one changes nothing the comparison sees: it cannot say nothing changed
        var before = Read(Form) with { Focus = Focus("w1e2", "Edit", "Pin", null, password: true) };
        var after = Read(Form) with { Focus = Focus("w1e2", "Edit", "Pin", null, password: true) };

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Null(changes.FocusValueChanged);
        Assert.Contains("password", changes.Warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_FocusedContentThatOnlyTheTextPatternShows_NothingElseDiffers_IsUnknownNotUnchanged()
    {
        // Text typed into a terminal or a document changes no value the reads hold: they cannot say nothing changed
        var focus = Focus("w1e2", "Document", "Terminal", null) with { ContentUnread = true };

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = focus }, Read(Form) with { Focus = focus },
            beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal(TextUnseen, changes.Warning);
    }

    private const string TextUnseen =
        "changed is null: nothing differs, but the text of an element in the window (a terminal, a document or an edit without " +
        "a value) is not read, so a change to it cannot be seen.";

    private const string StatesUnseen = "changed is null: nothing differs, but some elements' states or values were not read.";

    private const string Pane =
        "w1e1 Window 'Editor' @0,0 800x600\n" +
        "  w1e2 Document 'Notes' @0,30 800x570\n" +
        "  w1e3 Button 'Save' @10,0 80x24";

    [Fact]
    public void Compare_AnUnfocusedTextPaneWithoutLines_NothingDiffers_IsUnknownNotUnchanged()
    {
        // A document whose content only the Text pattern shows, and no line of the read lies inside it: its text is never read
        var pane = new ElementStamp { TextUnread = true };

        var changes = DesktopStateChanges.Compare(Stamped(Pane, new ElementStamp(), pane, new ElementStamp()),
            Stamped(Pane, new ElementStamp(), pane, new ElementStamp()), beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal(TextUnseen, changes.Warning);
    }

    [Fact]
    public void Compare_AnUnfocusedTextPaneWithoutLines_SomethingElseDiffers_IsChanged()
    {
        var pane = new ElementStamp { TextUnread = true };
        var after = Pane.Replace("'Save'", "'Save all'", StringComparison.Ordinal);

        var changes = DesktopStateChanges.Compare(Stamped(Pane, new ElementStamp(), pane, new ElementStamp()),
            Stamped(after, new ElementStamp(), pane, new ElementStamp()), beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Null(changes.Warning);
    }

    [Fact]
    public void Compare_ATextPaneWithTextLinesInside_IsRead_NothingDiffers_IsUnchanged()
    {
        // A web page's document: its content shows as the text lines inside it, which are compared
        const string page = "w1e1 Window 'Browser' @0,0 800x600\n  w1e2 Document 'Page' @0,30 800x570\n" +
                            "    w1e3 Hyperlink 'Home' @10,40 60x20\n      w1e4 Text 'Home' @10,40 60x20";
        var pane = new ElementStamp { TextUnread = true };
        var text = new ElementStamp(TextOnly: true);

        var changes = DesktopStateChanges.Compare(Stamped(page, new ElementStamp(), pane, new ElementStamp(), text),
            Stamped(page, new ElementStamp(), pane, new ElementStamp(), text), beforeWindowGone: false);

        Assert.False(changes.Changed);
        Assert.Null(changes.Warning);
    }

    [Theory]
    [InlineData("    w1e3 Hyperlink 'Terms' @10,40 60x20")]
    [InlineData("    w1e3 ScrollBar 'Vertical' @780,30 20x570\n      w1e4 Button 'Line down' @780,580 20x20\n" +
                "      w1e5 Text 'Position' @780,50 20x20")]
    public void Compare_ATextPaneWithNoTextLineInside_IsNotRead_NothingDiffers_IsUnknownNotUnchanged(string inside)
    {
        // A rich text box holding a link, a document with its scroll bar: neither shows the text
        var page = "w1e1 Window 'Editor' @0,0 800x600\n  w1e2 Document 'Notes' @0,30 800x570\n" + inside;
        var stamps = new ElementStamp?[] { new(), new() { TextUnread = true } }
            .Concat(inside.Split('\n')
                .Select(l => (ElementStamp?)new ElementStamp(TextOnly: l.Contains(" Text ", StringComparison.Ordinal))))
            .ToArray();

        var changes = DesktopStateChanges.Compare(Stamped(page, stamps), Stamped(page, stamps), beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal(TextUnseen, changes.Warning);
    }

    [Fact]
    public void Compare_AFocusedDocumentWithOnlyALinkInside_IsNotRead_NothingDiffers_IsUnknownNotUnchanged()
    {
        const string page = "w1e1 Window 'Editor' @0,0 800x600\n  w1e2 Document 'Notes' @0,30 800x570\n" +
                            "    w1e3 Hyperlink 'Terms' @10,40 60x20";
        var focus = Focus("w1e2", "Document", "Notes", null) with { ContentUnread = true };

        var changes = DesktopStateChanges.Compare(Read(page) with { Focus = focus }, Read(page) with { Focus = focus },
            beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal(TextUnseen, changes.Warning);
    }

    [Fact]
    public void Compare_AWindowOfOrdinaryEditsAndTexts_NothingDiffers_IsUnchanged()
    {
        const string form = "w1e1 Window 'Form' @0,0 800x600\n  w1e2 Text 'Name' @10,10 60x20\n  w1e3 Edit 'Name' @80,10 200x20\n" +
                            "  w1e4 Edit 'City' @80,40 200x20";
        var stamps = new ElementStamp?[] { new(), new(TextOnly: true), new(ValueHash: 3), new(ValueHash: 4) };

        var changes = DesktopStateChanges.Compare(Stamped(form, stamps), Stamped(form, stamps), beforeWindowGone: false);

        Assert.False(changes.Changed);
        Assert.Null(changes.Warning);
    }

    [Fact]
    public void Compare_AFocusedDocumentWithTextLinesInside_IsRead_NothingDiffers_IsUnchanged()
    {
        // A focused web page: no value, but its content is the text lines inside it
        const string page = "w1e1 Window 'Browser' @0,0 800x600\n  w1e2 Document 'Page' @0,30 800x570\n" +
                            "    w1e3 Text 'Welcome' @10,40 60x20";
        var focus = Focus("w1e2", "Document", "Page", null) with { ContentUnread = true };
        var stamps = new ElementStamp?[] { new(), new(), new(TextOnly: true) };

        var changes = DesktopStateChanges.Compare(Stamped(page, stamps) with { Focus = focus },
            Stamped(page, stamps) with { Focus = focus }, beforeWindowGone: false);

        Assert.False(changes.Changed);
        Assert.Null(changes.Warning);
    }

    [Fact]
    public void Compare_FocusInAnotherWindow_DoesNotCount_NothingDiffers_IsUnchanged()
    {
        // The focus is read across the desktop: a terminal or a password field in another window says nothing about this one
        var terminal = Focus("w2e1", "Document", "Terminal", null) with { ContentUnread = true, WindowHandle = 0x999 };
        var password = Focus("w2e2", "Edit", "Pin", null, password: true) with { WindowHandle = 0x999 };

        var withTerminal = DesktopStateChanges.Compare(Read(Form) with { Focus = terminal }, Read(Form) with { Focus = terminal },
            beforeWindowGone: false);
        var withPassword = DesktopStateChanges.Compare(Read(Form) with { Focus = password }, Read(Form) with { Focus = password },
            beforeWindowGone: false);

        Assert.False(withTerminal.Changed);
        Assert.False(withPassword.Changed);
    }

    [Fact]
    public void Compare_APasswordFieldInTheWindow_NotFocusedNorActedOn_NothingDiffers_IsUnchanged()
    {
        var stamps = new ElementStamp?[] { new(), new() { IsPassword = true }, new(), new() };

        var changes = DesktopStateChanges.Compare(Stamped(Form, stamps), Stamped(Form, stamps), beforeWindowGone: false);

        Assert.False(changes.Changed);
        Assert.Null(changes.Warning);
    }

    private static DesktopState WithoutFocus(DesktopState state, string errorCode) =>
        state with { Focus = null, Errors = [new DesktopStateError("focus", errorCode, "The focus was not read.")] };

    [Fact]
    public void Compare_FocusInAPasswordField_ThenNothingHasTheFocus_NothingDiffers_IsUnknownNotUnchanged()
    {
        // type_text into a login form's password box, and the read after it finds no focus: the typing cannot be seen
        var focus = Focus("w1e2", "Edit", "Pin", null, password: true);

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = focus }, WithoutFocus(Read(Form), "ElementNotFound"),
            beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Contains("password", changes.Warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_FocusOnUnreadText_ThenNothingHasTheFocus_NothingDiffers_IsUnknownNotUnchanged()
    {
        var focus = Focus("w1e2", "Pane", "Terminal", null) with { ContentUnread = true };

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = focus }, WithoutFocus(Read(Form), "ElementNotFound"),
            beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal(TextUnseen, changes.Warning);
    }

    /// <summary>The warning when a focus read failed and nothing else differs.</summary>
    private const string FocusUnseen =
        "changed is null: nothing differs, but the focus could not be read, so a change in the focused element, such as " +
        "typing into it, cannot be seen.";

    [Theory]
    [InlineData("OperationTimedOut", true, true)]
    [InlineData("OperationTimedOut", true, false)]
    [InlineData("OperationTimedOut", false, true)]
    [InlineData("OperationException", true, true)]
    [InlineData("NotResponding", false, true)]
    public void Compare_AFocusReadFails_NothingElseDiffers_IsUnknownNotUnchanged(string errorCode, bool failsBefore, bool failsAfter)
    {
        // type_text "dir" into a terminal whose text area only the Text pattern shows, and the focus read times out
        var focus = Focus("w1e2", "Edit", "Name", "name") with { ValueStamp = 1 };
        var before = failsBefore ? WithoutFocus(Read(Form), errorCode) : Read(Form) with { Focus = focus };
        var after = failsAfter ? WithoutFocus(Read(Form), errorCode) : Read(Form) with { Focus = focus };

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal(FocusUnseen, changes.Warning);
        Assert.Null(changes.Focus);
    }

    [Theory]
    [InlineData("OperationTimedOut")]
    [InlineData("OperationException")]
    public void Compare_TheFocusReadFails_InAWindowWithAPasswordField_NothingDiffers_IsUnknownNotUnchanged(string errorCode)
    {
        // The focus may be in the password field: a read that failed cannot say it is not
        var stamps = new ElementStamp?[] { new(), new() { IsPassword = true }, new(), new() };

        var changes = DesktopStateChanges.Compare(WithoutFocus(Stamped(Form, stamps), errorCode),
            WithoutFocus(Stamped(Form, stamps), errorCode), beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal(FocusUnseen, changes.Warning);
    }

    [Fact]
    public void Compare_AFocusReadFails_SomethingElseDiffers_IsChanged()
    {
        var after = Form.Replace("80x24 [disabled]", "80x24", StringComparison.Ordinal);

        var changes = DesktopStateChanges.Compare(WithoutFocus(Read(Form), "OperationTimedOut"), Read(after) with
        {
            Focus = Focus("w1e2", "Edit", "Name", "name")
        }, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Null(changes.Focus);
        Assert.Null(changes.Warning);
    }

    [Theory]
    [InlineData("TargetDeniedByPolicy", Window)]
    [InlineData("TargetIsAgentHost", Window)]
    [InlineData("TargetDeniedByPolicy", 0x2B0CL)]
    [InlineData("TargetDeniedByPolicy", null)]
    public void Compare_AFocusRefused_WhileTheWindowOrItsPopupIsInFront_NothingDiffers_IsUnknownNotUnchanged(string errorCode,
        long? front)
    {
        // A password field of another process inside the window (a WebView2, a UWP broker) is refused, but it is in this window
        var popup = new ActivePopup(null, 0x2B0C, PopupKind.Dialog, "Sign in", "#32770", 4242, "notepad", Window, null);
        var foreground = front is { } handle ? new DesktopWindow(handle, "Front", "notepad", 4242) : null;
        var read = WithoutFocus(Read(Form), errorCode) with { Foreground = foreground, Popups = [popup] };

        var changes = DesktopStateChanges.Compare(read, read, beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal(FocusUnseen, changes.Warning);
    }

    [Theory]
    [InlineData("TargetDeniedByPolicy")]
    [InlineData("TargetIsAgentHost")]
    public void Compare_AFocusRefused_InAnotherWindowInFront_NothingDiffers_IsUnchanged(string errorCode)
    {
        var read = WithoutFocus(Read(Form), errorCode) with { Foreground = new DesktopWindow(0x999, "Vault", "vault", 77) };

        var changes = DesktopStateChanges.Compare(read, read, beforeWindowGone: false);

        Assert.False(changes.Changed);
        Assert.Null(changes.Warning);
    }

    [Theory]
    [InlineData("Edit")]
    [InlineData("ComboBox")]
    public void Compare_AFocusedElementWhoseValueCouldNotBeRead_NothingDiffers_IsUnknownNotUnchanged(string controlType)
    {
        // It announces the Value pattern, but the pattern object could not be obtained: no hash, as the read builds it
        var focus = Focus("w1e2", controlType, "Name", "name") with { ValueUnread = true, ContentUnread = controlType == "Edit" };

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = focus }, Read(Form) with { Focus = focus },
            beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal(StatesUnseen, changes.Warning);
    }

    [Fact]
    public void Compare_ATextPaneWithALineThatIsOnlyARef_DoesNotThrow_AndIsNotRead()
    {
        const string page = "w1e1 Window 'Editor' @0,0 800x600\n  w1e2 Document 'Notes' @0,30 800x570\n    w1e3";
        var stamps = new ElementStamp?[] { new(), new() { TextUnread = true }, new() };

        var changes = DesktopStateChanges.Compare(Stamped(page, stamps), Stamped(page, stamps), beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal(TextUnseen, changes.Warning);
    }

    [Fact]
    public void Compare_NothingHasTheFocus_InAWindowWithAPasswordField_NothingDiffers_IsUnchanged()
    {
        var stamps = new ElementStamp?[] { new(), new() { IsPassword = true }, new(), new() };

        var changes = DesktopStateChanges.Compare(WithoutFocus(Stamped(Form, stamps), "ElementNotFound"),
            WithoutFocus(Stamped(Form, stamps), "ElementNotFound"), beforeWindowGone: false);

        Assert.False(changes.Changed);
        Assert.Null(changes.Warning);
    }

    [Fact]
    public void Compare_TheFocusReadFails_InAWindowWithoutPasswordOrUnreadText_NothingDiffers_IsUnknownNotUnchanged()
    {
        // A terminal's text area is a Text element no stamp marks: what the window holds cannot clear a failed focus read
        var changes = DesktopStateChanges.Compare(WithoutFocus(Read(Form), "OperationTimedOut"),
            WithoutFocus(Read(Form), "OperationTimedOut"), beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal(FocusUnseen, changes.Warning);
    }

    [Fact]
    public void Compare_FocusInAPasswordFieldOfAPopupOfTheWindow_NothingDiffers_IsUnknownNotUnchanged()
    {
        // A dialog owned by the window has a top-level window of its own, which the read lists among the window's popups
        const long dialog = 0x2B0C;
        var popup = new ActivePopup(null, dialog, PopupKind.Dialog, "Sign in", "#32770", 4242, "notepad", Window, null);
        var focus = Focus("w2e1", "Edit", "Pin", null, password: true) with { WindowHandle = dialog };

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = focus, Popups = [popup] },
            Read(Form) with { Focus = focus, Popups = [popup] }, beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Contains("password", changes.Warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_APasswordFieldActedOn_NothingDiffers_IsUnknownNotUnchanged()
    {
        // element_action's set_value on a password field it never focused: its value is never read
        var stamps = new ElementStamp?[] { new(), new() { IsPassword = true }, new(), new() };

        var changes = DesktopStateChanges.Compare(Stamped(Form, stamps), Stamped(Form, stamps), beforeWindowGone: false, actedOn: "w1e2");

        Assert.Null(changes.Changed);
        Assert.Contains("password", changes.Warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_FocusedContentThatOnlyTheTextPatternShows_SomethingElseDiffers_IsChanged()
    {
        var focus = Focus("w1e2", "Document", "Terminal", null) with { ContentUnread = true };
        var after = Form.Replace("80x24 [disabled]", "80x24", StringComparison.Ordinal);

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = focus }, Read(after) with { Focus = focus },
            beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Null(changes.Warning);
    }

    [Fact]
    public void Compare_FocusedEditWithAValue_NothingDiffers_IsUnchanged()
    {
        var focus = Focus("w1e2", "Edit", "Name", "name") with { ValueStamp = 5 };

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = focus }, Read(Form) with { Focus = focus },
            beforeWindowGone: false);

        Assert.False(changes.Changed);
        Assert.Null(changes.Warning);
    }

    [Fact]
    public void Compare_FocusedPasswordField_SomethingElseDiffers_IsChanged()
    {
        var focus = Focus("w1e2", "Edit", "Pin", null, password: true);
        var after = Form.Replace("80x24 [disabled]", "80x24", StringComparison.Ordinal);

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = focus }, Read(after) with { Focus = focus },
            beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Null(changes.Warning);
    }

    [Fact]
    public void Compare_FocusValueReadOnlyOnce_IsUnknown_NotAValueChange()
    {
        // The same element by its description, its value read in one of the reads only: nothing says the value changed
        var before = Read(Form) with { Focus = Focus("w1e2", "Edit", "Name", "name") };
        var after = Read(Form) with { Focus = Focus("w1e2", "Edit", "Name", "name") with { ValueStamp = 7 } };

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.Null(changes.FocusValueChanged);
        Assert.Null(changes.Changed);
        Assert.NotNull(changes.Warning);
    }

    [Fact]
    public void Compare_FocusMovedToAnElementWithAValue_IsAFocusChange_NotAValueChange()
    {
        var before = Read(Form) with { Focus = Focus("w1e3", "Button", "Save", "save") };
        var after = Read(Form) with { Focus = Focus("w1e2", "Edit", "Name", "name") with { ValueStamp = 7 } };

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w1e2 Edit 'Name' aid=name", changes.Focus);
        Assert.Null(changes.FocusValueChanged);
    }

    [Fact]
    public void Compare_ReadsWithoutStamps_NothingDiffers_IsUnknownNotUnchanged()
    {
        // A tree that reads no states (UI Automation 2, another IUiaTree) cannot show a toggle or a value that changed
        var changes = DesktopStateChanges.Compare(State(Form), State(Form), beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.NotNull(changes.Warning);
    }

    [Fact]
    public void Compare_ALineWhoseStatesWereNotRead_NothingDiffers_IsUnknownNotUnchanged()
    {
        // A level too wide to read cached, or an element read on its own: its line has a stamp, but not its states
        var unread = new ElementStamp(StatesRead: false);
        var before = Stamped(Form, new ElementStamp(), new ElementStamp(), new ElementStamp(), unread);
        var after = Stamped(Form, new ElementStamp(), new ElementStamp(), new ElementStamp(), unread);

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.NotNull(changes.Warning);
    }

    [Fact]
    public void Compare_ALineWhoseStatesWereNotRead_SomethingElseDiffers_IsChanged()
    {
        var after = Form.Replace("'Remember'", "'Remember me'", StringComparison.Ordinal);

        var changes = DesktopStateChanges.Compare(State(Form), State(after), beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Null(changes.Warning);
    }

    [Fact]
    public void Compare_LinesWhoseStatesWereNotRead_NeverTurnADifferenceIntoUnknown()
    {
        // Every line but the edit unread (a password field, a level too wide): the edit's value that changed is still a change
        var unread = new ElementStamp(StatesRead: false);
        var before = Stamped(Form, unread, new ElementStamp(ValueHash: 1), unread, unread) with
        {
            Focus = Focus("w1e5", "Edit", "Pin", null, password: true)
        };
        var after = Stamped(Form, unread, new ElementStamp(ValueHash: 2), unread, unread) with
        {
            Focus = Focus("w1e5", "Edit", "Pin", null, password: true)
        };

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w1e2 Edit 'Name' aid=name (value changed)", changes.Updated);
        Assert.Null(changes.Warning);
    }

    [Fact]
    public void Compare_TitleAndForegroundChanged_AreReported()
    {
        var other = new DesktopWindow(0x4444, "Save As", "notepad", 4242);
        var after = State(Form) with { WindowTitle = "*notes.txt - Notepad", Foreground = other };

        var changes = DesktopStateChanges.Compare(State(Form), after, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("notes.txt - Notepad", changes.TitleWas);
        Assert.Equal("*notes.txt - Notepad", changes.WindowTitle);
        Assert.Equal(other, changes.Foreground);
    }

    [Fact]
    public void Compare_AnotherWindowRead_ListsAllItsLinesAsAdded()
    {
        var dialog = new DesktopWindow(0x4444, "Saved", "notepad", 4242);
        var after = State("w2e1 Window 'Saved' @0,0 100x100\n  w2e2 Button 'OK' @5,5 20x10") with
        {
            WindowHandle = 0x4444, WindowTitle = "Saved", Foreground = dialog
        };

        var changes = DesktopStateChanges.Compare(State(Form), after, beforeWindowGone: true);

        Assert.True(changes.Changed);
        Assert.True(changes.WindowClosed);
        Assert.Equal(Window, changes.WindowWas);
        Assert.Equal(0x4444, changes.WindowHandle);
        Assert.Equal("w2e1 Window 'Saved' @0,0 100x100\nw2e2 Button 'OK' @5,5 20x10", changes.Added);
    }

    [Fact]
    public void Compare_TruncatedRead_IsMarked()
    {
        var after = State(Form) with
        {
            Elements = new DesktopElements(Form, 4, true, UIElementTruncationReason.MaxElements, ElementSearchScope.Window)
        };

        Assert.True(DesktopStateChanges.Compare(State(Form), after, beforeWindowGone: false).Truncated);
    }

    // The acts below change no line of a plain read: only the stamps a comparison read carries tell them apart

    [Fact]
    public void Compare_ToggleOfAnUnfocusedCheckBox_IsUpdatedWithItsNewState()
    {
        var before = Stamped(Form, null, null, null, new ElementStamp(ToggleState: 0));
        var after = Stamped(Form, null, null, null, new ElementStamp(ToggleState: 1));

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w1e4 CheckBox 'Remember' (now on)", changes.Updated);
    }

    [Fact]
    public void Compare_SpaceOrClickOnTheFocusedCheckBox_IsUpdated_ThoughTheFocusStayed()
    {
        var focus = Focus("w1e4", "CheckBox", "Remember", null);
        var before = Stamped(Form, null, null, null, new ElementStamp(ToggleState: 1)) with { Focus = focus };
        var after = Stamped(Form, null, null, null, new ElementStamp(ToggleState: 0)) with { Focus = focus };

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Null(changes.Focus);
        Assert.Equal("w1e4 CheckBox 'Remember' (now off)", changes.Updated);
    }

    [Fact]
    public void Compare_SelectOfAnItem_IsUpdated()
    {
        const string list = "w1e1 List 'Size' @0,0 100x100\n  w1e2 ListItem 'Small' @0,0 100x20\n  w1e3 ListItem 'Large' @0,20 100x20";
        var before = Stamped(list, null, new ElementStamp(IsSelected: true), new ElementStamp(IsSelected: false));
        var after = Stamped(list, null, new ElementStamp(IsSelected: false), new ElementStamp(IsSelected: true));

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w1e2 ListItem 'Small' (now unselected)\nw1e3 ListItem 'Large' (now selected)", changes.Updated);
    }

    [Fact]
    public void Compare_SetValueOfAnUnfocusedEdit_SaysTheValueChanged_WithoutTheValue()
    {
        var before = Stamped(Form, null, new ElementStamp(ValueHash: 11), null, null);
        var after = Stamped(Form, null, new ElementStamp(ValueHash: 12), null, null);

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w1e2 Edit 'Name' aid=name (value changed)", changes.Updated);
        Assert.Null(changes.FocusValueChanged);
    }

    [Fact]
    public void Compare_SliderMoved_SaysTheValueChanged()
    {
        const string slider = "w1e1 Window 'Sound' @0,0 300x100\n  w1e4 Slider 'Volume' @10,10 200x20";
        var before = Stamped(slider, null, new ElementStamp(RangeValue: 20));
        var after = Stamped(slider, null, new ElementStamp(RangeValue: 35));

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w1e4 Slider 'Volume' (value changed)", changes.Updated);
    }

    [Fact]
    public void Compare_ExpandedTreeItem_IsUpdated()
    {
        const string tree = "w1e1 Tree 'Folders' @0,0 300x300\n  w1e2 TreeItem 'Documents' @0,0 300x20";
        var before = Stamped(tree, null, new ElementStamp(ExpandCollapseState: 0));
        var after = Stamped(tree, null, new ElementStamp(ExpandCollapseState: 1));

        Assert.Equal("w1e2 TreeItem 'Documents' (now expanded)",
            DesktopStateChanges.Compare(before, after, beforeWindowGone: false).Updated);
    }

    [Fact]
    public void Compare_StampsOfOneReadOnly_AreNotCompared_AndCannotSayNothingChanged()
    {
        var before = Stamped(Form, null, null, null, new ElementStamp(ToggleState: 0));

        var changes = DesktopStateChanges.Compare(before, State(Form), beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Null(changes.Updated);
    }

    [Fact]
    public void Compare_ResultTextChanged_IsUpdatedWithWhatItWas()
    {
        const string calculator = "w1e1 Window 'Calculator' @0,0 300x400\n  w1e12 Text 'Display is 0' @0,0 300x50\n  w1e13 Button 'Equals' @0,350 75x50";
        var after = calculator.Replace("Display is 0", "Display is 42", StringComparison.Ordinal);
        var text = new ElementStamp(TextOnly: true);

        var changes = DesktopStateChanges.Compare(Stamped(calculator, null, text, null), Stamped(after, null, text, null),
            beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w1e12 Text 'Display is 42' (was 'Display is 0')", changes.Updated);
    }

    [Fact]
    public void Compare_TextsAddedOrRemoved_AreCountedNotListed()
    {
        const string before = "w1e1 Window 'Form' @0,0 800x600\n  w1e5 Text 'Ready' @0,580 100x20";
        const string after = "w1e1 Window 'Form' @0,0 800x600\n  w1e6 Text 'Saved' @0,580 100x20\n  w1e7 Text 'at 10:02' @100,580 100x20\n" +
                             "  w1e8 Button 'Undo' @200,580 60x20";
        var text = new ElementStamp(TextOnly: true);

        var changes = DesktopStateChanges.Compare(Stamped(before, null, text), Stamped(after, null, text, text, null),
            beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w1e8 Button 'Undo' @200,580 60x20", changes.Added);
        Assert.Null(changes.Removed);
        Assert.Equal(3, changes.TextsAddedOrRemoved);
    }

    [Fact]
    public void Compare_OnlyATextAdded_IsAChange()
    {
        const string before = "w1e1 Window 'Form' @0,0 800x600";
        const string after = "w1e1 Window 'Form' @0,0 800x600\n  w1e6 Text 'Saved' @0,580 100x20";

        var changes = DesktopStateChanges.Compare(Stamped(before, (ElementStamp?)null),
            Stamped(after, null, new ElementStamp(TextOnly: true)),
            beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Null(changes.Added);
        Assert.Equal(1, changes.TextsAddedOrRemoved);
    }

    [Fact]
    public void Compare_ControlDisabled_IsUpdatedAsDisabled_NotRemoved()
    {
        var after = Form.Replace("200x20", "200x20 [disabled]", StringComparison.Ordinal);

        var changes = DesktopStateChanges.Compare(State(Form), State(after), beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w1e2 Edit 'Name' aid=name (now disabled)", changes.Updated);
        Assert.Null(changes.Removed);
    }

    [Fact]
    public void Compare_TruncatedReadWithNoDifference_IsNotFalse()
    {
        var truncated = State(Form) with
        {
            Elements = new DesktopElements(Form, 4, true, UIElementTruncationReason.MaxElements, ElementSearchScope.Window)
        };

        var changes = DesktopStateChanges.Compare(truncated, truncated, beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.True(changes.Truncated);
        Assert.Equal("changed is null: nothing differs, but a read stopped at its limit, so a change past it cannot be seen.",
            changes.Warning);
    }

    [Fact]
    public void Compare_TruncatedReadAfter_DoesNotReportTheLinesPastItsCapRemoved()
    {
        const string shorter = "w1e1 Window 'Form' @0,0 800x600\n  w1e2 Edit 'Name' aid=name @10,10 200x20";
        var after = State(shorter) with
        {
            Elements = new DesktopElements(shorter, 2, true, UIElementTruncationReason.MaxElements, ElementSearchScope.Window)
        };

        var changes = DesktopStateChanges.Compare(State(Form), after, beforeWindowGone: false);

        Assert.Null(changes.Removed);
        Assert.Null(changes.Changed);
        Assert.True(changes.Truncated);
    }

    [Fact]
    public void Compare_TruncatedReadBefore_DoesNotReportTheLinesPastItsCapAdded_ButStillTheUpdates()
    {
        const string shorter = "w1e1 Window 'Form' @0,0 800x600\n  w1e2 Edit 'Name' aid=name @10,10 200x20";
        var before = State(shorter) with
        {
            Elements = new DesktopElements(shorter, 2, true, UIElementTruncationReason.MaxElements, ElementSearchScope.Window)
        };
        var after = Form.Replace("'Name'", "'Full name'", StringComparison.Ordinal);

        var changes = DesktopStateChanges.Compare(before, State(after), beforeWindowGone: false);

        Assert.Null(changes.Added);
        Assert.True(changes.Changed);
        Assert.Equal("w1e2 Edit 'Full name' aid=name (was 'Name')", changes.Updated);
    }

    [Fact]
    public void Unusable_FailedErroredOrTimedOutRead_SaysWhy_ElseNull()
    {
        var failed = State(Form) with { Success = false, Error = "boom" };
        var elements = State(Form) with { Errors = [new DesktopStateError("elements", "Timeout", "slow")] };
        var timedOut = State(Form) with
        {
            Elements = new DesktopElements(Form, 4, true, UIElementTruncationReason.Timeout, ElementSearchScope.Window)
        };
        var screenshot = State(Form) with { Errors = [new DesktopStateError("screenshot", "Failed", "no")] };

        Assert.Equal("boom", DesktopStateChanges.Unusable(failed));
        Assert.Contains("elements", DesktopStateChanges.Unusable(elements), StringComparison.Ordinal);
        Assert.NotNull(DesktopStateChanges.Unusable(timedOut));
        Assert.Null(DesktopStateChanges.Unusable(screenshot));
        Assert.Null(DesktopStateChanges.Unusable(State(Form)));
    }

    [Fact]
    public void Compare_AnElementActedOnThatNeitherReadHolds_NothingDiffers_IsUnknownNotUnchanged()
    {
        // element_action on an element deeper than the read goes: a change to it cannot be seen
        var changes = DesktopStateChanges.Compare(Read(Form), Read(Form), beforeWindowGone: false, actedOn: "w1e9");

        Assert.Null(changes.Changed);
        Assert.Equal(ActedOnUnseen, changes.Warning);
    }

    [Fact]
    public void Compare_AnElementActedOnThatOneReadHolds_IsAddedOrRemoved()
    {
        const string withoutCheckBox = "w1e1 Window 'Form' @0,0 800x600\n  w1e2 Edit 'Name' aid=name @10,10 200x20\n" +
                                       "  w1e3 Button 'Save' aid=save @10,40 80x24 [disabled]";

        var removed = DesktopStateChanges.Compare(Read(Form), Read(withoutCheckBox), beforeWindowGone: false, actedOn: "w1e4");
        var added = DesktopStateChanges.Compare(Read(withoutCheckBox), Read(Form), beforeWindowGone: false, actedOn: "w1e4");

        Assert.True(removed.Changed);
        Assert.True(added.Changed);
    }

    /// <summary>The warning when the element acted on is in neither read.</summary>
    private const string ActedOnUnseen =
        "changed is null: nothing differs, but the element acted on is not among the elements read (it may lie deeper than " +
        "the read goes), so a change to it cannot be seen.";

    [Fact]
    public void Compare_TheFocusInTheWindowOnAnElementThatNeitherReadHolds_NothingDiffers_IsUnknownNotUnchanged()
    {
        // The focused element's states (a toggle, a selection) are compared only on its line: Space on a deep checkbox
        var deep = Focus("w1e9", "CheckBox", "Deep", null) with { HasStates = true };
        var noRef = Focus("w1e2", "CheckBox", "Name", "name") with { Ref = null, HasStates = true };

        var deeper = DesktopStateChanges.Compare(Read(Form) with { Focus = deep }, Read(Form) with { Focus = deep },
            beforeWindowGone: false);
        var unnamed = DesktopStateChanges.Compare(Read(Form) with { Focus = noRef }, Read(Form) with { Focus = noRef },
            beforeWindowGone: false);

        Assert.Null(deeper.Changed);
        Assert.Equal(FocusOutsideUnseen, deeper.Warning);
        Assert.Null(unnamed.Changed);
        Assert.Equal(FocusOutsideUnseen, unnamed.Warning);
    }

    [Theory]
    [InlineData("w1e9", "Window")]
    [InlineData("w1e9", "Pane")]
    [InlineData("w1e9", "Document")]
    [InlineData(null, "Pane")]
    public void Compare_TheFocusInTheWindowOnAnElementThatNeitherReadHolds_WithNoStateToRead_NothingDiffers_IsUnchanged(
        string? elementRef, string type)
    {
        // A window, a pane or a page with no input focused: no toggle, selection, expand state or range value to miss
        var focus = Focus("w1e9", type, "Form", null) with { Ref = elementRef };

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = focus }, Read(Form) with { Focus = focus },
            beforeWindowGone: false);

        Assert.False(changes.Changed);
        Assert.Null(changes.Warning);
    }

    [Theory]
    [InlineData("CheckBox")]
    [InlineData("ListItem")]
    public void Compare_TheFocusInTheWindowOnAnElementWithStatesThatNeitherReadHolds_NothingDiffers_IsUnknown(string type)
    {
        var focus = Focus("w1e9", type, "Deep", null) with { HasStates = true };

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = focus }, Read(Form) with { Focus = focus },
            beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal(FocusOutsideUnseen, changes.Warning);
    }

    [Fact]
    public void Compare_TitlesThatDifferOnlyPastTheirCut_AreAChangedTitle()
    {
        var title = new string('t', Helmsman.Infrastructure.AppText.MaxLength - 1) + "…";
        var before = Read(Form) with { WindowTitle = title, TitleHash = 1 };
        var after = Read(Form) with { WindowTitle = title, TitleHash = 2 };

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);
        var same = DesktopStateChanges.Compare(before, before, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal(title, changes.TitleWas);
        Assert.False(same.Changed);
        Assert.Null(same.TitleWas);
    }

    [Fact]
    public void Compare_TheFocusInAnotherWindow_OnAnElementThatNeitherReadHolds_NothingDiffers_IsUnchanged()
    {
        var elsewhere = Focus("w2e1", "Edit", "Search", null) with { WindowHandle = 0x999 };

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = elsewhere }, Read(Form) with { Focus = elsewhere },
            beforeWindowGone: false);

        Assert.False(changes.Changed);
        Assert.Null(changes.Warning);
    }

    /// <summary>The warning when the focused element is in the window but in neither read.</summary>
    private const string FocusOutsideUnseen =
        "changed is null: nothing differs, but the focused element is not among the elements read (it may lie deeper than " +
        "the read goes), so a change to it cannot be seen.";

    [Fact]
    public void Compare_AReadCutAtTheDepthLimit_NothingDiffers_IsUnknownNotUnchanged()
    {
        var cut = Read(Form) with { Elements = Read(Form).Elements! with { DepthLimit = 10 } };

        var after = DesktopStateChanges.Compare(Read(Form), cut, beforeWindowGone: false);
        var before = DesktopStateChanges.Compare(cut, Read(Form), beforeWindowGone: false);

        Assert.Null(after.Changed);
        Assert.Equal("changed is null: nothing differs, but the read stops at 10 levels below the window, so a change to an element " +
                     "deeper than that cannot be seen.", after.Warning);
        Assert.Null(before.Changed);
        Assert.Equal(after.Warning, before.Warning);
    }

    [Fact]
    public void Compare_AReadCutAtTheDepthLimit_StillReportsWhatDiffers()
    {
        var cut = Read(Form) with { Elements = Read(Form).Elements! with { DepthLimit = 10 } };
        var renamed = Form.Replace("'Remember'", "'Remember me'", StringComparison.Ordinal);
        var after = Read(renamed) with { Elements = Read(renamed).Elements! with { DepthLimit = 10 } };

        var changes = DesktopStateChanges.Compare(cut, after, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Null(changes.Warning);
    }

    /// <summary>A comparison read of <see cref="Form"/> with one stamp per line, in which a walk found elements below its last level.</summary>
    private static DesktopState CutForm(params ElementStamp?[] stamps)
    {
        var read = Stamped(Form, stamps);
        return read with { Elements = read.Elements! with { DepthLimit = 10 } };
    }

    [Fact]
    public void Compare_AReadCutAtTheDepthLimit_TheElementActedOnReadAndTheSame_SaysSo_AndStaysUnknown()
    {
        // element_action toggled a checkbox that both reads hold with its state: that much was seen, the rest was not.
        // Only what a read compares is claimed: its caret, selection in text and scroll position are not read
        var cut = CutForm(new(), new(), new(), new(ToggleState: 1));

        var changes = DesktopStateChanges.Compare(cut, cut, beforeWindowGone: false, actedOn: "w1e4");
        var onlyAfter = DesktopStateChanges.Compare(Stamped(Form, new(), new(), new(), new(ToggleState: 1)), cut,
            beforeWindowGone: false, actedOn: "w1e4");

        Assert.Null(changes.Changed);
        Assert.Equal(
            "changed is null: nothing differs, and the element acted on was read and shows no change in what the read compares, " +
            "but the read stops at 10 levels below the window, so a change to an element deeper than that cannot be seen.",
            changes.Warning);
        Assert.Null(onlyAfter.Changed);
        Assert.Equal(changes.Warning, onlyAfter.Warning);
    }

    [Fact]
    public void Compare_AReadCutAtTheDepthLimit_TheElementActedOnMoved_ClaimsNothingAboutIt()
    {
        // Bounds that differ are counted as a move, not as a change: the element is not as it was, so nothing is said of it
        var moved = Form.Replace("@10,70 80x20", "@10,74 80x20", StringComparison.Ordinal);
        var before = CutForm(new(), new(), new(), new(ToggleState: 1));
        var after = Stamped(moved, new(), new(), new(), new(ToggleState: 1));

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false, actedOn: "w1e4");
        var another = DesktopStateChanges.Compare(before, after, beforeWindowGone: false, actedOn: "w1e3");

        Assert.Null(changes.Changed);
        Assert.Equal(1, changes.Moved);
        Assert.Equal(DepthUnseen, changes.Warning);
        Assert.Contains("the element acted on was read and shows no change in what the read compares", another.Warning,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_AReadCutAtTheDepthLimit_TheElementActedOnInNeitherRead_SaysThat_InOneWarning()
    {
        var cut = CutForm(new(), new(), new(), new());

        var changes = DesktopStateChanges.Compare(cut, cut, beforeWindowGone: false, actedOn: "w1e9");

        Assert.Null(changes.Changed);
        Assert.Equal(
            "changed is null: nothing differs, but the element acted on is not among the elements read (the read stops at 10 " +
            "levels below the window, and it may lie deeper), so a change to it cannot be seen.", changes.Warning);
    }

    [Fact]
    public void Compare_AReadCutAtTheDepthLimit_TheElementActedOnNotWhollyRead_ClaimsNothingAboutIt()
    {
        // A password field's value is never read; states one read did not hold are not compared; a pane whose text only the
        // Text pattern shows, with no text line inside it, is not read
        var password = CutForm(new(), new() { IsPassword = true }, new(), new());
        var statesUnread = CutForm(new(), new(StatesRead: false), new(), new());
        var textUnread = CutForm(new(), new() { TextUnread = true }, new(), new());

        foreach (var cut in new[] { password, statesUnread, textUnread })
        {
            var changes = DesktopStateChanges.Compare(cut, cut, beforeWindowGone: false, actedOn: "w1e2");

            Assert.Null(changes.Changed);
            Assert.Equal(DepthUnseen, changes.Warning);
        }
    }

    [Fact]
    public void Compare_AReadCutAtTheDepthLimit_TheElementActedOnChanged_IsAChange()
    {
        var before = CutForm(new(), new(), new(), new(ToggleState: 0));
        var after = CutForm(new(), new(), new(), new(ToggleState: 1));

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false, actedOn: "w1e4");

        Assert.True(changes.Changed);
        Assert.Null(changes.Warning);
        Assert.Equal("w1e4 CheckBox 'Remember' (now on)", changes.Updated);
    }

    /// <summary>The warning when a walk found elements below its last level, and nothing is said of an element acted on.</summary>
    private const string DepthUnseen =
        "changed is null: nothing differs, but the read stops at 10 levels below the window, so a change to an element " +
        "deeper than that cannot be seen.";

    [Fact]
    public void Compare_LongNamesThatDifferOnlyPastTheCut_UpdateTheLine()
    {
        // The line shows the first 100 characters of a name: a hash of the whole name tells a change past them
        var before = Stamped(Form, new(), new() { NameHash = 1 }, new(), new() { AutomationIdHash = 5 });
        var after = Stamped(Form, new(), new() { NameHash = 2 }, new(), new() { AutomationIdHash = 6 });
        var same = Stamped(Form, new(), new() { NameHash = 1 }, new(), new() { AutomationIdHash = 5 });

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);
        var unchanged = DesktopStateChanges.Compare(before, same, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w1e2 Edit 'Name' aid=name (name changed)\nw1e4 CheckBox 'Remember' (automation id changed)", changes.Updated);
        Assert.False(unchanged.Changed);
    }

    [Fact]
    public void Compare_BothReadsWithoutElementLines_IsUnknownNotUnchanged()
    {
        var empty = State(Form) with { Elements = new DesktopElements(null, 0, false, null, ElementSearchScope.Window) { Stamps = [] } };

        var changes = DesktopStateChanges.Compare(empty, empty, beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal("changed is null: nothing differs, but the window exposes no elements, so a change in it cannot be seen.",
            changes.Warning);
    }

    [Fact]
    public void Compare_AReadWithNoFocusAndNoFocusError_LeavesTheFocusUnknown()
    {
        var unread = Read(Form) with { Focus = null, Errors = null };

        var after = DesktopStateChanges.Compare(Read(Form), unread, beforeWindowGone: false);
        var before = DesktopStateChanges.Compare(unread, Read(Form), beforeWindowGone: false);

        Assert.Null(after.Changed);
        Assert.Equal(FocusUnseen, after.Warning);
        Assert.Null(before.Changed);
        Assert.Equal(FocusUnseen, before.Warning);
    }

    [Fact]
    public void Compare_AFocusWithoutRefNameOrAutomationId_IsNotTakenForTheSameElement_TheFocusIsUnknown()
    {
        var before = Focus("w1e2", "Edit", "", null) with { Ref = null };
        var after = Focus("w1e2", "Edit", "", null) with { Ref = null };

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = before }, Read(Form) with { Focus = after },
            beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Null(changes.Focus);
        Assert.Equal(FocusUnseen, changes.Warning);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Compare_AFocusWithAValueBefore_ThenNothingHasTheFocus_NothingDiffers_IsUnknownNotUnchanged(bool unread, bool outside)
    {
        // A value read before only, or one that could not be read, is no comparison, in this window or another
        var focus = (unread ? Focus("w1e2", "Edit", "Name", "name") with { ValueUnread = true }
            : Focus("w1e2", "Edit", "Name", "name") with { ValueStamp = 3 }) with { WindowHandle = outside ? 0x999 : Window };

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = focus }, WithoutFocus(Read(Form), "ElementNotFound"),
            beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Equal(StatesUnseen, changes.Warning);
    }

    [Fact]
    public void Compare_APopupWhoseTitleChanged_IsRetitled()
    {
        var copying = new ActivePopup(null, 0x2B0C, PopupKind.Dialog, "Copying - 10%", "#32770", 4242, "notepad", Window, null);
        var before = Read(Form) with { Popups = [copying] };
        var after = Read(Form) with { Popups = [copying with { Title = "Copying - 50%" }] };

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);
        var same = DesktopStateChanges.Compare(before, before, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("11020 Dialog 'Copying - 50%' (was 'Copying - 10%')", changes.PopupsRetitled);
        Assert.Null(changes.PopupsOpened);
        Assert.Null(changes.PopupsClosed);
        Assert.False(same.Changed);
        Assert.Null(same.PopupsRetitled);
    }

    [Fact]
    public void Compare_APopupWhoseTitleChangedOnlyPastItsCut_IsRetitled()
    {
        var title = new string('c', 199) + "…";
        var popup = new ActivePopup(null, 0x2B0C, PopupKind.Dialog, title, "#32770", 4242, "notepad", Window, null);

        var changes = DesktopStateChanges.Compare(Read(Form) with { Popups = [popup with { TitleHash = 1 }] },
            Read(Form) with { Popups = [popup with { TitleHash = 2 }] }, beforeWindowGone: false);

        // The line shows a title as an element line shows a name: both times cut the same way
        var shown = $"'{new string('c', 100)}…'";
        Assert.True(changes.Changed);
        Assert.Equal($"11020 Dialog {shown} (was {shown})", changes.PopupsRetitled);
    }

    [Fact]
    public void Compare_ALineWithoutARefWhoseStateChanged_IsUpdated()
    {
        // The runtime id could not be read: the line is matched by its text, and its stamp still compared
        const string text = "w1e1 Window 'Form' @0,0 800x600\n  CheckBox 'Remember me' @10,70 80x20";

        var changes = DesktopStateChanges.Compare(Stamped(text, new ElementStamp(), new ElementStamp(ToggleState: 0)),
            Stamped(text, new ElementStamp(), new ElementStamp(ToggleState: 1)), beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("CheckBox 'Remember me' (now on)", changes.Updated);
    }

    [Fact]
    public void Compare_LinesWithoutARefThatLookTheSame_WithStatesThatDiffer_CannotBePaired_IsUnknown()
    {
        const string text = "w1e1 Window 'Form' @0,0 800x600\n  CheckBox 'On' @10,70 80x20\n  CheckBox 'On' @10,90 80x20";

        var changes = DesktopStateChanges.Compare(
            Stamped(text, new ElementStamp(), new ElementStamp(ToggleState: 0), new ElementStamp(ToggleState: 1)),
            Stamped(text, new ElementStamp(), new ElementStamp(ToggleState: 1), new ElementStamp(ToggleState: 1)),
            beforeWindowGone: false);
        var alike = DesktopStateChanges.Compare(
            Stamped(text, new ElementStamp(), new ElementStamp(ToggleState: 1), new ElementStamp(ToggleState: 1)),
            Stamped(text, new ElementStamp(), new ElementStamp(ToggleState: 1), new ElementStamp(ToggleState: 1)),
            beforeWindowGone: false);

        Assert.Null(changes.Changed);
        Assert.Null(changes.Updated);
        Assert.Equal("changed is null: nothing differs, but two or more elements without a ref look the same and their states " +
                     "differ, so which of them changed cannot be told.", changes.Warning);
        Assert.False(alike.Changed);
    }

    [Fact]
    public void Compare_TheFocusedElementWhoseNameChanged_IsAChangedFocus()
    {
        var was = Focus("w2e9", "Pane", "Page 1", null);

        var changes = DesktopStateChanges.Compare(Read(Form) with { Focus = was },
            Read(Form) with { Focus = was with { Name = "Page 2" } }, beforeWindowGone: false);

        Assert.True(changes.Changed);
        Assert.Equal("w2e9 Pane 'Page 2'", changes.Focus);
    }

    [Fact]
    public void Compare_APopupListThatWasCut_NothingDiffers_IsUnknown_AndAPopupPastTheCutIsNotOpenedOrClosed()
    {
        var shown = new ActivePopup(null, 0x2B0C, PopupKind.Menu, "Context", "#32768", 4242, "notepad", Window, null);
        var other = shown with { Handle = 0x2B0D };
        var cut = Read(Form) with { Popups = [shown], PopupsCut = true };
        var whole = Read(Form) with { Popups = [shown, other] };

        var thenCut = DesktopStateChanges.Compare(whole, cut, beforeWindowGone: false);
        var cutFirst = DesktopStateChanges.Compare(cut, whole, beforeWindowGone: false);

        foreach (var changes in new[] { thenCut, cutFirst })
        {
            Assert.Null(changes.Changed);
            Assert.Null(changes.PopupsOpened);
            Assert.Null(changes.PopupsClosed);
            Assert.Equal("changed is null: nothing differs, but more popups are open than the read lists, so a change to the " +
                         "others cannot be seen.", changes.Warning);
        }
    }

    [Fact]
    public void Compare_APopupsReadThatFailed_NothingDiffers_IsUnknownNotNoPopups()
    {
        var popup = new ActivePopup(null, 0x2B0C, PopupKind.Menu, "Context", "#32768", 4242, "notepad", Window, null);
        var failed = Read(Form) with
        {
            Popups = null,
            Errors =
            [
                new DesktopStateError("focus", "ElementNotFound", "No element has keyboard focus."),
                new DesktopStateError("popups", "OperationTimedOut", "Not read within the call's deadline.")
            ]
        };

        var sameFailure = DesktopStateChanges.Compare(failed, failed, beforeWindowGone: false);
        var thenFailed = DesktopStateChanges.Compare(Read(Form) with { Popups = [popup] }, failed, beforeWindowGone: false);
        var failedFirst = DesktopStateChanges.Compare(failed, Read(Form) with { Popups = [popup] }, beforeWindowGone: false);

        foreach (var changes in new[] { sameFailure, thenFailed, failedFirst })
        {
            Assert.Null(changes.Changed);
            Assert.Null(changes.PopupsOpened);
            Assert.Null(changes.PopupsClosed);
            Assert.Equal("changed is null: nothing differs, but the popups could not be read, so a popup opened or closed " +
                         "cannot be seen.", changes.Warning);
        }
    }

    private static DesktopFocus Focus(string elementRef, string type, string name, string? automationId, bool password = false) =>
        new(elementRef, type, name, automationId, null, Window, "notepad", password ? true : null);

    /// <summary>A comparison read in which every element line has a stamp with nothing in it but that its states were read.</summary>
    internal static DesktopState Read(string text) =>
        Stamped(text, text.Split('\n').Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#'))
            .Select(_ => (ElementStamp?)new ElementStamp()).ToArray());

    /// <summary>A comparison read: <paramref name="text"/> with one stamp per element line.</summary>
    private static DesktopState Stamped(string text, params ElementStamp?[] stamps)
    {
        var state = State(text);
        return state with { Elements = state.Elements! with { Stamps = stamps } };
    }

    /// <summary>A read of <paramref name="text"/> in which nothing has the focus: its focus read found no focused element.</summary>
    internal static DesktopState State(string text) =>
        new(true, Window, Notepad.Title, Notepad, SessionLockState.Unlocked, null, null, new DesktopInputState(false), null, null,
            null, new DesktopElements(text, text.Split('\n').Length, false, null, ElementSearchScope.Window), null,
            [new DesktopStateError("focus", "ElementNotFound", "No element has keyboard focus.")], 9);
}
