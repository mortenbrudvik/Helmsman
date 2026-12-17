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
        var changes = DesktopStateChanges.Compare(State(Form), State(Form), beforeWindowGone: false);

        Assert.False(changes.Changed);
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

        var changes = DesktopStateChanges.Compare(State(Form), State(after), beforeWindowGone: false);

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
            "w1e3 Button 'Save' aid=save @10,40 80x24 (was disabled)\n" +
            "w1e4 CheckBox 'Remember me' @10,70 80x20 (was 'Remember')",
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
    public void Compare_PasswordField_ValueNeverCompared()
    {
        var before = State(Form) with { Focus = Focus("w1e2", "Edit", "Pin", null, password: true) with { ValueStamp = 1 } };
        var after = State(Form) with { Focus = Focus("w1e2", "Edit", "Pin", null, password: true) with { ValueStamp = 2 } };

        var changes = DesktopStateChanges.Compare(before, after, beforeWindowGone: false);

        Assert.False(changes.Changed);
        Assert.Null(changes.FocusValueChanged);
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

    private static DesktopFocus Focus(string elementRef, string type, string name, string? automationId, bool password = false) =>
        new(elementRef, type, name, automationId, null, Window, "notepad", password ? true : null);

    internal static DesktopState State(string text) =>
        new(true, Window, Notepad.Title, Notepad, SessionLockState.Unlocked, null, null, new DesktopInputState(false), null, null,
            null, new DesktopElements(text, text.Split('\n').Length, false, null, ElementSearchScope.Window), null, null, 9);
}
