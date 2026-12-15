using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Helmsman.Services.Interfaces;

namespace Helmsman.Infrastructure;

/// <summary>
/// The audited region of one call (roadmap M2.17), shared by the MCP audit filter (<see cref="AuditLogToolFilter"/>) and an
/// embedding app's direct calls (<see cref="EngineCalls"/>), so that both write their line the same way: the record is started
/// before the call (its targets are read then), the call runs under <see cref="AuditScope"/>, and the record is finished with
/// how the call ended.
/// </summary>
/// <remarks>
/// An audit log that breaks its contract never breaks or fails the call: a record that cannot be started leaves the call
/// unaudited, a line that cannot be written leaves the call's result as it is, and each is logged as a warning with the
/// exception, so that a call that went unaudited leaves a trace. The call waits for its line at most
/// <see cref="Services.AuditLog.MaxCallDelay"/>, without a thread.
/// </remarks>
internal static class AuditedCall
{
    /// <summary>
    /// Starts the record through <paramref name="begin"/>; null (the call runs unaudited, with a warning through
    /// <paramref name="logger"/>) if it throws. Null too when <paramref name="begin"/> returns null.
    /// </summary>
    internal static AuditCall? Begin(string tool, Func<AuditCall?> begin, Func<ILogger?> logger)
    {
        try
        {
            return begin();
        }
        catch (Exception e)
        {
            // An audit log that breaks its own contract never breaks the call, but the call going unaudited is logged
            Warn(logger, log => log.LogWarning(e,
                "The audit log failed to start the record of a '{Tool}' call; the call runs unaudited", tool));
            return null;
        }
    }

    /// <summary>
    /// Runs <paramref name="next"/> as <paramref name="call"/>'s audited call and finishes its record: with what
    /// <paramref name="ended"/> makes of the result, or, when <paramref name="next"/> throws, with what <paramref name="failed"/>
    /// makes of the exception, which is then rethrown unchanged. Without a record (<paramref name="call"/> null) it only runs
    /// <paramref name="next"/>.
    /// </summary>
    /// <param name="audit">The log the record was started in.</param>
    /// <param name="call">The record, from <see cref="Begin"/>.</param>
    /// <param name="next">The call itself.</param>
    /// <param name="ended">The result body the line is built from (null: none) and the outcome, of a call that returned.</param>
    /// <param name="failed">The result body and the outcome of a call that threw.</param>
    /// <param name="logger">Creates the logger of the warnings; null, or a logger that fails, leaves them out.</param>
    internal static async ValueTask<TResult> RunAsync<TResult>(
        IAuditLog audit,
        AuditCall? call,
        Func<ValueTask<TResult>> next,
        Func<TResult, (CallToolResult? Result, string Outcome)> ended,
        Func<Exception, (CallToolResult? Result, string Outcome)> failed,
        Func<ILogger?> logger)
    {
        if (call == null)
        {
            return await next().ConfigureAwait(false);
        }

        TResult result;
        try
        {
            // The call notes the windows it learns of while it runs (a selector's, close_application's) in this record
            using (AuditScope.Enter(call))
            {
                result = await next().ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            var (failure, outcome) = failed(e);
            await EndAsync(audit, call, failure, outcome, logger).ConfigureAwait(false);
            throw;
        }

        var (body, ending) = ended(result);
        await EndAsync(audit, call, body, ending, logger).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Finishes the record. The log bounds its own wait; this also bounds a log that breaks its contract, so that a call
    /// waits for its line at most <see cref="Services.AuditLog.MaxCallDelay"/>, without a thread.
    /// </summary>
    internal static async Task EndAsync(IAuditLog audit, AuditCall call, CallToolResult? result, string outcome, Func<ILogger?> logger)
    {
        try
        {
            await audit.EndAsync(call, result, outcome).WaitAsync(Services.AuditLog.MaxCallDelay).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // As in Begin: the result goes back as it is, and the line that may be missing is logged
            Warn(logger, log => log.LogWarning(e,
                "The audit log failed to write the line of a '{Tool}' call, or did not finish it in time; the call's result goes " +
                "back as it is", call.Tool));
        }
    }

    /// <summary>
    /// Writes a warning through the logger <paramref name="logger"/> creates. Never throws: a logger that fails is ignored, as
    /// a failing audit log is.
    /// </summary>
    internal static void Warn(Func<ILogger?> logger, Action<ILogger> warn)
    {
        try
        {
            if (logger() is { } log)
            {
                warn(log);
            }
        }
        catch (Exception)
        {
            // Nowhere left to report it
        }
    }
}
