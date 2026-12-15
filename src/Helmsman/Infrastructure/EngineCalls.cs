using System.Collections.Concurrent;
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
/// The other MCP filters stay MCP-only: a direct call gets no refusal of undeclared arguments and no error result. Its result
/// and its exceptions reach the caller unchanged.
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
    /// service call (element_action, type_text, press_keys, mouse_click, focus_window, launch_application), so that tool's
    /// redaction rules apply.
    /// </param>
    /// <param name="arguments">
    /// An object or dictionary whose properties are summarised as a tool's arguments are: numbers and booleans kept, strings
    /// kept only under <see cref="AuditRecord.NamedStringArguments"/> (<c>executable</c> as a program path, or a URL's scheme
    /// and host) and otherwise as their length, arrays as their count, objects left out; a property whose name is no identifier
    /// is only counted. <c>windowHandle</c>, <c>handle</c>, <c>window.handle</c>, <c>processId</c> and <c>executable</c> name
    /// the target, read before the call. Pass text under <c>text</c> or <c>value</c>, or only its length: a string under a
    /// kept name goes to the file as it is. Null: no arguments. Arguments that cannot be serialised are recorded as none, with
    /// a warning; the call still runs.
    /// </param>
    /// <param name="call">The call; it gets <paramref name="cancellationToken"/>.</param>
    /// <param name="cancellationToken">Cancels the wait for the gate, and is handed to the call.</param>
    /// <param name="holdInputGate">
    /// True for a call that changes which window is in front, or starts a program, through a service that does not take the
    /// gate itself (IForegroundService, IApplicationLauncher, the window services). The gate is held through a lease bound to
    /// the call, so a service inside that takes the gate passes; a call already inside a gate it holds (a nested RunAsync)
    /// takes nothing more. Refused with a <see cref="ToolErrorException"/>: PausedByUser while the user has paused input, or
    /// InputBusy when another call holds the gate for 30 seconds. Nothing is done then, and the refusal is audited.
    /// </param>
    /// <param name="outcome">
    /// Reads success and errorCode from the result. Null: the result's public Success and ErrorCode properties are read (a
    /// string, or an enum's name; a null code, or an enum value named None, is no code), and a result without Success counts
    /// as ok.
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
/// is, and a warning in <see cref="LoggerCategory"/> says so.</para>
/// <para>Each call also writes one Information line in <see cref="ToolErrorReporting.CallLoggerCategory"/>, as the call log of
/// a tool call does, with the operation, the request id, the duration and the outcome; never an argument or a result.</para>
/// </remarks>
public sealed class EngineCalls : IEngineCalls
{
    /// <summary>The prefix of a direct call's request id: direct-1, direct-2, and so on, counted per process.</summary>
    public const string RequestIdPrefix = "direct-";

    /// <summary>The log category of the warnings: an audit log that failed, arguments that could not be serialised.</summary>
    public static string LoggerCategory { get; } = typeof(EngineCalls).FullName!;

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
    /// How long a call with holdInputGate waits for the gate before InputBusy; default
    /// <see cref="InputGateToolFilter.GateWaitTimeout"/>. Tests pass a short one.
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

        // The targets are read now, before the call can close or change them
        var audited = AuditedCall.Begin(operation,
            () => _audit.Begin(operation, values, requestId, schema) is { } begun ? begun with { Via = AuditVia.Direct } : null,
            _warnings);
        try
        {
            var (result, ended) = await AuditedCall.RunAsync(
                _audit,
                audited,
                () => RunInsideAsync(call, holdInputGate, outcome, cancellationToken),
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
    /// The audited part of a call: the wait for the gate (with <paramref name="holdInputGate"/>), so a refusal is recorded as
    /// the gate filter's refusals are, the call, and its outcome.
    /// </summary>
    private async ValueTask<(T Result, EngineCallOutcome Outcome)> RunInsideAsync<T>(
        Func<CancellationToken, Task<T>> call, bool holdInputGate, Func<T, EngineCallOutcome>? outcome, CancellationToken cancellationToken)
    {
        // The gate is reentrant only through the lease that holds it: a call inside a gate this flow holds (a nested RunAsync)
        // takes nothing more, and waiting for the gate here would wait for its own caller
        var lease = holdInputGate && !InputGate.HeldByThisFlow()
            ? await InputGateToolFilter.HoldAsync(_session, cancellationToken, _gateWaitTimeout).ConfigureAwait(false)
            : null;

        T result;
        using (lease)
        {
            // On this flow, so the call and everything it awaits or starts pass the gate it holds (the services that take the
            // gate themselves), and nothing else does
            lease?.Bind();
            result = await call(cancellationToken).ConfigureAwait(false);
        }

        return (result, outcome != null ? outcome(result) : OutcomeOf(result));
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
    /// The outcome the result's public Success and ErrorCode properties say: ok without Success, or when it is not false;
    /// otherwise error, with the code when it is a string or an enum's name other than None.
    /// </summary>
    private static EngineCallOutcome OutcomeOf(object? result)
    {
        if (result == null)
        {
            return new EngineCallOutcome(true);
        }

        var shape = Shapes.GetOrAdd(result.GetType(), ResultShape.Of);
        if (shape.Success?.GetValue(result) is not false)
        {
            return new EngineCallOutcome(true);
        }

        var code = shape.ErrorCode?.GetValue(result) switch
        {
            string text => text,
            Enum value => Enum.GetName(value.GetType(), value) is { } name && name != "None" ? name : null,
            _ => null
        };
        return new EngineCallOutcome(false, code);
    }

    /// <summary>
    /// The arguments as the audit log takes a tool call's, and a schema that declares each one as the JSON type it has, so its
    /// numbers and booleans are kept (strings still follow the log's default-deny rules). A name that is no identifier is not
    /// declared, so it is only counted. Arguments that cannot be serialised, or are no object, are none, with a warning.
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
                declared[property.Name] = new JsonObject { ["type"] = JsonTypeOf(property.Value.ValueKind) };
            }
        }

        return (values, JsonSerializer.SerializeToElement(new JsonObject { ["properties"] = declared }));
    }

    private static string JsonTypeOf(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.String => "string",
        JsonValueKind.Array => "array",
        JsonValueKind.Object => "object",
        _ => "null"
    };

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
