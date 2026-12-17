using Helmsman.Infrastructure;

namespace Helmsman.Tests.Unit.Infrastructure;

/// <summary>
/// How HELMSMAN_TOOLSETS, HELMSMAN_EXCLUDE_TOOLS and HELMSMAN_READ_ONLY choose the tools a server serves (roadmap M2.14), over a
/// fixture catalog with an always-on toolset, a toolset that is on by default and an opt-in one. Pure: the variables
/// come from a lookup function.
/// </summary>
public class ToolsetSelectionTests
{
    private static readonly ToolsetCatalog Catalog = new(
        "core",
        [
            new Toolset("core", OnByDefault: true, "The server's own state", ["info_tool"]),
            new Toolset("basic", OnByDefault: true, "Looking and acting", ["look_tool", "act_tool"]),
            new Toolset("extra", OnByDefault: false, "An opt-in group", ["extra_tool"]),
        ]);

    /// <summary>The same toolsets, with info_tool as the tool that is always served.</summary>
    private static readonly ToolsetCatalog WithInfoTool = new("core", Catalog.Toolsets, alwaysServedTool: "info_tool");

    /// <summary>
    /// The same toolsets after three tools moved out of basic into toolsets that are off by default, as roadmap M6.1 moved
    /// tools into windows-batch and deprecated: batch_act without a replacement, old_look and old_act replaced.
    /// </summary>
    private static readonly ToolsetCatalog WithMoves = new(
        "core",
        [
            .. Catalog.Toolsets,
            new Toolset("batch", OnByDefault: false, "Several at once", ["batch_act"]),
            new Toolset("old", OnByDefault: false, "Replaced tools", ["old_look", "old_act"]),
        ],
        moved:
        [
            new MovedTool("batch_act", "basic"),
            new MovedTool("old_look", "basic", "look_tool"),
            new MovedTool("old_act", "basic", "act_tool with mode 'x'"),
        ]);

    /// <summary>
    /// The same toolsets with a preset, slim, that names one tool of basic, as the server's lean preset names single tools.
    /// </summary>
    private static readonly ToolsetCatalog WithPreset = new(
        "core", Catalog.Toolsets, presets: [new ToolPreset("slim", "Looking only", ["look_tool"])]);

    /// <summary>
    /// Two toolsets on by default beside core, so a preset can leave one out and the user can remove the other, and two
    /// presets: slim names the served tool to use instead of the one it leaves out, lite names none.
    /// </summary>
    private static readonly ToolsetCatalog WithTwoPresets = new(
        "core",
        [
            .. Catalog.Toolsets,
            new Toolset("view", OnByDefault: true, "Viewing", ["view_tool"]),
        ],
        presets:
        [
            new ToolPreset("slim", "Looking only", ["look_tool"], "Use look_tool for what act_tool would show."),
            new ToolPreset("lite", "Viewing only", ["view_tool"]),
        ]);

    private static ToolsetSelection Select(
        string? toolsets = null, string? exclude = null, string? readOnly = null, ToolsetCatalog? catalog = null) =>
        ToolsetSelection.FromEnvironment(
            name => name switch
            {
                ToolsetSelection.ToolsetsVariable => toolsets,
                ToolsetSelection.ExcludeToolsVariable => exclude,
                ToolsetSelection.ReadOnlyVariable => readOnly,
                _ => null
            },
            catalog ?? Catalog);

    [Fact]
    public void NothingSet_ServesTheDefaultToolsets()
    {
        var selection = Select();

        selection.Enabled.Should().Equal("core", "basic");
        selection.Disabled.Should().Equal("extra");
        selection.Source.Should().Be("default");
        selection.ReadOnly.Should().BeFalse();
        selection.ExcludedTools.Should().BeEmpty();
        selection.Warnings.Should().BeEmpty();
        Served(selection).Should().Equal("info_tool", "look_tool", "act_tool");
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("EXTRA")]
    [InlineData(" extra ")]
    public void AToolsetName_ServesThatToolsetAndTheAlwaysOnOne(string value)
    {
        var selection = Select(value);

        selection.Enabled.Should().Equal("core", "extra");
        selection.Source.Should().Be(ToolsetSelection.ToolsetsVariable);
        Served(selection).Should().Equal("info_tool", "extra_tool");
    }

    [Theory]
    [InlineData("all")]
    [InlineData("default,extra")]
    [InlineData("default; extra")]
    [InlineData("basic extra")]
    public void TheKeywordsAndLists_Combine(string value)
    {
        Select(value).Enabled.Should().Equal("core", "basic", "extra");
    }

    [Theory]
    [InlineData("+extra", new[] { "core", "basic", "extra" })]
    [InlineData("basic,+extra", new[] { "core", "basic", "extra" })]
    [InlineData("extra,+basic,-extra", new[] { "core", "basic" })]
    public void APlus_AddsAToolset_ToTheDefaultWhenNoToolsetIsNamedPlainly(string value, string[] expected)
    {
        Select(value).Enabled.Should().Equal(expected);
    }

    [Theory]
    [InlineData("-basic")]
    [InlineData("default,-basic")]
    [InlineData("all,-basic,-extra")]
    public void AMinus_RemovesAToolset_FromTheDefaultWhenNothingElseIsNamed(string value)
    {
        Select(value).Enabled.Should().Equal("core");
    }

    [Fact]
    public void TheAlwaysOnToolset_CannotBeRemoved()
    {
        var selection = Select("-core");

        selection.Enabled.Should().Contain("core");
        selection.Warnings.Should().ContainSingle().Which.Should().Contain("core").And.Contain("always");
    }

    [Fact]
    public void AnUnknownName_IsIgnoredWithAWarning()
    {
        var selection = Select("basic,widnows");

        selection.Enabled.Should().Equal("core", "basic");
        selection.Warnings.Should().ContainSingle().Which.Should()
            .Contain(ToolsetSelection.ToolsetsVariable).And.Contain("'widnows'").And.Contain("basic, core, extra");
    }

    [Theory]
    [InlineData("widnows")]
    [InlineData("widnows,+xtra")]
    [InlineData("widnows,+extra")]
    public void AnUnknownPlainName_WithNoValidOne_ServesOnlyTheAlwaysOnToolset(string value)
    {
        // The user set the variable to restrict the server to the toolsets named: a typo must not give the agent the
        // whole default (fail closed). The always-on toolset stays, so the agent can still read the warning in
        // get_server_info.
        var selection = Select(value);

        selection.Enabled.Should().Equal("core");
        selection.Source.Should().Be(ToolsetSelection.ToolsetsVariable);
        Served(selection).Should().Equal("info_tool");
        selection.Warnings.Should().Contain(w => w.Contains("'widnows'") && w.Contains("only the 'core' toolset"));
    }

    [Theory]
    [InlineData("-bsic")]
    [InlineData("default,-bsic")]
    [InlineData("all,-extra,-bsic")]
    [InlineData("basic,-bsic")]
    public void AnUnknownRemoval_ServesOnlyTheAlwaysOnToolset(string value)
    {
        // Ignoring '-bsic' would serve the toolset the user may have meant to remove
        var selection = Select(value);

        selection.Enabled.Should().Equal("core");
        selection.Warnings.Should().Contain(w => w.Contains("'-bsic'") && w.Contains("only the 'core' toolset"));
    }

    [Theory]
    [InlineData("+xtra", new[] { "core", "basic" })]
    [InlineData("basic,+xtra", new[] { "core", "basic" })]
    [InlineData("-basic,+xtra", new[] { "core" })]
    public void AnUnknownAddition_IsIgnored_BecauseIgnoringItServesLess(string value, string[] expected)
    {
        var selection = Select(value);

        selection.Enabled.Should().Equal(expected);
        selection.Warnings.Should().Contain(w => w.Contains("'+xtra'")).And.NotContain(w => w.Contains("to be safe"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankValue_IsNotSet(string value)
    {
        Select(value).Source.Should().Be("default");
    }

    [Fact]
    public void ExcludedTools_AreNotServed()
    {
        var selection = Select(exclude: "act_tool, INFO_TOOL");

        selection.ExcludedTools.Should().Equal("act_tool", "info_tool");
        Served(selection).Should().Equal("look_tool");
    }

    [Theory]
    [InlineData("act_tool,kill_everything")]
    [InlineData("act_tol")]
    public void AnExcludedNameThatIsNoToolOrToolset_FailsClosed_ToTheAlwaysOnToolset(string exclude)
    {
        // Review MCP-S-2: the user meant to remove something; a typo must not leave it served
        var selection = Select(exclude: exclude);

        selection.Enabled.Should().Equal("core");
        selection.Source.Should().Be(ToolsetSelection.ExcludeToolsVariable);
        Served(selection).Should().Equal("info_tool");
        selection.Warnings.Should().Contain(w => w.Contains(ToolsetSelection.ExcludeToolsVariable) && w.Contains("is not a tool or toolset"));
        selection.Warnings.Should().Contain(w => w.Contains("only the 'core' toolset is on"));
    }

    [Fact]
    public void AnExcludedToolsetName_ExcludesEveryToolOfIt()
    {
        var selection = Select(exclude: "BASIC");

        selection.Enabled.Should().Equal("core", "basic");
        selection.ExcludedTools.Should().Equal("look_tool", "act_tool");
        selection.Warnings.Should().BeEmpty();
        Served(selection).Should().Equal("info_tool");
    }

    [Fact]
    public void ExcludingTheAlwaysOnToolset_KeepsTheAlwaysServedTool()
    {
        var selection = Select(exclude: "core", catalog: WithInfoTool);

        selection.ExcludedTools.Should().BeEmpty();
        selection.Serves("info_tool", readOnlyHint: true).Should().BeTrue();
        selection.Warnings.Should().ContainSingle().Which.Should().Contain("always served");
    }

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("TRUE")]
    [InlineData("yes")]
    [InlineData("on")]
    public void ReadOnly_ServesOnlyToolsAnnotatedReadOnly(string value)
    {
        var selection = Select(readOnly: value);

        selection.ReadOnly.Should().BeTrue();
        selection.Warnings.Should().BeEmpty();
        selection.Serves("look_tool", readOnlyHint: true).Should().BeTrue();
        selection.Serves("act_tool", readOnlyHint: false).Should().BeFalse();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("false")]
    [InlineData("no")]
    [InlineData("off")]
    [InlineData("")]
    public void ReadOnly_Off(string value)
    {
        var selection = Select(readOnly: value);

        selection.ReadOnly.Should().BeFalse();
        selection.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void ReadOnly_AnUnrecognizedValue_TurnsItOnWithAWarning()
    {
        // The user asked for something; the safe reading is read-only
        var selection = Select(readOnly: "observer");

        selection.ReadOnly.Should().BeTrue();
        selection.Warnings.Should().ContainSingle().Which.Should().Contain(ToolsetSelection.ReadOnlyVariable).And.Contain("'observer'");
    }

    [Fact]
    public void AToolInNoToolset_IsServedUnlessExcludedOrReadOnly()
    {
        // The production catalog names every tool (ToolsetContractTests.EveryServedTool_IsInOneToolset_AndTheToolsetsNameOnlyServedTools);
        // a tool outside it is not the toolsets' to hide
        Select().Serves("unlisted_tool", readOnlyHint: false).Should().BeTrue();
        Select(readOnly: "1").Serves("unlisted_tool", readOnlyHint: false).Should().BeFalse();
    }

    [Fact]
    public void TheAlwaysServedTool_CannotBeExcluded()
    {
        // It is the tool that tells the agent which tools are off, and why
        var selection = Select(exclude: "info_tool,act_tool", catalog: WithInfoTool);

        selection.ExcludedTools.Should().Equal("act_tool");
        selection.Serves("info_tool", readOnlyHint: true).Should().BeTrue();
        selection.Warnings.Should().ContainSingle().Which.Should()
            .Contain(ToolsetSelection.ExcludeToolsVariable).And.Contain("'info_tool'").And.Contain("always served");
    }

    [Fact]
    public void TheCatalog_NeedsItsAlwaysServedToolInTheAlwaysOnToolset()
    {
        var act = () => new ToolsetCatalog("core", Catalog.Toolsets, alwaysServedTool: "look_tool");

        act.Should().Throw<ArgumentException>().WithMessage("*'look_tool'*");
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("all", null, null)]
    [InlineData("default,-extra", null, null)]
    [InlineData(null, "extra_tool", null)]
    public void TheInstructionsNote_IsNull_WhenNothingTheDefaultServesIsOff(string? toolsets, string? exclude, string? readOnly)
    {
        // An opt-in toolset that is off is not something the user turned off, and the instructions do not name its tools;
        // nor is a tool the toolsets in force would not serve anyway turned off by excluding it (roadmap M6.1)
        Select(toolsets, exclude, readOnly).InstructionsNote.Should().BeNull();
    }

    [Fact]
    public void TheInstructionsNote_SaysWhatTheUserTurnedOff()
    {
        var note = Select("-basic", "info_tool", "1").InstructionsNote;

        note.Should().NotBeNull();
        note.Should().Contain("basic").And.Contain("read-only").And.Contain("info_tool")
            .And.Contain("missing from your tool list").And.Contain("tell the user");
        note.Should().NotContain("extra", "the opt-in toolset was never on");
        note.Should().NotContain("\n", "it is one line of the instructions");
    }

    [Fact]
    public void All_ServesEveryToolset_AndNothingElseIsSet()
    {
        var selection = ToolsetSelection.All(Catalog);

        selection.Enabled.Should().Equal("core", "basic", "extra");
        selection.Disabled.Should().BeEmpty();
        selection.ReadOnly.Should().BeFalse();
        selection.Source.Should().Be(ToolsetSelection.AllKeyword);
    }

    [Fact]
    public void TheCatalog_RefusesAToolInTwoToolsets()
    {
        var act = () => new ToolsetCatalog("a", [new Toolset("a", true, "A", ["x"]), new Toolset("b", true, "B", ["x"])]);

        act.Should().Throw<ArgumentException>().WithMessage("*'x'*");
    }

    [Fact]
    public void TheCatalog_NeedsItsAlwaysOnToolsetOnByDefault()
    {
        var act = () => new ToolsetCatalog("a", [new Toolset("a", OnByDefault: false, "A", ["x"])]);

        act.Should().Throw<ArgumentException>();
    }

    #region Tools that moved out of a toolset (roadmap M6.1)

    [Fact]
    public void AMovedTool_IsOffByDefault_AndTheMovedNotesSayWhereItWent()
    {
        var selection = Select(catalog: WithMoves);

        Served(selection, WithMoves).Should().Equal("info_tool", "look_tool", "act_tool");
        selection.Warnings.Should().BeEmpty();
        selection.InstructionsNote.Should().BeNull("an opt-in toolset that is off is not something the user turned off");
        selection.Moved.Should().Equal(
            "In the batch toolset, which is off (HELMSMAN_TOOLSETS=+batch serves it): batch_act.",
            "In the old toolset, which is off (HELMSMAN_TOOLSETS=+old serves it): old_look (use look_tool), old_act (use act_tool with mode 'x').");
    }

    [Theory]
    [InlineData("+old")]
    [InlineData("all")]
    [InlineData("basic,old")]
    [InlineData("default,+old,+batch")]
    public void AMovedTool_IsServed_WithItsToolsetAndTheToolsetItCameFrom(string value)
    {
        var selection = Select(value, catalog: WithMoves);

        selection.Serves("old_look", readOnlyHint: true).Should().BeTrue();
        selection.Serves("old_act", readOnlyHint: false).Should().BeTrue();
        (selection.Moved ?? []).Should().NotContain(note => note.Contains("old_"));
    }

    [Theory]
    [InlineData("old,batch")]
    [InlineData("core,old,batch")]
    [InlineData("all,-basic")]
    [InlineData("-basic,+old,+batch")]
    public void AMovedTool_IsNotServed_WithoutTheToolsetItCameFrom_SoItsToolsetNeverWidensAConfiguration(string value)
    {
        // A list without basic did not serve old_act before it moved, so turning old on must not serve it now: a user who
        // removed the input toolset never gets the deprecated click back through 'all' or '+deprecated'
        var selection = Select(value, catalog: WithMoves);

        selection.Serves("old_look", readOnlyHint: true).Should().BeFalse();
        selection.Serves("old_act", readOnlyHint: false).Should().BeFalse();
        selection.Serves("batch_act", readOnlyHint: false).Should().BeFalse();
        selection.Moved.Should().BeNull("the toolset they came from is off, so nothing moved out of the user's reach");
        selection.Warnings.Should().Contain(w => w.Contains(ToolsetSelection.ToolsetsVariable) && w.Contains("old_look") &&
                                                 w.Contains("old_act") && w.Contains("'basic'") && w.Contains("'old'"));
    }

    [Fact]
    public void ServingAReplacedTool_Warns_AndNamesItsReplacement()
    {
        Select("+old", catalog: WithMoves).Warnings.Should().ContainSingle().Which.Should()
            .Contain("old_look (use look_tool)").And.Contain("old_act (use act_tool with mode 'x')").And.Contain("removed");
        Select("+batch", catalog: WithMoves).Warnings.Should().BeEmpty("batch_act moved, but nothing replaces it");
    }

    [Theory]
    [InlineData("old_look")]
    [InlineData("OLD_LOOK,batch_act")]
    [InlineData("old")]
    public void ExcludingAMovedToolThatIsNotServed_IsNoError_AndTurnsNothingElseOff(string exclude)
    {
        // A HELMSMAN_EXCLUDE_TOOLS written before the move names a tool the default no longer serves: it must not fail closed
        var selection = Select(exclude: exclude, catalog: WithMoves);

        selection.Source.Should().Be(ToolsetSelection.DefaultKeyword);
        selection.Enabled.Should().Equal("core", "basic");
        selection.Warnings.Should().BeEmpty();
        selection.InstructionsNote.Should().BeNull("the toolsets in force did not serve it anyway");
        Served(selection, WithMoves).Should().Equal("info_tool", "look_tool", "act_tool");
        (selection.Moved ?? []).Should().NotContain(note => note.Contains("old_look"), "the user does not want it back");
    }

    [Fact]
    public void ExcludingTheToolsetAToolCameFrom_ExcludesTheMovedToolToo()
    {
        // HELMSMAN_EXCLUDE_TOOLS=input written before the move meant every input tool, the deprecated click included
        var selection = Select("+old,+batch", exclude: "basic", catalog: WithMoves);

        selection.ExcludedTools.Should().Equal("look_tool", "act_tool", "batch_act", "old_look", "old_act");
        Served(selection, WithMoves).Should().Equal("info_tool");
    }

    [Fact]
    public void All_ServesTheMovedTools_WithoutAWarning()
    {
        var selection = ToolsetSelection.All(WithMoves);

        Served(selection, WithMoves).Should().HaveCount(7);
        selection.Moved.Should().BeNull();
        selection.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("nowhere_tool", "basic")]
    [InlineData("old_look", "nothing")]
    [InlineData("old_look", "old")]
    public void TheCatalog_RefusesAMoveItCannotServe(string tool, string from)
    {
        var act = () => new ToolsetCatalog("core", WithMoves.Toolsets, moved: [new MovedTool(tool, from)]);

        act.Should().Throw<ArgumentException>().WithMessage($"*'{tool}'*");
    }

    #endregion

    #region Chosen in code by an app that embeds the engine (For, Only)

    [Fact]
    public void For_Nothing_ServesTheDefaultToolsets()
    {
        var selection = ToolsetSelection.For(catalog: Catalog);

        selection.Enabled.Should().Equal("core", "basic");
        selection.Disabled.Should().Equal("extra");
        selection.Source.Should().Be(ToolsetSelection.OptionsSource);
        selection.ReadOnly.Should().BeFalse();
        selection.ExcludedTools.Should().BeEmpty();
        selection.Warnings.Should().BeEmpty();
        Served(selection).Should().Equal("info_tool", "look_tool", "act_tool");

        // The server's catalog by default: the tools helmsman.exe serves when no variable is set
        var server = ToolsetSelection.For();
        var unset = ToolsetSelection.FromEnvironment(_ => null, Toolsets.Server);
        server.Enabled.Should().Equal(unset.Enabled);
        Served(server, Toolsets.Server).Should().Equal(Served(unset, Toolsets.Server));
        server.Moved.Should().HaveSameCount(unset.Moved).And.AllSatisfy(note => note.Should().NotContain("HELMSMAN_"));
    }

    [Fact]
    public void For_NamedToolsets_ServeThoseAndTheAlwaysOnOne()
    {
        var extra = ToolsetSelection.For(["EXTRA"], catalog: Catalog);
        var basic = ToolsetSelection.For(["basic"], excludedTools: ["act_tool", "info_tool"], catalog: WithInfoTool);

        extra.Enabled.Should().Equal("core", "extra");
        Served(extra).Should().Equal("info_tool", "extra_tool");
        basic.Enabled.Should().Equal("core", "basic");
        basic.ExcludedTools.Should().Equal("act_tool");
        Served(basic, WithInfoTool).Should().Equal("info_tool", "look_tool");
        basic.Warnings.Should().ContainSingle().Which.Should().StartWith("ToolsetSelection.For: 'info_tool' is always served");
        basic.InstructionsNote.Should().Contain("act_tool");
        ToolsetSelection.For([], catalog: Catalog).Enabled.Should().Equal("core");
    }

    [Theory]
    [InlineData(new[] { "nope" }, null, "'nope' is not a toolset")]
    [InlineData(new[] { "default" }, null, "'default' is not a toolset")]
    [InlineData(new[] { "+extra", "-basic" }, null, "'+extra', '-basic' are not toolsets")]
    [InlineData(null, new[] { "look_tool", "nope_tool" }, "'nope_tool' (excluded) is not a tool or toolset")]
    [InlineData(new[] { "nope" }, new[] { "" }, "'nope' is not a toolset; '' (excluded) is not a tool or toolset")]
    public void For_AnUnknownToolsetOrTool_Throws(string[]? toolsets, string[]? excluded, string message)
    {
        // Code fails at once: the variables' fail-closed readings are for a user's typo, not for an app's build
        var act = () => ToolsetSelection.For(toolsets, excluded, catalog: Catalog);

        act.Should().Throw<ArgumentException>().WithMessage($"{message}*");
    }

    [Theory]
    [InlineData("deprecated", null)]
    [InlineData(null, "click")]
    public void For_ARetiredName_Throws(string? toolset, string? excluded)
    {
        // A name a major release removed is read as excluded already by the variables; in code it is an unknown name
        Toolsets.Server.IsRetired((toolset ?? excluded)!).Should().BeTrue();

        var act = () => ToolsetSelection.For(toolset == null ? null : [toolset], excluded == null ? null : [excluded]);

        act.Should().Throw<ArgumentException>().WithMessage($"*'{toolset ?? excluded}'*");
    }

    [Fact]
    public void For_ReadOnly_ServesOnlyReadOnlyTools()
    {
        var selection = ToolsetSelection.For(readOnly: true, catalog: WithInfoTool);

        selection.ReadOnly.Should().BeTrue();
        selection.Serves("look_tool", readOnlyHint: true).Should().BeTrue();
        selection.Serves("act_tool", readOnlyHint: false).Should().BeFalse();
        selection.Serves("info_tool", readOnlyHint: false).Should().BeTrue("the always-served tool is served in read-only mode too");
        selection.InstructionsNote.Should().Contain("read-only mode");
    }

    [Fact]
    public void Only_ServesExactlyTheNamedTools()
    {
        // Over every tool of the server's catalog, with either annotation: one named tool is the only one served
        var tools = Toolsets.Server.ToolNames.ToList();
        foreach (var named in tools)
        {
            var selection = ToolsetSelection.Only([named]);

            tools.Where(tool => selection.Serves(tool, readOnlyHint: false) || selection.Serves(tool, readOnlyHint: true))
                .Should().Equal([named], $"Only([{named}]) serves {named} alone");
        }

        // A later release's tool is in the catalog too (ToolsetContractTests keeps every served tool in a toolset), so an
        // Only selection made today leaves it out
        Served(ToolsetSelection.Only(["LOOK_TOOL", "extra_tool"], Catalog)).Should().Equal("look_tool", "extra_tool");
    }

    [Fact]
    public void Only_AToolTheCatalogDoesNotKnow_IsServed_AsByTheOtherSelections()
    {
        // An embedding app's own tool on the same MCP server is not the selection's to hide; Only still refuses to name one
        var only = ToolsetSelection.Only(["look_tool"], Catalog);

        only.Serves("my_app_tool", readOnlyHint: false).Should().BeTrue();
        ToolsetSelection.For(catalog: Catalog).Serves("my_app_tool", readOnlyHint: false).Should().BeTrue();
        Select().Serves("my_app_tool", readOnlyHint: false).Should().BeTrue();
        FluentActions.Invoking(() => ToolsetSelection.Only(["look_tool", "my_app_tool"], Catalog))
            .Should().Throw<ArgumentException>().WithMessage("'my_app_tool' is not a tool of this catalog.*");
    }

    [Fact]
    public void Only_DoesNotServeTheAlwaysServedTool_UnlessNamed()
    {
        ToolsetSelection.Only(["look_tool"], WithInfoTool).Serves("info_tool", readOnlyHint: true).Should().BeFalse();
        ToolsetSelection.Only(["look_tool", "info_tool"], WithInfoTool).Serves("info_tool", readOnlyHint: true).Should().BeTrue();
        ToolsetSelection.Only(["find_windows"]).Serves("get_server_info", readOnlyHint: true).Should().BeFalse();
    }

    [Fact]
    public void Only_ANameNotInTheCatalog_Throws_NamingIt()
    {
        // A toolset's name is not a tool's: Only takes tools
        var act = () => ToolsetSelection.Only(["look_tool", "nope", "basic", " "], Catalog);

        act.Should().Throw<ArgumentException>().WithMessage("'nope', 'basic', ' ' are not tools of this catalog.*");
        FluentActions.Invoking(() => ToolsetSelection.Only(["click"])).Should().Throw<ArgumentException>().WithMessage("'click' is not a tool*");
    }

    [Fact]
    public void Only_ReportsTheToolsetsOfItsTools_AndTheRestOfThemAsExcluded()
    {
        // get_server_info and the instructions line report it as a selection of toolsets, so they stay true
        var selection = ToolsetSelection.Only(["look_tool"], Catalog);

        selection.Enabled.Should().Equal("basic");
        selection.Disabled.Should().Equal("core", "extra");
        selection.ExcludedTools.Should().Equal("act_tool");
        selection.Source.Should().Be(ToolsetSelection.OnlySource);
        selection.ReadOnly.Should().BeFalse();
        selection.Moved.Should().BeNull();
        selection.Warnings.Should().BeEmpty();
        selection.InstructionsNote.Should().Contain("the toolset core").And.Contain("the tool act_tool");
        ToolsetSelection.Only([], Catalog).Enabled.Should().BeEmpty();
    }

    [Fact]
    public void Only_AMovedTool_IsServedWhenNamed()
    {
        // The toolset it moved out of need not be on: the app named the tool, not a toolset
        var selection = ToolsetSelection.Only(["batch_act", "old_look"], WithMoves);

        Served(selection, WithMoves).Should().Equal("batch_act", "old_look");
        selection.Enabled.Should().Equal("batch", "old");
        selection.ExcludedTools.Should().Equal("old_act");
        selection.Moved.Should().BeNull();
        selection.Warnings.Should().BeEmpty();
    }

    #endregion

    #region Presets: a base of single tools (the lean preset)

    [Fact]
    public void APreset_ServesItsToolsAndTheAlwaysOnToolset_AndNoOtherToolOfTheirToolsets()
    {
        var selection = Select("slim", catalog: WithPreset);

        Served(selection, WithPreset).Should().Equal("info_tool", "look_tool");
        selection.Enabled.Should().Equal("core", "basic");
        selection.Disabled.Should().Equal("extra");
        selection.Presets.Should().Equal("slim");
        selection.LeftOutByPreset.Should().Equal("act_tool");
        selection.ExcludedTools.Should().BeEmpty("the user excluded nothing");
        selection.Source.Should().Be(ToolsetSelection.ToolsetsVariable);
        selection.Warnings.Should().BeEmpty();
        Select("SLIM", catalog: WithPreset).Presets.Should().Equal("slim");
    }

    [Theory]
    [InlineData("slim,+extra", new[] { "info_tool", "look_tool", "extra_tool" }, new[] { "act_tool" })]
    [InlineData("slim,extra", new[] { "info_tool", "look_tool", "extra_tool" }, new[] { "act_tool" })]
    [InlineData("slim,+basic", new[] { "info_tool", "look_tool", "act_tool" }, new string[0])]
    [InlineData("default,slim", new[] { "info_tool", "look_tool", "act_tool" }, new string[0])]
    [InlineData("extra,+slim", new[] { "info_tool", "look_tool", "extra_tool" }, new[] { "act_tool" })]
    public void APreset_WithToolsetsBesideIt_ServesThoseToolsetsWhole(string value, string[] served, string[] leftOut)
    {
        // A preset is a base like default: a toolset named or added beside it is served whole, with the tools the preset
        // left out of it, and +preset adds the preset's tools to a base
        var selection = Select(value, catalog: WithPreset);

        Served(selection, WithPreset).Should().Equal(served);
        selection.LeftOutByPreset.Should().Equal(leftOut);
        selection.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void APreset_WithAMinusName_RemovesThatToolsetWhole()
    {
        var selection = Select("slim,-basic", catalog: WithPreset);

        Served(selection, WithPreset).Should().Equal("info_tool");
        selection.Enabled.Should().Equal("core");
        selection.LeftOutByPreset.Should().BeEmpty();
    }

    [Fact]
    public void APreset_ThenExcludedTools_LeavesThemOutToo()
    {
        var excluded = Select("slim", "look_tool", catalog: WithPreset);
        var leftOutAnyway = Select("slim", "act_tool,extra", catalog: WithPreset);

        Served(excluded, WithPreset).Should().Equal("info_tool");
        excluded.ExcludedTools.Should().Equal("look_tool");
        excluded.InstructionsNote.Should().Contain("the tool look_tool");
        Served(leftOutAnyway, WithPreset).Should().Equal("info_tool", "look_tool");
        leftOutAnyway.Warnings.Should().BeEmpty("excluding a tool the preset leaves out is no error");
        leftOutAnyway.InstructionsNote.Should().NotContain("act_tool", "the preset, not the exclusion, left it out");
    }

    [Fact]
    public void APreset_InReadOnlyMode_ServesOnlyItsReadOnlyTools()
    {
        var selection = Select("slim", readOnly: "1", catalog: WithPreset);

        selection.Serves("look_tool", readOnlyHint: true).Should().BeTrue();
        selection.Serves("look_tool", readOnlyHint: false).Should().BeFalse();
        selection.Serves("act_tool", readOnlyHint: true).Should().BeFalse("the preset leaves it out");
    }

    [Fact]
    public void AnUnknownName_NextToAPreset_IsIgnoredWithAWarning_BecauseIgnoringItServesLess()
    {
        var selection = Select("slim,slmi", catalog: WithPreset);

        Served(selection, WithPreset).Should().Equal("info_tool", "look_tool");
        selection.Warnings.Should().ContainSingle().Which.Should()
            .Contain("'slmi'").And.Contain("basic, core, extra").And.Contain("the presets slim");
    }

    [Theory]
    [InlineData("slmi")]
    [InlineData("slim,-extar")]
    [InlineData("-slim")]
    [InlineData("default,-slim")]
    public void AnUnreadablePresetValue_ServesOnlyTheAlwaysOnToolset(string value)
    {
        // A misspelt preset alone was meant to replace the default, and an unknown -name or a -preset was meant to remove
        // something: fail closed, as for toolsets
        var selection = Select(value, catalog: WithPreset);

        Served(selection, WithPreset).Should().Equal("info_tool");
        selection.Enabled.Should().Equal("core");
        selection.LeftOutByPreset.Should().BeEmpty();
        selection.Warnings.Should().Contain(w => w.Contains("only the 'core' toolset is on"));
    }

    [Fact]
    public void RemovingAPreset_SaysWhyItCannot()
    {
        Select("-slim", catalog: WithPreset).Warnings.Should().Contain(w =>
            w.Contains("'-slim'") && w.Contains("preset") && w.Contains(ToolsetSelection.ExcludeToolsVariable));
    }

    [Fact]
    public void TheInstructionsNote_UnderAPreset_NamesTheToolsToUseInstead_AndHowToAddAToolset()
    {
        // The preset chose a short list for speed, not to forbid anything: the agent uses the substitutes it names, and
        // for another missing tool skips the step and tells the user, who can add the toolset
        var note = Select("slim", catalog: WithTwoPresets).InstructionsNote;

        note.Should().Be("The slim preset serves a short tool list. Use look_tool for what act_tool would show. Skip a step whose " +
                         "tool is missing otherwise and tell the user, who can add its toolset (HELMSMAN_TOOLSETS=slim,+name).");
        Select("default,slim", catalog: WithPreset).InstructionsNote.Should().BeNull("default serves every tool the preset left out");
    }

    [Fact]
    public void TheInstructionsNote_UnderAPreset_KeepsTheStrictRuleForWhatTheUserTurnedOff()
    {
        // A tool the user excluded, read-only mode, or a toolset the user removed is a rule: never worked around. The
        // toolset the preset does not use (view, under slim) is not one the user turned off
        var excluded = Select("slim", "look_tool", catalog: WithTwoPresets).InstructionsNote;
        var removed = Select("slim,-view", catalog: WithTwoPresets).InstructionsNote;
        var readOnly = Select("slim", readOnly: "1", catalog: WithTwoPresets).InstructionsNote;

        excluded.Should().StartWith("The slim preset serves a short tool list. Use look_tool")
            .And.EndWith("The user turned off the tool look_tool. Skip the steps above whose tools are missing from your tool " +
                         "list, never work around a tool the user turned off (for example with key chords), and tell the user " +
                         "when the task needs one.");
        removed.Should().Contain("The user turned off the toolset view.").And.Contain("Use look_tool");
        readOnly.Should().Contain("The user turned off every tool that changes something (read-only mode).");
        Select("slim", catalog: WithTwoPresets).InstructionsNote.Should().NotContain("view").And.NotContain("never work around");
        Select("basic", catalog: WithTwoPresets).InstructionsNote.Should().Be(
            "The user turned off the toolset view. Skip the steps above whose tools are missing from your tool list, never work " +
            "around a missing tool (for example with key chords), and tell the user when the task needs one.");
    }

    [Fact]
    public void TheInstructionsNote_WithTwoPresets_NamesBoth()
    {
        var note = Select("slim,lite", catalog: WithTwoPresets).InstructionsNote;

        note.Should().StartWith("The slim and lite presets serve a short tool list. Use look_tool for what act_tool would show.")
            .And.Contain("(HELMSMAN_TOOLSETS=slim,lite,+name)");
    }

    [Fact]
    public void TheInstructionsNote_OfAPresetChosenInCode_NamesNoVariable()
    {
        var note = ToolsetSelection.For(["slim"], catalog: WithTwoPresets).InstructionsNote;

        note.Should().EndWith("Skip a step whose tool is missing otherwise and tell the user, who can add its toolset.");
        note.Should().NotContain("HELMSMAN_");
    }

    [Fact]
    public void APlusPreset_Alone_AddsItsToolsToTheDefault_AndAnUnknownPlusName_IsIgnored()
    {
        var added = Select("+slim", catalog: WithPreset);
        var unknown = Select("+slmi", catalog: WithPreset);

        Served(added, WithPreset).Should().Equal("info_tool", "look_tool", "act_tool");
        added.LeftOutByPreset.Should().BeEmpty("default serves basic whole");
        added.Warnings.Should().BeEmpty();
        Served(unknown, WithPreset).Should().Equal("info_tool", "look_tool", "act_tool");
        unknown.Presets.Should().BeEmpty();
        unknown.Warnings.Should().Contain(w => w.Contains("'+slmi'") && w.Contains("is ignored"));
    }

    [Fact]
    public void APreset_WithAnUnreadableExcludeEntry_ServesOnlyTheAlwaysOnToolset()
    {
        var selection = Select("slim", "look_tol", catalog: WithPreset);

        Served(selection, WithPreset).Should().Equal("info_tool");
        selection.Source.Should().Be(ToolsetSelection.ExcludeToolsVariable);
        selection.Presets.Should().BeEmpty();
        selection.LeftOutByPreset.Should().BeEmpty();
        selection.Warnings.Should().Contain(w => w.Contains("'look_tol'")).And.Contain(w => w.Contains("only the 'core' toolset is on"));
    }

    [Fact]
    public void UnderTheLeanPreset_TheMovedToolsAreNotReported_UntilTheWindowsToolsetIsWhole()
    {
        // The window batches moved out of windows: lean serves a few windows tools, but nobody asked for the windows
        // toolset, so get_server_info must not say the batches are out of reach of a toolset in force
        Select("lean", catalog: Toolsets.Server).Moved.Should().BeNull();
        Select("lean,+windows", catalog: Toolsets.Server).Moved.Should().ContainSingle()
            .Which.Should().Contain("windows-batch").And.Contain("set_windows_bounds_batch");
    }

    [Fact]
    public void For_APreset_ChoosesAsTheVariableDoes()
    {
        var preset = ToolsetSelection.For(["SLIM"], catalog: WithPreset);
        var withExtra = ToolsetSelection.For(["slim", "extra"], excludedTools: ["look_tool"], readOnly: true, catalog: WithPreset);

        preset.Source.Should().Be(ToolsetSelection.OptionsSource);
        preset.Presets.Should().Equal("slim");
        preset.LeftOutByPreset.Should().Equal("act_tool");
        Served(preset, WithPreset).Should().Equal(Served(Select("slim", catalog: WithPreset), WithPreset));
        withExtra.Serves("extra_tool", readOnlyHint: true).Should().BeTrue();
        withExtra.Serves("look_tool", readOnlyHint: true).Should().BeFalse();
        withExtra.Serves("extra_tool", readOnlyHint: false).Should().BeFalse();
        FluentActions.Invoking(() => ToolsetSelection.For(["slmi"], catalog: WithPreset))
            .Should().Throw<ArgumentException>().WithMessage("'slmi' is not a toolset or preset*the presets are slim.*");
    }

    [Fact]
    public void TheServersLeanPreset_IsAPresetOfItsCatalog()
    {
        // The tools it names and the budget of its tools/list are pinned in ToolPayloadBudgetTests
        var lean = Toolsets.Server.FindPreset(Toolsets.LeanPreset);

        lean.Should().NotBeNull();
        ToolsetSelection.For([Toolsets.LeanPreset]).Presets.Should().Equal(Toolsets.LeanPreset);
        Served(Select("lean", catalog: Toolsets.Server), Toolsets.Server).Should()
            .BeEquivalentTo(Toolsets.Server.Find(Toolsets.ServerToolset)!.Tools.Concat(lean!.Tools));
    }

    [Fact]
    public void TheServersLeanPreset_NamesItsSubstitutes_AndKeepsTheRuleForAnExcludedTool()
    {
        // The note docs/TOOLS.md and the skill quote: the agent re-reads it every round, so it stays short
        const string lean = "The lean preset serves a short tool list. Use get_desktop_state for find_windows and get_foreground_window, " +
                            "find_ui_elements then element_action (set_value, invoke) for respond_to_dialog and file_dialog, and " +
                            "press_keys for send_keys. Skip a step whose tool is missing otherwise and tell the user, who can add its " +
                            "toolset (HELMSMAN_TOOLSETS=lean,+name).";

        Select("lean", catalog: Toolsets.Server).InstructionsNote.Should().Be(lean);
        Select("lean", "scroll", catalog: Toolsets.Server).InstructionsNote.Should().Be(
            lean + " The user turned off the tool scroll. Skip the steps above whose tools are missing from your tool list, never " +
            "work around a tool the user turned off (for example with key chords), and tell the user when the task needs one.");
    }

    [Theory]
    [InlineData("basic", "look_tool", "*'basic'*toolset*")]
    [InlineData("default", "look_tool", "*'default'*keyword*")]
    [InlineData("All", "look_tool", "*'All'*keyword*")]
    [InlineData("slim", "nope_tool", "*'nope_tool'*")]
    public void TheCatalog_RefusesAPresetItCannotServe(string name, string tool, string message)
    {
        var act = () => new ToolsetCatalog("core", Catalog.Toolsets, presets: [new ToolPreset(name, "A preset", [tool])]);

        act.Should().Throw<ArgumentException>().WithMessage(message);
    }

    [Theory]
    [InlineData("+slim")]
    [InlineData("-slim")]
    [InlineData("sl im")]
    [InlineData("sl,im")]
    [InlineData("sl;im")]
    [InlineData("")]
    public void TheCatalog_RefusesAPresetNameTheVariableCouldNeverSelect(string name)
    {
        var act = () => new ToolsetCatalog("core", Catalog.Toolsets, presets: [new ToolPreset(name, "A preset", ["look_tool"])]);

        act.Should().Throw<ArgumentException>().WithMessage("*cannot be written in HELMSMAN_TOOLSETS*");
    }

    [Fact]
    public void TheCatalog_RefusesTwoPresetsOfOneName()
    {
        var act = () => new ToolsetCatalog("core", Catalog.Toolsets,
            presets: [new ToolPreset("slim", "A", ["look_tool"]), new ToolPreset("SLIM", "B", ["act_tool"])]);

        act.Should().Throw<ArgumentException>().WithMessage("*'SLIM'*");
    }

    #endregion

    private static IEnumerable<string> Served(ToolsetSelection selection, ToolsetCatalog? catalog = null) =>
        (catalog ?? Catalog).Toolsets.SelectMany(t => t.Tools).Where(tool => selection.Serves(tool, readOnlyHint: false));
}
