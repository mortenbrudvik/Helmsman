using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using Helmsman.Models;
using Helmsman.Services;
using Helmsman.Services.Interfaces;

namespace Helmsman.Infrastructure;

/// <summary>
/// Runs a call of an engine service that an embedding app makes directly, not through an MCP server, as a tool call runs
/// through one: with one audit log line, and on request inside the input gate. The audit log and the input gate around the
/// tools that change which window is in front are MCP call filters, so a bare call of a service (IElementActionService,
/// IInputSimulationService, IForegroundService, IApplicationLauncher) writes no line, and the services that do not take the
/// gate themselves (IForegroundService, IApplicationLauncher, the window services) run without it.
/// </summary>
/// <remarks>
/// <para>The other MCP filters stay MCP-only: a direct call gets no refusal of undeclared arguments and no error result. Its
/// result and its exceptions reach the caller unchanged.</para>
/// <para>The call and the outcome function start on the caller's context (its SynchronizationContext, as a WPF or WinForms
/// UI thread has, or its TaskScheduler), also when the call first waited for the gate; a caller without one gets them on any
/// thread pool thread. Do not block that context on the returned task while the call may wait for the gate.</para>
/// </remarks>
public interface IEngineCalls
{
    /// <summary>
    /// Runs <paramref name="call"/> as the operation <paramref name="operation"/>: writes one audit log line for it, with
    /// <c>"via": "direct"</c> and the request id <c>direct-&lt;n&gt;</c>, and with <paramref name="holdInputGate"/> runs it
    /// inside the input gate. Returns the call's result; its exception is rethrown unchanged.
    /// </summary>
    /// <param name="operation">
    /// The line's <c>tool</c>: 1-64 ASCII letters, digits or underscores. Use the tool's name when the call is that tool's
    /// service call (element_action, type_text, press_keys, mouse_click, focus_window, launch_application), so the line reads
    /// as that tool's and its rules for strings apply (element_action's <c>name</c> is recorded as its length,
    /// <see cref="AuditRecord.ContentArguments"/>). The tool's declared parameters do not: a direct call has no input
    /// schema, so its numbers and booleans follow <paramref name="arguments"/>' rule.
    /// </param>
    /// <param name="arguments">
    /// A small anonymous object or dictionary of what the line should record (a handle, ids, sizes, a text's length), not the
    /// service's own request object: it is serialised whole before the call, so every getter in it runs, nested ones too.
    /// Its top-level values are summarised as a tool's arguments are, default-deny: a number or boolean is kept only under a
    /// name in <see cref="EngineCalls.StructuralArguments"/> (handles, ids, coordinates, sizes, counts, times, flags), and
    /// any other one is recorded as the length of its text (<c>&lt;name&gt;Length</c>), so a PIN or an amount passed as a
    /// number is never written; a string is kept only under <see cref="AuditRecord.NamedStringArguments"/>
    /// (<c>executable</c> as a program path, or a URL's scheme and host), any other as its length; an array as its count;
    /// an object is left out; a property whose name is no identifier is only counted. <c>windowHandle</c>, <c>handle</c>,
    /// <c>window.handle</c>, <c>processId</c> and <c>executable</c> name the target, read before the call. Pass text under
    /// <c>text</c> or <c>value</c>, or only its length: a string under a kept name goes to the file as it is. Null: no
    /// arguments. Arguments that cannot be serialised, or are no object, are recorded as none, with a warning; the call
    /// still runs.
    /// </param>
    /// <param name="call">
    /// The call; it gets <paramref name="cancellationToken"/>. It starts on the caller's context, also after a wait for the
    /// gate; without a SynchronizationContext it may start on any thread.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the wait for the gate, and is handed to the call. An OperationCanceledException while this token is not
    /// cancelled (a service's own timeout) is recorded as error UnhandledException, as the MCP filters record the same
    /// exception of a tool; only a cancelled token makes the outcome cancelled.
    /// </param>
    /// <param name="holdInputGate">
    /// True for a call that changes which window is in front, or starts a program, through a service that does not take the
    /// gate itself (IForegroundService, IApplicationLauncher, the window services). The gate is held through a lease bound to
    /// the call, so a service inside that takes the gate passes, and a nested RunAsync with holdInputGate takes nothing more
    /// (it still checks the pause). That holds only inside a lease (a RunAsync with holdInputGate, a run_steps step): a flow
    /// that holds the gate another way (the app's own MCP tool, which the gate filter runs inside the gate) waits for its
    /// own gate and gets InputBusy, so pass false there. Refused with a <see cref="ToolErrorException"/>: PausedByUser while
    /// the user has paused input, or InputBusy when another call holds the gate for 30 seconds. Nothing is done then, and
    /// the refusal is audited.
    /// </param>
    /// <param name="outcome">
    /// Reads success and errorCode from the result, on the caller's context as <paramref name="call"/>. Null: the result's
    /// public Success and ErrorCode properties are read. Success false is an error; a result without Success is an error
    /// when its ErrorCode is set (a non-empty string, or an enum value not named None), as IForegroundService's FocusOutcome
    /// is when the window is not in front; anything else is ok. The code is the string, or the enum value's name. If the
    /// function or a property throws, the call, which has already acted, is recorded as ok, a warning names the exception's
    /// type, and the result goes back.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="operation"/> is no identifier.</exception>
    /// <exception cref="ToolErrorException">PausedByUser or InputBusy, with <paramref name="holdInputGate"/>; or the call's own.</exception>
    Task<T> RunAsync<T>(string operation, object? arguments, Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken, bool holdInputGate = false, Func<T, EngineCallOutcome>? outcome = null);
}

/// <summary>How a direct call ended, for its audit line (<see cref="IEngineCalls.RunAsync"/>).</summary>
/// <param name="Success">False: the line's outcome is error.</param>
/// <param name="ErrorCode">
/// Why it failed, an identifier of ASCII letters and digits such as TargetDeniedByPolicy; anything else, and a code of a call
/// that succeeded, is left out.
/// </param>
public readonly record struct EngineCallOutcome(bool Success, string? ErrorCode = null);

/// <summary>
/// The engine's <see cref="IEngineCalls"/>, through the registered audit log and input session.
/// </summary>
/// <remarks>
/// <para>The line is written by the audit filter's own code (<see cref="AuditedCall"/>, <see cref="AuditRecord"/>) from a
/// result body of only success and errorCode, so a direct line has no receivingWindow and no result numbers. The call's result
/// is never serialised, and an exception's message is never recorded, only an errorCode: a <see cref="ToolErrorException"/>'s
/// own, <see cref="ToolErrorReporting.ErrorCode"/> for any other exception, and outcome cancelled when the token was
/// cancelled. An audit log that throws never breaks or fails the call: the call runs unaudited, or its result goes back as it
/// is, and a warning in <see cref="LoggerCategory"/> says so; so does an outcome that cannot be read.</para>
/// <para>Each call also writes one Information line in <see cref="ToolErrorReporting.CallLoggerCategory"/>, as the call log of
/// a tool call does, with the operation, the request id, the duration and the outcome; never an argument or a result.</para>
/// </remarks>
public sealed class EngineCalls : IEngineCalls
{
    /// <summary>The prefix of a direct call's request id: direct-1, direct-2, and so on, counted per process.</summary>
    public const string RequestIdPrefix = "direct-";

    /// <summary>
    /// The log category of the warnings: an audit log that failed, arguments that could not be serialised, an outcome that
    /// could not be read.
    /// </summary>
    public static string LoggerCategory { get; } = typeof(EngineCalls).FullName!;

    /// <summary>
    /// The argument names under which a direct call's number or boolean is kept in its line: they name a window, process,
    /// monitor or element, a position or size in pixels, a count, a time in milliseconds, or a flag of the tools. A direct
    /// call has no declared schema to check a number against, so a number or boolean under any other name (<c>value</c>,
    /// <c>text</c>, <c>amount</c>) is recorded as the length of its text, as one a tool does not declare.
    /// </summary>
    public static IReadOnlySet<string> StructuralArguments { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        // Windows, processes, monitors and elements
        "windowHandle", "handle", "toWindowHandle", "aboveHandle", "dialogHandle", "processId", "monitor", "index",
        // Positions and sizes, in pixels
        "x", "y", "fromX", "fromY", "toX", "toY", "deltaX", "deltaY", "width", "height",
        // Counts
        "count", "clickCount", "repeat", "limit", "maxResults",
        // Times, in milliseconds
        "timeoutMs", "delayMs", "waitMs", "settleMs", "holdMs", "waitTimeoutMs", "delayBetweenMs",
        // Flags
        "force", "focus", "bringToFront", "includeMinimized", "waitForWindow", "reuseExisting", "runAsAdmin", "confirm",
        "dryRun", "allowHostTarget"
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The tools' serializer options, with a window handle (nint) written as its number.</summary>
    private static readonly JsonSerializerOptions ArgumentOptions = CreateArgumentOptions();

    /// <summary>The public Success and ErrorCode properties of each result type read so far.</summary>
    private static readonly ConcurrentDictionary<Type, ResultShape> Shapes = new();

    private static long _requests;

    private readonly IAuditLog _audit;
    private readonly IInputSession _session;
    private readonly ILogger _callLog;
    private readonly Func<ILogger?> _warnings;
    private readonly TimeSpan _gateWaitTimeout;

    /// <param name="audit">The audit log the lines go to.</param>
    /// <param name="session">The input session, for the user's pause.</param>
    /// <param name="loggers">Creates the call log and the warnings; null logs nothing.</param>
    /// <param name="gateWaitTimeout">
    /// For tests, which pass a short one: how long a call with holdInputGate waits for the gate before InputBusy. The
    /// engine's registration leaves it at the default, <see cref="InputGateToolFilter.GateWaitTimeout"/>, as the gate filter
    /// waits.
    /// </param>
    public EngineCalls(IAuditLog audit, IInputSession session, ILoggerFactory? loggers = null, TimeSpan? gateWaitTimeout = null)
    {
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _callLog = loggers?.CreateLogger(ToolErrorReporting.CallLoggerCategory) ?? NullLogger.Instance;
        var warnings = loggers?.CreateLogger(LoggerCategory);
        _warnings = () => warnings;
        _gateWaitTimeout = gateWaitTimeout ?? InputGateToolFilter.GateWaitTimeout;
    }

    public async Task<T> RunAsync<T>(string operation, object? arguments, Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken, bool holdInputGate = false, Func<T, EngineCallOutcome>? outcome = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(call);
        if (!AuditRecord.IsIdentifier(operation))
        {
            throw new ArgumentException(
                "The operation names the audit line's tool: 1-64 ASCII letters, digits or underscores, such as a tool's name.",
                nameof(operation));
        }

        var started = Stopwatch.GetTimestamp();
        var requestId = RequestIdPrefix + Interlocked.Increment(ref _requests).ToString(CultureInfo.InvariantCulture);
        var (values, schema) = Summarizable(operation, arguments);

        // The targets are read now, before the call can close or change them. Nothing before the call awaits, but the wait for
        // the gate (RunInsideAsync), so the call starts on the caller's context
        var audited = AuditedCall.Begin(operation,
            () => _audit.Begin(operation, values, requestId, schema) is { } begun ? begun with { Via = AuditVia.Direct } : null,
            _warnings);
        try
        {
            var (result, ended) = await AuditedCall.RunAsync(
                _audit,
                audited,
                () => RunInsideAsync(operation, call, holdInputGate, outcome, cancellationToken),
                ran => Ended(ran.Outcome),
                exception => Failed(exception, cancellationToken),
                _warnings).ConfigureAwait(false);
            Finished(operation, requestId, started, ended.Success ? AuditOutcome.Ok : $"{AuditOutcome.Error} {Code(ended.ErrorCode) ?? "(no errorCode)"}");
            return result;
        }
        catch (Exception exception)
        {
            Finished(operation, requestId, started, exception switch
            {
                OperationCanceledException when cancellationToken.IsCancellationRequested => AuditOutcome.Cancelled,
                ToolErrorException refused => $"{AuditOutcome.Error} {Code(refused.ErrorCode) ?? "(no errorCode)"}",
                _ => $"unhandled {exception.GetType().FullName}"
            });
            throw;
        }
    }

    /// <summary>
    /// The audited part of a call: the pause check and the wait for the gate (with <paramref name="holdInputGate"/>), so a
    /// refusal is recorded as the gate filter's refusals are, the call, and its outcome. The call and the outcome function
    /// run on the caller's context: neither await before them leaves it.
    /// </summary>
    private async ValueTask<(T Result, EngineCallOutcome Outcome)> RunInsideAsync<T>(string operation,
        Func<CancellationToken, Task<T>> call, bool holdInputGate, Func<T, EngineCallOutcome>? outcome, CancellationToken cancellationToken)
    {
        InputGate.Lease? lease = null;
        if (holdInputGate)
        {
            // Also inside a gate this flow holds, as the gate filter checks the pause for a tool that passes the gate by a
            // lease (a run_steps step): IApplicationLauncher and the window services do not check it themselves
            InputGateToolFilter.ThrowIfPaused(_session);

            // The gate is reentrant only through the lease that holds it: a call inside a gate this flow holds (a nested
            // RunAsync) takes nothing more, and waiting for the gate here would wait for its own caller. Back on the caller's
            // context after the wait, as without one (a WPF call can touch its DispatcherObjects)
            if (!InputGate.HeldByThisFlow())
            {
                lease = await InputGateToolFilter.HoldAsync(_session, cancellationToken, _gateWaitTimeout).ConfigureAwait(true);
            }
        }

        T result;
        using (lease)
        {
            // On this flow, so the call and everything it awaits or starts pass the gate it holds (the services that take the
            // gate themselves), and nothing else does. The outcome function after it is the caller's code too
            lease?.Bind();
            result = await call(cancellationToken).ConfigureAwait(true);
        }

        return (result, Outcome(operation, result, outcome));
    }

    /// <summary>
    /// The outcome of a call that returned. A function or a result property that throws leaves the call ok, with a warning:
    /// the call has acted, so its result goes back.
    /// </summary>
    private EngineCallOutcome Outcome<T>(string operation, T result, Func<T, EngineCallOutcome>? outcome)
    {
        try
        {
            return outcome != null ? outcome(result) : OutcomeOf(result);
        }
        catch (Exception e)
        {
            // The exception's type only (a property's own, not reflection's wrapper): its message can quote the result
            var type = ToolErrorReporting.Unwrap(e).GetType().FullName;
            AuditedCall.Warn(_warnings, log => log.LogWarning(
                "The outcome of a direct '{Operation}' call could not be read ({ExceptionType}); its audit line records it as ok",
                operation, type));
            return new EngineCallOutcome(true);
        }
    }

    /// <summary>The body and outcome of a call that returned.</summary>
    private static (CallToolResult? Result, string Outcome) Ended(EngineCallOutcome outcome) =>
        outcome.Success
            ? (Body(true, null), AuditOutcome.Ok)
            : (Body(false, outcome.ErrorCode), AuditOutcome.Error);

    /// <summary>The body and outcome of a call that threw: its errorCode only, never its message.</summary>
    private static (CallToolResult? Result, string Outcome) Failed(Exception exception, CancellationToken cancellationToken) =>
        exception switch
        {
            OperationCanceledException when cancellationToken.IsCancellationRequested => (null, AuditOutcome.Cancelled),
            ToolErrorException refused => (Body(false, refused.ErrorCode), AuditOutcome.Error),
            _ => (Body(false, ToolErrorReporting.ErrorCode), AuditOutcome.Error)
        };

    /// <summary>A result body the line is built from, as a tool's would be: success, and errorCode when there is one.</summary>
    private static CallToolResult Body(bool success, string? errorCode)
    {
        var body = new JsonObject { [ToolOutcome.SuccessProperty] = success };
        if (errorCode != null)
        {
            body["errorCode"] = errorCode;
        }

        return new CallToolResult { IsError = !success, Content = [new TextContentBlock { Text = body.ToJsonString() }] };
    }

    /// <summary>
    /// The outcome the result's public Success and ErrorCode properties say: with Success, error when it is false; without
    /// it (FocusOutcome), error when ErrorCode is set: a non-empty string, or an enum value not named None. The code is the
    /// string or the enum value's name.
    /// </summary>
    private static EngineCallOutcome OutcomeOf(object? result)
    {
        if (result == null)
        {
            return new EngineCallOutcome(true);
        }

        var shape = Shapes.GetOrAdd(result.GetType(), ResultShape.Of);
        if (shape.Success != null)
        {
            return shape.Success.GetValue(result) is false
                ? new EngineCallOutcome(false, ErrorCodeOf(shape, result).Code)
                : new EngineCallOutcome(true);
        }

        var (set, code) = ErrorCodeOf(shape, result);
        return set ? new EngineCallOutcome(false, code) : new EngineCallOutcome(true);
    }

    /// <summary>
    /// Whether the result's ErrorCode is set (a non-empty string, or an enum value not named None), and the code: the string,
    /// or the enum value's name (null for a value without one).
    /// </summary>
    private static (bool Set, string? Code) ErrorCodeOf(ResultShape shape, object result) =>
        shape.ErrorCode?.GetValue(result) switch
        {
            string { Length: > 0 } text => (true, text),
            Enum value when Enum.GetName(value.GetType(), value) is var name && name != "None" => (true, name),
            _ => (false, null)
        };

    /// <summary>
    /// The arguments as the audit log takes a tool call's, and a schema that declares each one whose name is an identifier,
    /// so it is summarised rather than only counted: as a number or boolean only a number or boolean under one of the
    /// <see cref="StructuralArguments"/>, so it is kept, and every other one without a type, so a number or boolean there is
    /// recorded as its length, as one a tool does not declare (strings, arrays and objects follow the log's own rules). A
    /// name that is no identifier is not declared, so it is only counted. Arguments that cannot be serialised, or are no
    /// object, are none, with a warning.
    /// </summary>
    private (IReadOnlyDictionary<string, JsonElement>? Values, JsonElement? Schema) Summarizable(string operation, object? arguments)
    {
        if (arguments == null)
        {
            return (null, null);
        }

        JsonElement element;
        try
        {
            element = JsonSerializer.SerializeToElement(arguments, arguments.GetType(), ArgumentOptions);
        }
        catch (Exception e)
        {
            // The exception's type only: its message can quote what the arguments hold
            var type = e.GetType().FullName;
            AuditedCall.Warn(_warnings, log => log.LogWarning(
                "The arguments ({ArgumentsType}) of a direct '{Operation}' call could not be serialised ({ExceptionType}); its audit " +
                "line records no arguments", arguments.GetType().FullName, operation, type));
            return (null, null);
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            AuditedCall.Warn(_warnings, log => log.LogWarning(
                "The arguments ({ArgumentsType}) of a direct '{Operation}' call are no object; its audit line records no arguments",
                arguments.GetType().FullName, operation));
            return (null, null);
        }

        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var declared = new JsonObject();
        foreach (var property in element.EnumerateObject())
        {
            values[property.Name] = property.Value;
            if (AuditRecord.IsIdentifier(property.Name))
            {
                var type = !StructuralArguments.Contains(property.Name) ? null : property.Value.ValueKind switch
                {
                    JsonValueKind.Number => "number",
                    JsonValueKind.True or JsonValueKind.False => "boolean",
                    _ => null
                };
                declared[property.Name] = type == null ? new JsonObject() : new JsonObject { ["type"] = type };
            }
        }

        return (values, JsonSerializer.SerializeToElement(new JsonObject { ["properties"] = declared }));
    }

    /// <summary>An errorCode as the call log names it: a short identifier, or null.</summary>
    private static string? Code(string? errorCode) =>
        errorCode is { Length: > 0 and <= 64 } && errorCode.All(char.IsAsciiLetterOrDigit) ? errorCode : null;

    /// <summary>The call log's line for a direct call, as a tool call's. A logger that fails is ignored.</summary>
    private void Finished(string operation, string requestId, long started, string outcome)
    {
        try
        {
            _callLog.LogInformation("Direct call '{Operation}' (request {RequestId}) finished in {DurationMs} ms: {Outcome}",
                operation, requestId, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, outcome);
        }
        catch (Exception)
        {
            // The call's result goes back as it is
        }
    }

    private static JsonSerializerOptions CreateArgumentOptions()
    {
        var options = new JsonSerializerOptions(ToolJson.SerializerOptions);
        options.Converters.Add(new HandleConverter());
        options.MakeReadOnly();
        return options;
    }

    /// <summary>A window handle as its number: the serializer refuses nint, which the services' handles are.</summary>
    private sealed class HandleConverter : JsonConverter<nint>
    {
        public override nint Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => (nint)reader.GetInt64();

        public override void Write(Utf8JsonWriter writer, nint value, JsonSerializerOptions options) => writer.WriteNumberValue((long)value);
    }

    /// <summary>A result type's public Success (bool or bool?) and ErrorCode (a string or an enum) properties, if it has them.</summary>
    private sealed record ResultShape(PropertyInfo? Success, PropertyInfo? ErrorCode)
    {
        public static ResultShape Of(Type type)
        {
            var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.GetMethod!.IsPublic && p.GetIndexParameters().Length == 0)
                .ToList();
            return new ResultShape(
                properties.FirstOrDefault(p => p.Name == "Success" && (p.PropertyType == typeof(bool) || p.PropertyType == typeof(bool?))),
                properties.FirstOrDefault(p => p.Name == "ErrorCode" &&
                                               (p.PropertyType == typeof(string) || (Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType).IsEnum)));
        }
    }
}
