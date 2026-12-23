using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Helmsman.Infrastructure;
using Helmsman.Tools;

namespace Helmsman.Tests.Contract;

/// <summary>
/// Contract: get_clipboard and set_clipboard over MCP (roadmap M2.16), with the real ClipboardTools and ClipboardService
/// over a fake clipboard. Reading the user's own clipboard is the user's decision, never the model's: the server asks the
/// user when the client can ask (elicitation), returns the content only after a ticked yes, and only the content that was
/// there when they were asked; HELMSMAN_ALLOW_USER_CLIPBOARD skips the question. No argument the model sets can do either.
/// </summary>
public sealed class ClipboardToolContractTests
{
    private readonly FakeClipboardWrapper _clipboard = new();
    private readonly ClipboardOrigin _origin;
    private readonly List<string> _questions = [];

    public ClipboardToolContractTests()
    {
        _origin = new ClipboardOrigin(_clipboard, Permissive.Windows, new ManualClock(), Timeout.InfiniteTimeSpan);
    }

    private Task<InProcessMcpServer> StartAsync(Func<ElicitRequestParams, ElicitResult>? answer = null, bool allowUserClipboard = false,
        string? revision = null)
    {
        McpClientOptions? options = null;
        if (answer != null)
        {
            options = new McpClientOptions
            {
                Handlers = new McpClientHandlers
                {
                    ElicitationHandler = (request, _) =>
                    {
                        _questions.Add(request!.Message);
                        return ValueTask.FromResult(answer(request));
                    }
                }
            };
        }

        var service = new ClipboardService(_clipboard, _origin, new ClipboardOptions(allowUserClipboard), copyWait: TimeSpan.FromMilliseconds(100));
        return InProcessMcpServer.StartAsync(
            [],
            builder => builder.AddToolErrorReporting().WithServerTools(new ClipboardTools(service)),
            clientOptions: InProcessMcpServer.WithRevision(options, revision));
    }

    private static ElicitResult Answer(string action, bool? confirm = null) => new()
    {
        Action = action,
        Content = confirm is { } value
            ? new Dictionary<string, JsonElement> { [UserConfirmation.ConfirmField] = JsonSerializer.SerializeToElement(value) }
            : null
    };

    private static JsonElement Payload(CallToolResult result) =>
        JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text).RootElement.Clone();

    [Theory]
    [MemberData(nameof(InProcessMcpServer.Revisions), MemberType = typeof(InProcessMcpServer))]
    public async Task TheUsersClipboard_IsReadOnlyAfterTheUsersYes(string? revision)
    {
        // Arrange
        _clipboard.UserCopies("a shared link");
        await using var server = await StartAsync(_ => Answer("accept", confirm: true), revision: revision);

        // Act
        var result = await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());

        // Assert
        result.IsError.Should().NotBe(true, Payload(result).ToString());
        var payload = Payload(result);
        payload.GetProperty("text").GetString().Should().Be("a shared link");
        payload.GetProperty("origin").GetString().Should().Be(nameof(ClipboardContentOrigin.User));
        _questions.Should().ContainSingle().Which.Should().Contain("read your clipboard").And.Contain("password").And.NotContain("a shared link");
    }

    [Theory]
    [InlineData("decline", null)]
    [InlineData("cancel", null)]
    [InlineData("accept", false)]
    public async Task TheUsersClipboard_WithoutTheUsersYes_IsConfirmationDeclined_AndNothingIsRead(string action, bool? confirm)
    {
        _clipboard.UserCopies("hunter2");
        await using var server = await StartAsync(_ => Answer(action, confirm));

        var result = await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());

        result.IsError.Should().BeTrue();
        var payload = Payload(result);
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(ClipboardErrorCode.ConfirmationDeclined));
        payload.GetProperty("error").GetString().Should().Contain("Nothing was read");
        payload.ToString().Should().NotContain("hunter2");
        _clipboard.Reads.Should().Be(0);
    }

    [Fact]
    public async Task AfterADecline_TheUserIsNotAskedAgain_AboutTheSameContent()
    {
        // Arrange - the user said no; an agent that asks again and again must not wear them down into a yes
        _clipboard.UserCopies("hunter2");
        await using var server = await StartAsync(_ => Answer("decline"));
        (await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>())).IsError.Should().BeTrue();

        // Act
        var again = await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());

        // Assert - refused without a question; a new copy is new content and may be asked about
        again.IsError.Should().BeTrue();
        Payload(again).GetProperty("errorCode").GetString().Should().Be(nameof(ClipboardErrorCode.ConfirmationDeclined));
        Payload(again).GetProperty("error").GetString().Should().Contain("not asked again");
        _questions.Should().ContainSingle();
        _clipboard.Reads.Should().Be(0);

        _clipboard.UserCopies("a shared link");
        await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());
        _questions.Should().HaveCount(2);
    }

    [Fact]
    public async Task AQuestionSubmittedWithTheBoxUnticked_IsNotAskedAgain_AndTheErrorDoesNotPromiseItIs()
    {
        // Arrange - the user may have meant yes and only submitted. It is still a no, and it is recorded like any other
        // no, so the error must not tell the agent to have the box ticked on a second call: that call asks nothing
        _clipboard.UserCopies("hunter2");
        await using var server = await StartAsync(_ => Answer("accept", confirm: false));

        // Act
        var first = await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());
        var again = await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());

        // Assert - what the user did, that this content is not asked about again, and what does work
        first.IsError.Should().BeTrue();
        Payload(first).GetProperty("errorCode").GetString().Should().Be(nameof(ClipboardErrorCode.ConfirmationDeclined));
        Payload(first).GetProperty("error").GetString().Should()
            .StartWith("The user did not confirm: the question was submitted with 'Let the agent read the clipboard' unticked, " +
                       "which counts as no. Nothing was read from the clipboard, and the user is not asked again about what is on it now.")
            .And.Contain("they must copy it again (then they can be asked anew) or paste the text themselves")
            .And.NotContain("tick it before they submit");

        again.IsError.Should().BeTrue();
        Payload(again).GetProperty("errorCode").GetString().Should().Be(nameof(ClipboardErrorCode.ConfirmationDeclined));
        Payload(again).GetProperty("error").GetString().Should().Contain("not asked again");
        _questions.Should().ContainSingle("the second call is refused without a question");
        _clipboard.Reads.Should().Be(0);

        // A new copy is new content: the user is asked anew, as the error says
        _clipboard.UserCopies("hunter2");
        await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());
        _questions.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task ADeclinedOrDismissedQuestion_KeepsItsError(string action)
    {
        _clipboard.UserCopies("hunter2");
        await using var server = await StartAsync(_ => Answer(action));

        var result = await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());

        Payload(result).GetProperty("error").GetString().Should()
            .Be($"The user {(action == "decline" ? "declined" : "dismissed")} the question. Nothing was read from the clipboard. " +
                "Do not ask again unless the user tells you to; ask the user to paste the text, or copy it yourself with " +
                "send_keys '^c' in the app that shows it.");
    }

    [Fact]
    public async Task WhileTheUserIsAsked_AnotherReadDoesNotAskAgain()
    {
        // Arrange - one question at a time (review PRIVA-3): parallel calls must not stack questions, of which one careless
        // yes would read the clipboard
        _clipboard.UserCopies("a shared link");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<ElicitResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new McpClientOptions
        {
            Handlers = new McpClientHandlers
            {
                ElicitationHandler = async (request, _) =>
                {
                    lock (_questions)
                    {
                        _questions.Add(request!.Message);
                    }

                    asked.TrySetResult();
                    return await answer.Task.ConfigureAwait(false);
                }
            }
        };
        var service = new ClipboardService(_clipboard, _origin, new ClipboardOptions(false), copyWait: TimeSpan.FromMilliseconds(100));
        await using var server = await InProcessMcpServer.StartAsync(
            [], builder => builder.AddToolErrorReporting().WithServerTools(new ClipboardTools(service)), clientOptions: options);
        var first = server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        var second = await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());

        // Assert - refused without a question; the first call still gets the user's answer
        second.IsError.Should().BeTrue();
        Payload(second).GetProperty("errorCode").GetString().Should().Be(nameof(ClipboardErrorCode.ConfirmationDeclined));
        Payload(second).GetProperty("error").GetString().Should().Contain("already waiting");
        answer.SetResult(Answer("accept", confirm: true));
        Payload(await first).GetProperty("text").GetString().Should().Be("a shared link");
        _questions.Should().ContainSingle();

        // And once it is answered, a new question can be asked
        _clipboard.UserCopies("another link");
        Payload(await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>())).GetProperty("text").GetString()
            .Should().Be("another link");
        _questions.Should().HaveCount(2);
    }

    [Fact]
    public async Task CopyKeysThatCopiedNothing_AreNothingCopied_WithoutAQuestion()
    {
        // The agent meant its own copy: the user's clipboard is not asked about
        _clipboard.UserCopies("hunter2");
        _origin.InputSent(_origin.BeforeInput(SendKeysParser.Parse("^c"), 2001)!);
        await using var server = await StartAsync(_ => Answer("accept", confirm: true));

        var result = await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());

        result.IsError.Should().BeTrue();
        Payload(result).GetProperty("errorCode").GetString().Should().Be(nameof(ClipboardErrorCode.NothingCopied));
        _questions.Should().BeEmpty();
        _clipboard.Reads.Should().Be(0);
    }

    [Fact]
    public async Task WhatWasCopiedWhileTheUserAnswered_IsNotRead()
    {
        // Arrange - the user says yes to the link; a password manager copies before the read
        _clipboard.UserCopies("a shared link");
        await using var server = await StartAsync(_ =>
        {
            _clipboard.UserCopies("hunter2");
            return Answer("accept", confirm: true);
        });

        // Act
        var result = await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());

        // Assert
        var payload = Payload(result);
        payload.GetProperty("errorCode").GetString().Should().Be(nameof(ClipboardErrorCode.ClipboardNotFromAgent));
        payload.ToString().Should().NotContain("hunter2");
    }

    [Fact]
    public async Task AClientThatCannotAsk_GetsClipboardNotFromAgent()
    {
        _clipboard.UserCopies("hunter2");
        await using var server = await StartAsync(answer: null);

        var result = await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());

        result.IsError.Should().BeTrue();
        Payload(result).GetProperty("errorCode").GetString().Should().Be(nameof(ClipboardErrorCode.ClipboardNotFromAgent));
        _clipboard.Reads.Should().Be(0);
    }

    [Fact]
    public async Task WithTheUsersSetting_TheirClipboardIsReadWithoutAQuestion()
    {
        _clipboard.UserCopies("a shared link");
        await using var server = await StartAsync(_ => Answer("accept", confirm: true), allowUserClipboard: true);

        var result = await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());

        Payload(result).GetProperty("text").GetString().Should().Be("a shared link");
        _questions.Should().BeEmpty();
    }

    [Fact]
    public async Task TheAgentsOwnContent_IsReadWithoutAQuestion()
    {
        await using var server = await StartAsync(_ => Answer("decline"));

        (await server.CallToolAsync("set_clipboard", new Dictionary<string, object?> { ["text"] = "Meeting notes" })).IsError.Should().NotBe(true);
        var result = await server.CallToolAsync("get_clipboard", new Dictionary<string, object?> { ["format"] = "text" });

        var payload = Payload(result);
        payload.GetProperty("text").GetString().Should().Be("Meeting notes");
        payload.GetProperty("origin").GetString().Should().Be(nameof(ClipboardContentOrigin.SetClipboard));
        _questions.Should().BeEmpty();
    }

    [Fact]
    public async Task PrivateContent_IsNotReturned_EvenAfterTheUsersYes()
    {
        _clipboard.UserCopies("hunter2", ClipboardPrivacyMarkers.ExcludeFromMonitorProcessing);
        await using var server = await StartAsync(_ => Answer("accept", confirm: true));

        var result = await server.CallToolAsync("get_clipboard", new Dictionary<string, object?>());

        Payload(result).GetProperty("errorCode").GetString().Should().Be(nameof(ClipboardErrorCode.ClipboardPrivate));
        Payload(result).ToString().Should().NotContain("hunter2");
    }

    [Fact]
    public async Task TheReadTakesNoArgumentThatAllowsTheUsersClipboard()
    {
        // The opt-in is the user's (server environment or their answer), never a flag the model sets
        await using var server = await StartAsync();

        var tool = (await server.Client.ListToolsAsync()).Single(t => t.Name == "get_clipboard");

        tool.JsonSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("format", "maxLength");
        tool.JsonSchema.GetProperty("properties").GetProperty("format").GetProperty("enum").EnumerateArray()
            .Select(v => v.GetString()).Should().Equal("text", "html", "files");
    }

    [Theory]
    [InlineData("get_clipboard", """{ "maxLength": 0 }""", "maxLength")]
    [InlineData("get_clipboard", """{ "format": "image" }""", "clipboard format")]
    [InlineData("set_clipboard", """{ "text": "" }""", "1 to 1000000 characters")]
    public async Task InvalidArguments_AreAToolError(string tool, string arguments, string message)
    {
        await using var server = await StartAsync();

        var result = await server.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments)!);

        result.IsError.Should().BeTrue();
        Payload(result).GetProperty("error").GetString().Should().Contain(message);
        _clipboard.Reads.Should().Be(0);
        _clipboard.Writes.Should().Be(0);
    }
}
