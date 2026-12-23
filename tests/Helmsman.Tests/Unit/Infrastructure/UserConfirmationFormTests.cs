using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Helmsman.Infrastructure;

namespace Helmsman.Tests.Unit.Infrastructure;

/// <summary>
/// The two forms a question to the user has (M7.16). The plain one (<see cref="UserConfirmation.AskAsync"/>) has no field:
/// the user's Accept is the yes, whatever content the client sends with it. The strict one
/// (<see cref="UserConfirmation.AskWithYesFieldAsync"/>, allowHostTarget's question) has one required yes/no field that
/// starts at no, and only an Accept with it set to yes is a yes. A decline, a dismissal and a client that fails to ask are
/// a no in both. Each form is asked by a tool of its own, on both protocol paths, and what the server wrote is read too.
/// </summary>
public class UserConfirmationFormTests
{
    private const string Title = "Allow the thing";

    public static TheoryData<string?> Revisions => new() { null, InProcessMcpServer.InitializeRevision };

    /// <summary>What a client sends with an Accept: nothing, an empty content, or a value for the yes field.</summary>
    private static IDictionary<string, JsonElement>? Content(string content) => content switch
    {
        "none" => null,
        "empty" => new Dictionary<string, JsonElement>(),
        "false" => Confirm(false),
        "true" => Confirm(true),
        "the string true" => Confirm("true"),
        "the string yes" => Confirm("yes"),
        "another field" => new Dictionary<string, JsonElement> { ["other"] = JsonSerializer.SerializeToElement(true) },
        _ => throw new ArgumentOutOfRangeException(nameof(content), content, null)
    };

    private static Dictionary<string, JsonElement> Confirm<T>(T value) =>
        new() { [UserConfirmation.ConfirmField] = JsonSerializer.SerializeToElement(value) };

    private readonly List<ElicitRequestParams> _requests = [];

    private Task<InProcessMcpServer> StartAsync(string? revision, Func<ElicitResult> answer)
    {
        var options = new McpClientOptions
        {
            Handlers = new McpClientHandlers
            {
                ElicitationHandler = (request, _) =>
                {
                    lock (_requests)
                    {
                        _requests.Add(request!);
                    }

                    return ValueTask.FromResult(answer());
                }
            }
        };
        return InProcessMcpServer.StartAsync(
            [
                McpServerTool.Create(AskPlainAsync, new McpServerToolCreateOptions { Name = "ask_plain" }),
                McpServerTool.Create(AskStrictAsync, new McpServerToolCreateOptions { Name = "ask_strict" })
            ],
            clientOptions: InProcessMcpServer.WithRevision(options, revision));
    }

    private static async Task<string> AskPlainAsync(McpServer server, CancellationToken cancellationToken) =>
        Text(await UserConfirmation.AskAsync(server, "Allow it?", TimeSpan.FromSeconds(30), cancellationToken));

    private static async Task<string> AskStrictAsync(McpServer server, CancellationToken cancellationToken) =>
        Text(await UserConfirmation.AskWithYesFieldAsync(server, "Allow it?", Title, TimeSpan.FromSeconds(30), cancellationToken));

    private static string Text(ConfirmationAnswer answer) => answer.Confirmed ? "confirmed" : $"no: {answer.Reason}";

    private static string Answer(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    /// <summary>Every "requestedSchema" the server wrote, as it wrote it, wherever the protocol revision puts the question.</summary>
    private static List<string> FormsOnTheWire(InProcessMcpServer server) =>
        server.ServerMessages
            .Select(message => JsonDocument.Parse(message).RootElement)
            .SelectMany(RequestedSchemas)
            .Select(schema => schema.GetRawText())
            .ToList();

    private static IEnumerable<JsonElement> RequestedSchemas(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            return element.EnumerateArray().SelectMany(RequestedSchemas);
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        return element.EnumerateObject().SelectMany(property =>
            property.NameEquals("requestedSchema") ? [property.Value] : RequestedSchemas(property.Value));
    }

    #region the plain form

    [Theory]
    [MemberData(nameof(Revisions))]
    public async Task APlainQuestion_HasNoField_AndEndsWithHowToAnswer(string? revision)
    {
        // Arrange
        await using var server = await StartAsync(revision, () => new ElicitResult { Action = "decline" });

        // Act
        await server.CallToolAsync("ask_plain");

        // Assert - an empty object schema on the wire: no property, and no "required" at all
        var request = _requests.Should().ContainSingle().Subject;
        request.Message.Should().Be("Allow it?\n\nAccept to allow it. Decline to stop it.");
        request.RequestedSchema!.Properties.Should().BeEmpty();
        (request.RequestedSchema.Required ?? []).Should().BeEmpty();
        FormsOnTheWire(server).Should().ContainSingle().Which.Should().Be("""{"type":"object","properties":{}}""");
    }

    [Theory]
    [InlineData("none", null)]
    [InlineData("none", InProcessMcpServer.InitializeRevision)]
    [InlineData("empty", null)]
    [InlineData("empty", InProcessMcpServer.InitializeRevision)]
    [InlineData("false", null)]
    [InlineData("false", InProcessMcpServer.InitializeRevision)]
    [InlineData("true", null)]
    [InlineData("another field", null)]
    public async Task APlainQuestion_TheUserAccepts_IsConfirmed_WhateverContentComesWithIt(string content, string? revision)
    {
        // Arrange - "false" is what a client sends that still shows the yes field these questions had before M7.16
        await using var server = await StartAsync(revision, () => new ElicitResult { Action = "accept", Content = Content(content) });

        // Act
        var result = await server.CallToolAsync("ask_plain");

        // Assert
        Answer(result).Should().Be("confirmed");
    }

    [Theory]
    [InlineData("decline", "no: The user declined the question.")]
    [InlineData("cancel", "no: The user dismissed the question.")]
    public async Task APlainQuestion_TheUserDeclinesOrDismisses_IsNotConfirmed(string action, string expected)
    {
        // Arrange - a "confirm: true" that comes with a decline is not a yes either
        await using var server = await StartAsync(null, () => new ElicitResult { Action = action, Content = Content("true") });

        // Act
        var result = await server.CallToolAsync("ask_plain");

        // Assert
        Answer(result).Should().Be(expected);
    }

    #endregion

    #region the strict form

    [Theory]
    [MemberData(nameof(Revisions))]
    public async Task AStrictQuestion_HasOneRequiredYesField_ThatStartsAtNo_AndEndsWithHowToSetIt(string? revision)
    {
        // Arrange
        await using var server = await StartAsync(revision, () => new ElicitResult { Action = "decline" });

        // Act
        await server.CallToolAsync("ask_strict");

        // Assert
        var request = _requests.Should().ContainSingle().Subject;
        request.Message.Should().Be(
            "Allow it?\n\nTo allow it, set 'Allow the thing' to yes before you accept (a checkbox: tick it; in Claude Code: press Space on it). " +
            "Accepting with it left at no, or declining, stops it.");
        var field = request.RequestedSchema!.Properties.Should().ContainSingle().Subject;
        field.Key.Should().Be(UserConfirmation.ConfirmField);
        var yesField = field.Value.Should().BeOfType<ElicitRequestParams.BooleanSchema>().Subject;
        yesField.Title.Should().Be(Title);
        yesField.Default.Should().BeFalse("the user sets it to yes themselves");
        yesField.Description.Should().Be("Set to yes to let the AI agent do this; leave it at no or decline to stop it");
        request.RequestedSchema.Required.Should().Equal(UserConfirmation.ConfirmField);

        using var form = JsonDocument.Parse(FormsOnTheWire(server).Should().ContainSingle().Subject);
        form.RootElement.GetProperty("type").GetString().Should().Be("object");
        form.RootElement.GetProperty("required").EnumerateArray().Select(name => name.GetString()).Should().Equal("confirm");
        var written = form.RootElement.GetProperty("properties").EnumerateObject().Should().ContainSingle().Subject;
        written.Name.Should().Be("confirm");
        written.Value.GetProperty("type").GetString().Should().Be("boolean");
        written.Value.GetProperty("default").GetBoolean().Should().BeFalse();
    }

    [Theory]
    [InlineData("true", null)]
    [InlineData("true", InProcessMcpServer.InitializeRevision)]
    [InlineData("the string true", null)]
    public async Task AStrictQuestion_AcceptedWithTheFieldSetToYes_IsConfirmed(string content, string? revision)
    {
        // Arrange
        await using var server = await StartAsync(revision, () => new ElicitResult { Action = "accept", Content = Content(content) });

        // Act
        var result = await server.CallToolAsync("ask_strict");

        // Assert
        Answer(result).Should().Be("confirmed");
    }

    [Theory]
    [InlineData("false", null)]
    [InlineData("false", InProcessMcpServer.InitializeRevision)]
    [InlineData("none", null)]
    [InlineData("none", InProcessMcpServer.InitializeRevision)]
    [InlineData("empty", null)]
    [InlineData("the string yes", null)]
    [InlineData("another field", null)]
    public async Task AStrictQuestion_AcceptedWithTheFieldLeftAtNo_IsNotConfirmed_AndTheReasonSaysWhy(string content, string? revision)
    {
        // Arrange - Accept alone, as the form was shown, or (some clients) with no value at all
        await using var server = await StartAsync(revision, () => new ElicitResult { Action = "accept", Content = Content(content) });

        // Act
        var result = await server.CallToolAsync("ask_strict");

        // Assert - the one no that may have been meant as a yes: the agent can tell the user what to do
        Answer(result).Should().Be(
            "no: The user did not confirm: the question was accepted with 'Allow the thing' left at no, which counts as no. " +
            "If they meant yes, they must set it to yes before they accept.");
    }

    [Theory]
    [InlineData("decline", "no: The user declined the question.")]
    [InlineData("cancel", "no: The user dismissed the question.")]
    public async Task AStrictQuestion_TheUserDeclinesOrDismisses_IsNotConfirmed(string action, string expected)
    {
        // Arrange - the field set to yes changes nothing about a decline
        await using var server = await StartAsync(null, () => new ElicitResult { Action = action, Content = Content("true") });

        // Act
        var result = await server.CallToolAsync("ask_strict");

        // Assert
        Answer(result).Should().Be(expected);
    }

    #endregion

    #region a client that fails to ask

    [Theory]
    [InlineData("ask_plain")]
    [InlineData("ask_strict")]
    public async Task AQuestionTheClientFailsToAsk_IsNotConfirmed(string tool)
    {
        // Arrange - the client answers the question with an error. On the initialize handshake the question is a request
        // of the server's own, so the error comes back to it
        await using var server = await StartAsync(
            InProcessMcpServer.InitializeRevision, () => throw new InvalidOperationException("The client could not show the question."));

        // Act
        var result = await server.CallToolAsync(tool);

        // Assert
        Answer(result).Should().StartWith("no: The user could not be asked (");
    }

    #endregion
}
