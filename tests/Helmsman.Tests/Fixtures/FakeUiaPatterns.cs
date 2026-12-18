namespace Helmsman.Tests.Fixtures;

/// <summary>
/// Pattern objects for <see cref="FakeUiaNode.WithPattern{TPattern}"/>: their state is what the test sets, and their
/// actions only count calls. Nothing acts on a real element.
/// </summary>
public sealed class FakeTogglePattern(UiaToggleState state) : IUiaTogglePattern
{
    public UiaToggleState ToggleState { get; set; } = state;

    public int Toggles { get; private set; }

    public void Toggle() => Toggles++;
}

/// <summary>
/// An ExpandCollapse pattern whose state is what the test sets; Expand and Collapse set it. Every read of the state throws
/// <see cref="ReadFailure"/> while that is set (a provider that fails the call).
/// </summary>
public sealed class FakeExpandCollapsePattern(UiaExpandCollapseState state) : IUiaExpandCollapsePattern
{
    private UiaExpandCollapseState _state = state;

    public UiaExpandCollapseState ExpandCollapseState
    {
        get => ReadFailure != null ? throw ReadFailure : _state;
        set => _state = value;
    }

    public Exception? ReadFailure { get; set; }

    public void Expand() => ExpandCollapseState = UiaExpandCollapseState.Expanded;

    public void Collapse() => ExpandCollapseState = UiaExpandCollapseState.Collapsed;
}

/// <inheritdoc cref="FakeTogglePattern"/>
public sealed class FakeSelectionItemPattern(bool isSelected) : IUiaSelectionItemPattern
{
    public bool IsSelected { get; set; } = isSelected;

    public void Select() => IsSelected = true;

    public void AddToSelection() => IsSelected = true;

    public void RemoveFromSelection() => IsSelected = false;
}

/// <summary>
/// A Text pattern over a document string (roadmap M3.9). A page is cut from the document by character, as a provider whose
/// character unit is one UTF-16 code unit does; <see cref="LineBreakIsOneCharacter"/> makes "\r\n" one character, as some
/// providers count it, and <see cref="CharacterLength"/> makes every character longer. Like a provider's range, and unlike
/// the engines' adapters, a page holds the whole text of the characters it spans, however long. <see cref="Selection"/> is the
/// selected text (roadmap M3.F15). Every call is counted; <see cref="Failure"/> makes every call throw.
/// </summary>
public sealed class FakeTextPattern(string document) : IUiaTextPattern
{
    public string Document { get; set; } = document;

    /// <summary>Count "\r\n" as one character, as some providers do.</summary>
    public bool LineBreakIsOneCharacter { get; init; }

    /// <summary>How many UTF-16 characters each of the provider's characters holds (1: one each).</summary>
    public int CharacterLength { get; init; } = 1;

    /// <summary>
    /// Read pages as the engines do, through <see cref="UiaTextPageReader"/> over a range of Chromium's
    /// (<see cref="FakeTextRange.RereadsLineBreakBeforeStart"/>): a range that starts just after a line break reads it again.
    /// </summary>
    public bool ChromiumRanges { get; init; }

    /// <summary>The maxLength of every page asked for, in order.</summary>
    public List<int> PageLengths { get; } = [];

    /// <summary>Thrown by every call when set.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Runs before every page is returned.</summary>
    public Action? OnGetTextPage { get; set; }

    /// <summary>The selected text, ranges joined by newlines as the engines join them (empty: nothing selected).</summary>
    public string Selection { get; set; } = string.Empty;

    /// <summary>Thrown by <see cref="GetSelectedText"/> when set.</summary>
    public Exception? SelectionFailure { get; set; }

    /// <summary>How many times the selection was read.</summary>
    public int SelectionReads { get; private set; }

    /// <summary>How many times any method was called.</summary>
    public int Calls { get; private set; }

    public string GetText(int maxLength)
    {
        Calls++;
        ThrowIfFailing();
        return maxLength >= 0 && Document.Length > maxLength ? Document[..maxLength] : Document;
    }

    public string GetSelectedText(int maxLength)
    {
        Calls++;
        SelectionReads++;
        ThrowIfFailing();
        if (SelectionFailure != null)
        {
            throw SelectionFailure;
        }

        return maxLength >= 0 && Selection.Length > maxLength ? Selection[..maxLength] : Selection;
    }

    public UiaTextPage GetTextPage(int offset, int maxLength)
    {
        Calls++;
        ThrowIfFailing();
        OnGetTextPage?.Invoke();
        PageLengths.Add(maxLength);
        var units = Units();
        if (ChromiumRanges)
        {
            return new FakeTextRange(units) { RereadsLineBreakBeforeStart = true }.Read(offset, maxLength);
        }

        var start = Math.Min(offset, units.Count);
        var length = Math.Min(maxLength, units.Count - start);
        return new UiaTextPage(string.Concat(units.Skip(start).Take(length)), start, length, start + length < units.Count);
    }

    /// <summary>The document split into the provider's characters.</summary>
    private List<string> Units()
    {
        var units = new List<string>(Document.Length);
        for (var i = 0; i < Document.Length; i++)
        {
            if (LineBreakIsOneCharacter && Document[i] == '\r' && i + 1 < Document.Length && Document[i + 1] == '\n')
            {
                units.Add("\r\n");
                i++;
            }
            else if (CharacterLength > 1)
            {
                units.Add(Document.Substring(i, Math.Min(CharacterLength, Document.Length - i)));
                i += CharacterLength - 1;
            }
            else
            {
                units.Add(Document[i].ToString());
            }
        }

        return units;
    }

    private void ThrowIfFailing()
    {
        if (Failure != null)
        {
            throw Failure;
        }
    }
}

/// <summary>A Grid pattern over a rectangle of cells (roadmap M3.9): a cell is the node the test put there, or null.</summary>
public sealed class FakeGridPattern(IReadOnlyList<IReadOnlyList<FakeUiaNode?>> cells, int? columnCount = null) : IUiaGridPattern
{
    private readonly List<(int Row, int Column)> _items = [];

    public int RowCount => cells.Count;

    public int ColumnCount => columnCount ?? (cells.Count == 0 ? 0 : cells.Max(row => row.Count));

    /// <summary>Every GetItem call, in order.</summary>
    public IReadOnlyList<(int Row, int Column)> Items => _items;

    /// <summary>The exception GetItem throws for a row and column, or null to answer (as a grid that disappeared).</summary>
    public Func<int, int, Exception?>? ItemFailure { get; set; }

    public IUiaNode? GetItem(int row, int column)
    {
        _items.Add((row, column));
        if (ItemFailure?.Invoke(row, column) is { } failure)
        {
            throw failure;
        }

        if (row < 0 || row >= cells.Count || column < 0 || column >= ColumnCount)
        {
            throw new ArgumentOutOfRangeException(nameof(row), "No such cell.");
        }

        return column < cells[row].Count ? cells[row][column] : null;
    }
}

/// <summary>A GridItem pattern: where a cell sits in its grid (read_table, roadmap M3.9). Every read is counted.</summary>
public sealed class FakeGridItemPattern(int row, int column, int rowSpan = 1, int columnSpan = 1) : IUiaGridItemPattern
{
    /// <summary>How many of the four properties were read.</summary>
    public int Reads { get; private set; }

    public int Row => Read(row);

    public int Column => Read(column);

    public int RowSpan => Read(rowSpan);

    public int ColumnSpan => Read(columnSpan);

    private int Read(int value)
    {
        Reads++;
        return value;
    }
}

/// <summary>A Table pattern with column headers (roadmap M3.9), and row headers when the test sets them (roadmap M3.F15).</summary>
public sealed class FakeTablePattern(params FakeUiaNode[] columnHeaders) : IUiaTablePattern
{
    public UiaRowOrColumnMajor RowOrColumnMajor => UiaRowOrColumnMajor.RowMajor;

    /// <summary>Thrown by <see cref="GetColumnHeaders"/> when set.</summary>
    public Exception? HeadersException { get; set; }

    /// <summary>What <see cref="GetRowHeaders"/> returns: none unless the test sets them.</summary>
    public IReadOnlyList<FakeUiaNode> RowHeaders { get; init; } = [];

    /// <summary>How many times the row headers were asked for.</summary>
    public int RowHeaderCalls { get; private set; }

    public IReadOnlyList<IUiaNode> GetColumnHeaders() =>
        HeadersException != null ? throw HeadersException : columnHeaders;

    public IReadOnlyList<IUiaNode> GetRowHeaders()
    {
        RowHeaderCalls++;
        return RowHeaders;
    }
}
