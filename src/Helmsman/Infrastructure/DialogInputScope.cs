using Helmsman.Models;

namespace Helmsman.Infrastructure;

/// <summary>
/// The dialogs that got the input of the steps of the run_steps run on this flow (roadmap M7.13). type_text, send_keys
/// and press_keys leave a dialog of the target's application in front and send their input to it (roadmap M7.11); their
/// results say so in a warning and in receivingWindow, which the run reads only as text. They note the dialog here, so the
/// run's own observe knows that its window is not where the input went. run_steps enters the scope around its steps;
/// outside a run (a direct call, a unit test that calls a tool) noting does nothing.
/// </summary>
/// <remarks>
/// The scope is an <see cref="AsyncLocal{T}"/>, as <see cref="AuditScope"/> is: it flows into the steps, which the run
/// calls and awaits on its own flow (<see cref="McpStepDispatcher"/>), and never into another call.
/// </remarks>
internal static class DialogInputScope
{
    private static readonly AsyncLocal<Log?> Current = new();

    /// <summary>
    /// Starts a log for this flow and everything it awaits or starts from now on. Synchronous on purpose: the run calls it
    /// on its own flow, since a value set inside an awaited method does not flow back to its caller.
    /// </summary>
    public static Log Enter()
    {
        var log = new Log();
        Current.Value = log;
        return log;
    }

    /// <summary>
    /// Notes <paramref name="dialog"/> as a dialog that got a step's input instead of the step's window, for the run on
    /// this flow, if any.
    /// </summary>
    public static void Note(WindowSummary? dialog)
    {
        if (dialog != null)
        {
            Current.Value?.Add(dialog);
        }
    }

    /// <summary>The dialogs noted during one run. A step that outlives its run may still note one, so it is locked.</summary>
    public sealed class Log
    {
        private readonly List<WindowSummary> _dialogs = [];

        /// <summary>The dialogs that got input, each once, the one that got it last at the end.</summary>
        public IReadOnlyList<WindowSummary> Dialogs
        {
            get
            {
                lock (_dialogs)
                {
                    return [.. _dialogs];
                }
            }
        }

        internal void Add(WindowSummary dialog)
        {
            lock (_dialogs)
            {
                _dialogs.RemoveAll(d => d.Handle == dialog.Handle);
                _dialogs.Add(dialog);
            }
        }
    }
}
