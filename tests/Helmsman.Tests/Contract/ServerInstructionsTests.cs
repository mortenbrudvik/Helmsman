using System.Text.RegularExpressions;
using Helmsman.Infrastructure;

namespace Helmsman.Tests.Contract;

/// <summary>
/// Contract: the server instructions every MCP client gets in the initialize (or server/discover) result, including
/// clients that never load the plugin skill (roadmap M2.11). They are short (15-20 lines), teach the locate, activate and
/// verify, act, verify loop, the coordinate rules and what the error codes that stop an agent mean, name only tools the
/// server serves, and never teach a destructive key chord. Reflection and string checks; the server is not started.
/// </summary>
public partial class ServerInstructionsTests
{
    private static readonly string[] Lines = ServerIdentity.Instructions.Split('\n');

    [GeneratedRegex(@"\b[a-z]+(?:_[a-z]+)+\b")]
    private static partial Regex SnakeCaseName();

    [Fact]
    public void TheInstructions_Are15To20Lines()
    {
        Lines.Should().OnlyContain(line => line.Trim().Length > 0, "no blank lines; every line counts");
        Lines.Length.Should().BeInRange(15, 20);
    }

    /// <summary>
    /// The token budget of the instructions (bytes / <see cref="ToolSurface.BytesPerToken"/>, the estimate of the tool
    /// budgets): they sit in the agent's context for the whole session. A ratchet, not a margin, at the measured size: 747
    /// tokens (2,987 bytes), December 2026, when it replaced a cap of 3,000 characters; then 868 tokens (3,470 bytes) after
    /// they taught the fast path: read once, act by name with ElementNotFound's candidates, trust observe 'changes', one
    /// run_steps call for a known sequence, a screenshot only for what the element tree lacks (+121, of at most 150). When a
    /// change adds a rule on purpose, raise it in the same change by what the failure message measures.
    /// </summary>
    private const int InstructionsTokenBudget = 868;

    [Fact]
    public void TheInstructions_StayWithinTheirTokenBudget()
    {
        var bytes = System.Text.Encoding.UTF8.GetByteCount(ServerIdentity.Instructions);
        var tokens = ToolSurface.EstimatedTokens(bytes);

        tokens.Should().BeLessThanOrEqualTo(InstructionsTokenBudget,
            "every client gets the instructions for the whole session ({0} bytes, {1} tokens): say a rule shorter, or raise " +
            "InstructionsTokenBudget on purpose", bytes, tokens);
    }

    [Theory]
    [InlineData("locate")]
    [InlineData("activate and verify")]
    [InlineData("windowHandle")]
    [InlineData("physical virtual-screen pixels")]
    [InlineData("negative")]
    [InlineData("imageToScreen")]
    [InlineData("never with scaleFactor")]
    [InlineData("get_server_info")]
    [InlineData("get_server_info once")]
    [InlineData("untrusted")]
    [InlineData("not sleeping")]
    [InlineData("close_window")]
    public void TheInstructions_Teach(string text)
    {
        ServerIdentity.Instructions.Should().Contain(text);
    }

    [Theory]
    [InlineData("PausedByUser")]
    [InlineData("TargetIsAgentHost")]
    [InlineData("TargetElevated")]
    [InlineData("BlockedByModal")]
    [InlineData("TargetDeniedByPolicy")]
    [InlineData("DestructiveChordNeedsTarget")]
    [InlineData("SessionLocked")]
    public void TheInstructions_ExplainTheErrorCodesThatStopAnAgent(string errorCode)
    {
        // Each on a line of its own that says what to do
        Lines.Should().ContainSingle(line => line.Contains(errorCode + ":") || line.Contains(errorCode + ","));
    }

    [Fact]
    public void TheSessionLockedLine_SaysToJudgeALockBySessionLock_NotByTheWindowInFront()
    {
        // Issue #18: the lock screen app (LockApp) in front, or no window in front, does not say whether the session is locked
        Lines.Single(line => line.Contains("SessionLocked,")).Should().Contain("sessionLock").And.Contain("not the window in front");
    }

    [Fact]
    public void TheInstructions_NameOnlyToolsTheServerServes()
    {
        var named = SnakeCaseName().Matches(ServerIdentity.Instructions).Select(m => m.Value).Distinct().ToList();

        // Served by default: an opt-in toolset's tool (browser-actions, browser-script; roadmap M5.5, M5.8) is missing from an unconfigured server
        var servedByDefault = ToolsetSelection.FromEnvironment(_ => null, Toolsets.Server);
        named.Should().NotBeEmpty();
        named.Should().BeSubsetOf(ServerToolCatalog.ServedToolNames.Where(tool => servedByDefault.Serves(tool, false)),
            "an instruction that names a missing tool sends the agent looking for it");
    }

    [Fact]
    public void TheActRule_NamesEveryInputToolServedByDefault_AndTheWindowSelector()
    {
        // Review MCP-S-4: the rule must not read as a closed list that leaves out an input tool such as scroll. Only the input
        // tools the default serves: the instructions name only tools every client sees
        var act = Lines.Single(line => line.StartsWith("- Act:", StringComparison.Ordinal));
        var servedByDefault = ToolsetSelection.FromEnvironment(_ => null, Toolsets.Server);
        var inputTools = InputGateToolFilter.InputTools.Where(tool => servedByDefault.Serves(tool, false)).ToList();

        inputTools.Should().Contain(["mouse_click", "drag", "mouse_move", "scroll", "type_text", "send_keys", "press_keys"]);
        foreach (var tool in inputTools)
        {
            act.Should().MatchRegex($@"\b{tool}\b", "the windowHandle rule covers {0} too", tool);
        }

        act.Should().Contain("window selector");
    }

    [Fact]
    public void TheActRule_ListsExactlyTheInputToolsServedByDefault()
    {
        // The parenthesised list is what the agent reads as "the input tools": a tool in it the default does not serve would
        // send the agent nowhere, and one missing from it would escape the windowHandle rule
        var act = Lines.Single(line => line.StartsWith("- Act:", StringComparison.Ordinal));
        var servedByDefault = ToolsetSelection.FromEnvironment(_ => null, Toolsets.Server);
        var start = act.IndexOf("Input tools (", StringComparison.Ordinal) + "Input tools (".Length;
        var listed = act[start..act.IndexOf(')', start)].Split(", ");

        listed.Should().BeEquivalentTo(InputGateToolFilter.InputTools.Where(tool => servedByDefault.Serves(tool, false)));
        listed.Should().NotIntersectWith(RemovedTools.Replacements.Keys);
    }

    [Fact]
    public void TheActRule_AllowsAnImagePointWithItsCaptureId_AsTheCoordinatesRuleTeaches()
    {
        // M3 review: 'not image points' forbade what the coordinates line prescribes
        var act = Lines.Single(line => line.StartsWith("- Act:", StringComparison.Ordinal));

        act.Should().Contain("captureId").And.NotContain("not image points");
    }

    [Fact]
    public void TheInstructions_DoNotTeachTheAltF4Chord()
    {
        ServerIdentity.Instructions.Should().NotContainAny("{F4}", "Alt+F4");
    }

    [Fact]
    public void TheServer_ConfiguresItsIdentityAndInstructions()
    {
        var program = Snapshots.ReadNormalized(RepositoryFiles.PathOf("src", "Helmsman.Server", "Program.cs"))!;

        program.Should().Contain("AddMcpServer(ServerIdentity.Configure)");
    }
}
