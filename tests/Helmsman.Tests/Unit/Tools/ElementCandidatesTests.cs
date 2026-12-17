using Helmsman.Tools;

namespace Helmsman.Tests.Unit.Tools;

/// <summary>
/// ElementNotFound's candidates: interactable, enabled, on-screen elements only, the same name or one holding the other
/// first, then the closest; the control type asked for before another; at most 8; names only.
/// </summary>
public class ElementCandidatesTests
{
    private static FoundElement Element(string elementRef, string? name, string type = "Button", bool enabled = true,
        bool offscreen = false, string pattern = "Invoke", string? automationId = null) =>
        new(elementRef, name, type, automationId, null, null, null, enabled, offscreen, pattern.Length == 0 ? [] : [pattern]);

    [Fact]
    public void Rank_LeavesOutDisabledOffscreenAndNonInteractableElements()
    {
        var lines = ElementCandidates.Rank(
            [Element("w1e1", "Save", enabled: false), Element("w1e2", "Save", offscreen: true), Element("w1e3", "Save", pattern: ""),
             Element("w1e4", "Save")], "Save", null);

        lines.Should().Equal("w1e4 Button 'Save'");
    }

    [Fact]
    public void Rank_PutsEqualThenContainingThenClosest()
    {
        var lines = ElementCandidates.Rank(
            [Element("w1e1", "Sace"), Element("w1e2", "Save all"), Element("w1e3", "SAVE"), Element("w1e4", "Delete everything")],
            "save", null);

        lines.Should().Equal("w1e3 Button 'SAVE'", "w1e2 Button 'Save all'", "w1e1 Button 'Sace'");
    }

    [Fact]
    public void Rank_DoesNotPutAVeryShortNameThatTheNameHolds_First()
    {
        var lines = ElementCandidates.Rank([Element("w1e1", "B"), Element("w1e2", "Bolder"), Element("w1e3", "Bol")], "Bold", null);

        lines.Should().Equal("w1e3 Button 'Bol'", "w1e2 Button 'Bolder'");
    }

    [Theory]
    [InlineData("Save", @"\bSave")]
    [InlineData("Save as draft", @"\b(?:Save|draft)")]
    [InlineData("OK", "OK")]
    [InlineData("C++ (x)", @"\bC\+\+")]
    [InlineData("  ", null)]
    public void WordsPattern_LooksForTheNamesWordsOfThreeCharactersOrMore(string name, string? pattern)
    {
        ElementCandidates.WordsPattern(name).Should().Be(pattern);
    }

    [Fact]
    public void Rank_ListsAnElementReadTwiceOnce()
    {
        ElementCandidates.Rank([Element("w1e1", "Save"), Element("w1e1", "Save")], "Save", null).Should().Equal("w1e1 Button 'Save'");
    }

    [Fact]
    public void Rank_PrefersTheControlTypeAskedFor_WithinATier()
    {
        var lines = ElementCandidates.Rank([Element("w1e1", "Save", "MenuItem"), Element("w1e2", "Save")], "Save", ["Button"]);

        lines.Should().Equal("w1e2 Button 'Save'", "w1e1 MenuItem 'Save'");
    }

    [Fact]
    public void Rank_CapsTheList_AndNamesAnUnnamedElementByItsAutomationId()
    {
        var many = Enumerable.Range(1, 20).Select(i => Element($"w1e{i}", $"Item {i}")).ToList();

        ElementCandidates.Rank(many, "Item", null).Should().HaveCount(ElementCandidates.MaxCandidates);
        ElementCandidates.Rank([Element("w1e1", null, automationId: "saveBtn")], "saveBtn", null).Should().Equal("w1e1 Button aid=saveBtn");
    }

    [Fact]
    public void Rank_WithoutAName_ListsTheElementsOfTheTypeAskedFor()
    {
        var lines = ElementCandidates.Rank([Element("w1e1", "A", "Edit", pattern: "Value"), Element("w1e2", "B")], null, ["Edit"]);

        lines.Should().Equal("w1e1 Edit 'A'");
    }

    [Fact]
    public void Similarity_SharedWordsOrFewEdits_AreNear()
    {
        ElementCandidates.Similarity("Save file", "file save").Should().Be(1);
        ElementCandidates.Similarity("Colour", "Color").Should().BeGreaterThan(0.8);
        ElementCandidates.Similarity("", "x").Should().Be(0);
    }
}
