using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Helmsman.Infrastructure;

namespace Helmsman.Tests.Unit.Infrastructure;

/// <summary>
/// An embedding app's direct call of an engine service (<see cref="IEngineCalls"/>): one audit log line, written by the audit
/// filter's own code, with via direct, and on request inside the input gate. A real audit log writes to a temporary folder;
/// the calls are invented and touch no window.
/// </summary>
/// <remarks>
/// The input gate is process-wide, and the other gate tests run in parallel with these, as those do with each other: a test
/// asks whether its own call holds the gate (<see cref="InputGate.IsHeldBy"/>, under <see cref="InputGate.TagFlow"/>), and a
/// gate a test takes itself is released by a using even when the test fails.
/// </remarks>
public sealed class EngineCallsTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"EngineCallsTests_{Guid.NewGuid()}");
    private readonly CapturingLoggerProvider _logs = new();
    private readonly ILoggerFactory _loggers;
    private readonly AuditLog _log;

    public EngineCallsTests()
    {
        _loggers = LoggerFactory.Create(builder => builder.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));
        _log = new AuditLog(AuditLogOptions.ForFolder(_folder), windows: null);
    }

    public void Dispose()
    {
        _log.WaitForPendingLines(Timeout);
        _loggers.Dispose();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private EngineCalls Calls(IInputSession? session = null, IAuditLog? audit = null, TimeSpan? gateWaitTimeout = null) =>
        new(audit ?? _log, session ?? Permissive.Session, _loggers, gateWaitTimeout);

    /// <summary>The lines written so far, once the writer has written every line handed to it.</summary>
    private List<JsonElement> Lines()
    {
        _log.WaitForPendingLines(Timeout).Should().BeTrue("the audit log's writer must finish");
        return Directory.Exists(_folder)
            ? Directory.GetFiles(_folder, "*.jsonl")
                .SelectMany(File.ReadAllLines)
                .Where(line => line.Length > 0)
                .Select(line => JsonDocument.Parse(line).RootElement.Clone())
                .ToList()
            : [];
    }

    private JsonElement Line() => Lines().Should().ContainSingle().Subject;

    private string RawLine()
    {
        _log.WaitForPendingLines(Timeout).Should().BeTrue();
        return Directory.GetFiles(_folder, "*.jsonl").SelectMany(File.ReadAllLines).Should().ContainSingle().Subject;
    }

    private static string? ErrorCode(JsonElement line) =>
        line.TryGetProperty("errorCode", out var code) ? code.GetString() : null;

    private sealed record StringCoded(bool Success, string? ErrorCode = null);

    private sealed class Unserialisable
    {
        public string Text => "kept";

        public int Broken => throw new InvalidOperationException("hunter2 is my password");
    }

    [Fact]
    public async Task ACall_WritesOneLine_WithTheOperationOutcomeDurationAndVia()
    {
        // Act
        var result = await Calls().RunAsync("focus_window", new { windowHandle = 4660 },
            async token =>
            {
                await Task.Delay(20, token);
                return new StringCoded(true);
            }, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        var line = Line();
        line.GetProperty("tool").GetString().Should().Be("focus_window");
        line.GetProperty("outcome").GetString().Should().Be(AuditOutcome.Ok);
        line.GetProperty("durationMs").GetInt64().Should().BeGreaterThanOrEqualTo(15);
        line.GetProperty("via").GetString().Should().Be("direct");
        line.GetProperty("requestId").GetString().Should().MatchRegex("^direct-[0-9]+$");
        line.GetProperty("serverPid").GetInt32().Should().Be(Environment.ProcessId);
        line.TryGetProperty("errorCode", out _).Should().BeFalse();
        line.TryGetProperty("result", out _).Should().BeFalse("a direct line has no result numbers");
        line.TryGetProperty("receivingWindow", out _).Should().BeFalse();

        // And the call log's line, as a tool call's
        _logs.Entries.Should().Contain(e => e.Category == ToolErrorReporting.CallLoggerCategory && e.Level == LogLevel.Information &&
                                            e.Message.StartsWith("Direct call 'focus_window' (request direct-") && e.Message.EndsWith(": ok"));
    }

    [Fact]
    public async Task EachCall_GetsARequestIdOfItsOwn()
    {
        var calls = Calls();

        await calls.RunAsync("first", null, _ => Task.FromResult(1), CancellationToken.None);
        await calls.RunAsync("second", null, _ => Task.FromResult(2), CancellationToken.None);

        Lines().Select(line => line.GetProperty("requestId").GetString()).Should().OnlyHaveUniqueItems().And.HaveCount(2);
    }

    public static TheoryData<object, string> FailedResults => new()
    {
        { new StringCoded(false, "TargetDeniedByPolicy"), "TargetDeniedByPolicy" },
        { new LaunchResult(false, ErrorMessage: "not found", ErrorCode: "ExecutableNotFound"), "ExecutableNotFound" },
        { new ClickResult(false, 1, 2, ErrorCode: InputErrorCode.TargetOccluded), "TargetOccluded" }
    };

    [Theory]
    [MemberData(nameof(FailedResults))]
    public async Task AResultThatSaysSuccessFalse_IsAnError_WithItsErrorCode(object failed, string errorCode)
    {
        var result = await Calls().RunAsync("element_action", null, _ => Task.FromResult(failed), CancellationToken.None);

        result.Should().BeSameAs(failed, "the caller gets the result as the service returned it");
        var line = Line();
        line.GetProperty("outcome").GetString().Should().Be(AuditOutcome.Error);
        ErrorCode(line).Should().Be(errorCode);
        RawLine().Should().NotContain("not found", "the result's text is never recorded");
    }

    [Fact]
    public async Task AnEnumErrorCodeOfNone_IsNotRecorded()
    {
        await Calls().RunAsync("mouse_click", null, _ => Task.FromResult(new ClickResult(false, 1, 2)), CancellationToken.None);

        var line = Line();
        line.GetProperty("outcome").GetString().Should().Be(AuditOutcome.Error);
        ErrorCode(line).Should().BeNull();
    }

    [Fact]
    public async Task AResultWithoutSuccess_IsOk_UnlessTheOutcomeFunctionSaysOtherwise()
    {
        // Arrange - EnsureForeground's outcome has no Success: whether the window is in front says it
        var notInFront = new FocusOutcome { Target = 4660, IsForeground = false };
        var calls = Calls();

        // Act
        await calls.RunAsync("focus_window", null, _ => Task.FromResult(notInFront), CancellationToken.None);
        await calls.RunAsync("focus_window", null, _ => Task.FromResult(notInFront), CancellationToken.None,
            outcome: focused => new EngineCallOutcome(focused.IsForeground, focused.IsForeground ? null : "NotInFront"));
        await calls.RunAsync("focus_window", null, _ => Task.FromResult(new StringCoded(false, "Ignored")), CancellationToken.None,
            outcome: _ => new EngineCallOutcome(true, "Ignored"));

        // Assert
        var lines = Lines().OrderBy(line => line.GetProperty("requestId").GetString()!.Length)
            .ThenBy(line => line.GetProperty("requestId").GetString(), StringComparer.Ordinal).ToList();
        lines.Should().HaveCount(3);
        lines[0].GetProperty("outcome").GetString().Should().Be(AuditOutcome.Ok);
        lines[1].GetProperty("outcome").GetString().Should().Be(AuditOutcome.Error);
        ErrorCode(lines[1]).Should().Be("NotInFront");
        lines[2].GetProperty("outcome").GetString().Should().Be(AuditOutcome.Ok, "the outcome function wins over the result's Success");
        ErrorCode(lines[2]).Should().BeNull("a call that succeeded has no errorCode");
    }

    [Fact]
    public async Task AToolErrorException_IsRecordedWithItsCode_AndRethrown()
    {
        var refusal = new ToolErrorException("TargetDeniedByPolicy", "The user does not allow it.");

        var act = () => Calls().RunAsync<int>("close_window", null, _ => throw refusal, CancellationToken.None);

        (await act.Should().ThrowAsync<ToolErrorException>()).Which.Should().BeSameAs(refusal);
        var line = Line();
        line.GetProperty("outcome").GetString().Should().Be(AuditOutcome.Error);
        ErrorCode(line).Should().Be("TargetDeniedByPolicy");
    }

    [Fact]
    public async Task AnyOtherException_IsRecordedAsUnhandledException_AndRethrownUnchanged()
    {
        var failure = new InvalidOperationException("broke");

        var act = () => Calls().RunAsync<int>("launch_application", null, _ => throw failure, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        var line = Line();
        line.GetProperty("outcome").GetString().Should().Be(AuditOutcome.Error);
        ErrorCode(line).Should().Be(ToolErrorReporting.ErrorCode);
        _logs.Entries.Should().Contain(e => e.Category == ToolErrorReporting.CallLoggerCategory &&
                                            e.Message.EndsWith(": unhandled System.InvalidOperationException"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExceptionsMessage_NeverReachesTheLine(bool toolError)
    {
        const string secret = "hunter2 is my password";
        Exception failure = toolError ? new ToolErrorException("InvalidArguments", secret) : new ArgumentException(secret);

        var act = () => Calls().RunAsync<int>("type_text", new { textLength = 22 }, _ => throw failure, CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
        RawLine().Should().NotContain("hunter2");
        _logs.Entries.Should().NotContain(e => e.Message.Contains("hunter2"), "the call log names the outcome, never the message");
    }

    [Fact]
    public async Task ACancelledCall_IsRecordedAsCancelled()
    {
        using var cancellation = new CancellationTokenSource();

        var act = () => Calls().RunAsync<int>("type_text", null, token =>
        {
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(0);
        }, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        var line = Line();
        line.GetProperty("outcome").GetString().Should().Be(AuditOutcome.Cancelled);
        ErrorCode(line).Should().BeNull();
    }

    [Fact]
    public async Task Arguments_KeepNumbersAndNamedStrings_AndOnlyTheLengthOfOtherStrings()
    {
        // Act
        await Calls().RunAsync("type_text", new
        {
            text = "hunter2 is my password",
            processName = "notepad",
            executable = "https://hooks.example.com/reset?token=secret",
            delayMs = 20,
            pressEnter = true,
            keys = new[] { "ctrl", "s" },
            placement = new { snap = "left" }
        }, _ => Task.FromResult(0), CancellationToken.None);

        // Assert
        var args = Line().GetProperty("args");
        args.GetProperty("textLength").GetInt32().Should().Be(22);
        args.GetProperty("processName").GetString().Should().Be("notepad");
        args.GetProperty("executable").GetString().Should().Be("https://hooks.example.com");
        args.GetProperty("delayMs").GetInt32().Should().Be(20);
        args.GetProperty("pressEnter").GetBoolean().Should().BeTrue();
        args.GetProperty("keysCount").GetInt32().Should().Be(2);
        args.TryGetProperty("placement", out _).Should().BeFalse("objects are left out");
        RawLine().Should().NotContain("hunter2").And.NotContain("secret");
    }

    [Fact]
    public async Task AnArgumentWhoseNameIsNoIdentifier_IsOnlyCounted()
    {
        var arguments = new Dictionary<string, object> { ["my secret name"] = 1, ["count"] = 2 };

        await Calls().RunAsync("press_keys", arguments, _ => Task.FromResult(0), CancellationToken.None);

        var args = Line().GetProperty("args");
        args.GetProperty("count").GetInt32().Should().Be(2);
        args.GetProperty(AuditRecord.UnknownArgumentsCount).GetInt32().Should().Be(1);
        RawLine().Should().NotContain("my secret name");
    }

    [Fact]
    public async Task AWindowHandleArgument_IsTheTarget()
    {
        // Arrange - the window as the audit log reads it before the call, given as the nint the services take
        var windows = new Mock<INativeWindowWrapper>();
        windows.Setup(w => w.IsWindow(4660)).Returns(true);
        windows.Setup(w => w.GetWindowText(4660)).Returns("notes.txt - Notepad");
        windows.Setup(w => w.GetWindowThreadProcessId(4660)).Returns(42u);
        windows.Setup(w => w.GetProcessName(42u)).Returns("notepad");
        var log = new AuditLog(AuditLogOptions.ForFolder(_folder), windows.Object);

        // Act
        await Calls(audit: log).RunAsync("focus_window", new { windowHandle = (nint)4660 }, _ => Task.FromResult(true),
            CancellationToken.None);

        // Assert
        log.WaitForPendingLines(Timeout).Should().BeTrue();
        var target = Line().GetProperty("target");
        target.GetProperty("handle").GetInt64().Should().Be(4660);
        target.GetProperty("title").GetString().Should().Be("notes.txt - Notepad");
        target.GetProperty("process").GetString().Should().Be("notepad");
        target.GetProperty("processId").GetInt32().Should().Be(42);
    }

    [Fact]
    public async Task UnserialisableArguments_DoNotFailTheCall_AndAreRecordedAsNone()
    {
        var result = await Calls().RunAsync("element_action", new Unserialisable(), _ => Task.FromResult(7), CancellationToken.None);

        result.Should().Be(7);
        var line = Line();
        line.GetProperty("outcome").GetString().Should().Be(AuditOutcome.Ok);
        line.TryGetProperty("args", out _).Should().BeFalse();
        _logs.Entries.Should().ContainSingle(e => e.Category == EngineCalls.LoggerCategory && e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("element_action").And.NotContain("hunter2");
    }

    [Fact]
    public async Task HoldInputGate_HoldsTheGateWhileTheCallRuns_AndReleasesIt()
    {
        // Arrange
        var flow = InputGate.TagFlow();
        var heldDuringTheCall = false;

        // Act
        await Calls().RunAsync("focus_window", null, _ =>
        {
            heldDuringTheCall = InputGate.IsHeldBy(flow);
            return Task.FromResult(true);
        }, CancellationToken.None, holdInputGate: true).WaitAsync(TimeSpan.FromSeconds(60));

        // Assert - released, and the lease did not stay on the caller's flow
        heldDuringTheCall.Should().BeTrue();
        InputGate.IsHeldBy(flow).Should().BeFalse();
        InputGate.HeldByThisFlow().Should().BeFalse();
        var next = Task.Run(() => InputGate.Enter().Dispose());
        (await Task.WhenAny(next, Task.Delay(TimeSpan.FromSeconds(60))) == next).Should().BeTrue("an input call can take the gate again");
    }

    [Fact]
    public async Task HoldInputGate_ACallInsideThatTakesTheGate_Passes()
    {
        // Arrange - a service that takes the gate itself (as ElementActionService and InputSimulationService do), and a nested call
        var calls = Calls();
        IDisposable? inner = null;
        var nested = false;

        // Act
        await calls.RunAsync("element_action", null, async token =>
        {
            inner = await InputGate.TryEnterAsync(TimeSpan.FromSeconds(1), token);
            inner?.Dispose();
            nested = await calls.RunAsync("focus_window", null, _ => Task.FromResult(true), token, holdInputGate: true)
                .WaitAsync(TimeSpan.FromSeconds(5), token);
            return 0;
        }, CancellationToken.None, holdInputGate: true).WaitAsync(TimeSpan.FromSeconds(60));

        // Assert
        inner.Should().NotBeNull("the service passes the gate the call holds");
        nested.Should().BeTrue("a nested call with holdInputGate takes nothing more");
        Lines().Should().HaveCount(2).And.OnlyContain(line => line.GetProperty("outcome").GetString() == AuditOutcome.Ok);
    }

    [Fact]
    public async Task HoldInputGate_WhilePaused_ThrowsPausedByUser_RunsNothing_AndIsAudited()
    {
        // Arrange - the user pressed the pause hotkey
        var session = new InputSession(new FakeInputWrapper());
        session.Pause(InputControlSources.Hotkey);
        var ran = false;

        // Act
        var act = () => Calls(session).RunAsync("focus_window", new { windowHandle = 4660 }, _ =>
        {
            ran = true;
            return Task.FromResult(true);
        }, CancellationToken.None, holdInputGate: true);

        // Assert
        (await act.Should().ThrowAsync<ToolErrorException>()).Which.ErrorCode.Should().Be("PausedByUser");
        ran.Should().BeFalse();
        var line = Line();
        line.GetProperty("outcome").GetString().Should().Be(AuditOutcome.Error);
        ErrorCode(line).Should().Be("PausedByUser");
        line.GetProperty("target").GetProperty("handle").GetInt64().Should().Be(4660);
    }

    [Fact]
    public async Task HoldInputGate_WhenTheGateIsBusy_ThrowsInputBusy()
    {
        // Arrange - another call holds the gate and does not let go; released even when the test fails first
        var ran = false;
        using var gate = InputGate.Enter();

        // Act
        var act = () => Calls(gateWaitTimeout: TimeSpan.FromMilliseconds(100)).RunAsync("launch_application", null, _ =>
        {
            ran = true;
            return Task.FromResult(true);
        }, CancellationToken.None, holdInputGate: true).WaitAsync(Timeout);

        // Assert
        (await act.Should().ThrowAsync<ToolErrorException>()).Which.ErrorCode.Should().Be("InputBusy");
        ran.Should().BeFalse();
        ErrorCode(Line()).Should().Be("InputBusy");
    }

    [Fact]
    public async Task WithoutHoldInputGate_TheGateIsNotTaken()
    {
        var flow = InputGate.TagFlow();
        var held = true;

        await Calls().RunAsync("focus_window", null, _ =>
        {
            held = InputGate.IsHeldBy(flow) || InputGate.HeldByThisFlow();
            return Task.FromResult(true);
        }, CancellationToken.None);

        held.Should().BeFalse();
    }

    [Theory]
    [InlineData("begin")]
    [InlineData("end")]
    [InlineData("endFaults")]
    public async Task AnAuditLogThatThrows_NeverBreaksTheCall(string failure)
    {
        // Arrange - an IAuditLog that breaks its contract (AuditLog itself never throws)
        var audit = new Mock<IAuditLog>();
        var begin = audit.Setup(a => a.Begin(It.IsAny<string>(), It.IsAny<IEnumerable<KeyValuePair<string, JsonElement>>?>(),
            It.IsAny<string?>(), It.IsAny<JsonElement?>()));
        if (failure == "begin")
        {
            begin.Throws(new IOException("begin broke"));
        }
        else
        {
            begin.Returns(new AuditCall("focus_window", new Dictionary<string, JsonElement>(), null, DateTimeOffset.Now, 0,
                new Dictionary<long, AuditTarget>(), new Dictionary<int, string?>()));
            var end = audit.Setup(a => a.EndAsync(It.IsAny<AuditCall>(), It.IsAny<CallToolResult?>(), It.IsAny<string>()));
            if (failure == "end")
            {
                end.Throws(new IOException("end broke"));
            }
            else
            {
                end.Returns(Task.FromException(new IOException("end broke")));
            }
        }

        // Act
        var result = await Calls(audit: audit.Object).RunAsync("focus_window", null, _ => Task.FromResult(42), CancellationToken.None);

        // Assert
        result.Should().Be(42);
        var warning = _logs.Entries.Where(e => e.Level == LogLevel.Warning && e.Exception is IOException).Should().ContainSingle().Which;
        warning.Category.Should().Be(EngineCalls.LoggerCategory);
        warning.Message.Should().Contain("focus_window").And.Contain("audit");
    }

    [Fact]
    public async Task TheRecord_IsStartedAsADirectCall()
    {
        // The line's via comes from the record the log started: a log of the embedder's own sees it too
        var audit = new Mock<IAuditLog>();
        audit.Setup(a => a.Begin(It.IsAny<string>(), It.IsAny<IEnumerable<KeyValuePair<string, JsonElement>>?>(),
                It.IsAny<string?>(), It.IsAny<JsonElement?>()))
            .Returns(new AuditCall("focus_window", new Dictionary<string, JsonElement>(), null, DateTimeOffset.Now, 0,
                new Dictionary<long, AuditTarget>(), new Dictionary<int, string?>()));
        AuditCall? ended = null;
        audit.Setup(a => a.EndAsync(It.IsAny<AuditCall>(), It.IsAny<CallToolResult?>(), It.IsAny<string>()))
            .Callback((AuditCall call, CallToolResult? _, string _) => ended = call)
            .Returns(Task.CompletedTask);

        await Calls(audit: audit.Object).RunAsync("focus_window", null, _ => Task.FromResult(true), CancellationToken.None);

        ended.Should().NotBeNull();
        ended!.Via.Should().Be(AuditVia.Direct);
    }

    [Theory]
    [InlineData("")]
    [InlineData("type text")]
    [InlineData("focus-window")]
    [InlineData("fokus_vindu_å")]
    public async Task AnOperationThatIsNoIdentifier_Throws(string operation)
    {
        var ran = false;

        var act = () => Calls().RunAsync(operation, null, _ =>
        {
            ran = true;
            return Task.FromResult(0);
        }, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("operation");
        ran.Should().BeFalse();
        Lines().Should().BeEmpty();
    }

    [Fact]
    public async Task AnOperationOf65Characters_Throws()
    {
        var act = () => Calls().RunAsync(new string('a', 65), null, _ => Task.FromResult(0), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }
}
