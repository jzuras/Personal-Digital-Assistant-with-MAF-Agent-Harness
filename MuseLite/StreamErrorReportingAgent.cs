using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace MuseLite.AgenticUI;

/// <summary>
/// Surfaces the real cause of a streaming agent failure and raises an alertable, owner-notifying signal.
/// The AG-UI hosting layer catches an exception thrown while streaming the agent response, converts it to
/// a generic client-side error (RUN_ERROR / "An error occurred while streaming the agent response"), and
/// does not log the underlying cause on the server. Wrapping the base agent from the inside, this catches
/// the real exception first — on a genuine failure it logs it at Error (EventId <c>AgentRunFailed</c> =
/// 2001) and sends a best-effort notification email to the owner — then rethrows so behavior is otherwise
/// unchanged. A run cancelled by a user Stop or host shutdown is not a failure: it is neither logged as an
/// error nor notified. The failure path fires on EVERY run surface (local UI, Portal Playground, scheduled
/// Routine) because none of them show the server-side cause: an unattended Routine has nobody watching, and
/// the Playground renders only plain output. A separate opt-in Debug line surfaces any
/// <see cref="ErrorContent"/> that arrives as a normal update (raise this category to <c>Debug</c> in the
/// Logging configuration, e.g. <c>"MuseLite.AgenticUI": "Debug"</c>).
/// </summary>
internal sealed class StreamErrorReportingAgent : DelegatingAIAgent
{
    /// <summary>Stable EventId for a run that failed while streaming — the signal to alert/notify on.</summary>
    /// <remarks>EventId 20xx range (agent run / streaming) — see the EventId-range registry in <c>EmailTools</c>.</remarks>
    private static EventId AgentRunFailedEventId { get; } = new(2001, "AgentRunFailed");

    private ILogger Logger { get; }

    private EmailTools Email { get; }

    public StreamErrorReportingAgent(AIAgent innerAgent, ILogger<StreamErrorReportingAgent> logger, EmailTools email)
        : base(innerAgent)
    {
        ArgumentNullException.ThrowIfNull(email);
        this.Logger = logger;
        this.Email = email;
    }

    protected override Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return this.RunStreamingAsync(messages, session, options, cancellationToken).ToAgentResponseAsync(cancellationToken);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability",
        "CA1508:Avoid dead conditional code",
        Justification = "False positive: CA1508's dataflow does not model the finally being entered via the "
            + "exception path. 'faulted' is set true in the catch before it rethrows, so 'faulted is true' is "
            + "reachable on the exceptional unwind. A catch around the yield loop is illegal (CS1626), so the "
            + "flag + finally is the required structure.")]
    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IAsyncEnumerator<AgentResponseUpdate> enumerator =
            this.InnerAgent.RunStreamingAsync(messages, session, options, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);

        // Tracks whether we are unwinding via an exception, so the finally only SWALLOWS a disposal failure
        // when there is an original exception to protect — a clean exit lets a genuine disposal error surface.
        bool faulted = false;
        try
        {
            while (true)
            {
                AgentResponseUpdate update;
                try
                {
                    if (await enumerator.MoveNextAsync().ConfigureAwait(false) is false)
                    {
                        break;
                    }

                    update = enumerator.Current;
                }
                // S2139: deliberately log-then-rethrow — surface the real cause on the server (which the
                // AG-UI host otherwise swallows into a generic error) and notify the owner, while leaving the
                // exception itself unchanged. A user Stop / host shutdown cancels via the run token and is NOT
                // a failure, so it is rethrown early without logging or notifying. CA1848: LoggerMessage
                // delegates are over-engineering for a once-per-failure error path.
#pragma warning disable S2139
                catch (Exception ex)
                {
                    faulted = true;
                    if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested is true)
                    {
                        throw;
                    }

#pragma warning disable CA1848
                    this.Logger.LogError(AgentRunFailedEventId, ex, "Agent run failed while streaming the response (surfaced before the AG-UI host swallows it into a generic error).");
#pragma warning restore CA1848
                    await this.Email.TryNotifyOwnerAsync("MuseLite agent run FAILED", BuildFailureBody(ex), this.Logger).ConfigureAwait(false);
                    throw;
                }
#pragma warning restore S2139

                if (this.Logger.IsEnabled(LogLevel.Debug) is true)
                {
                    foreach (ErrorContent error in update.Contents.OfType<ErrorContent>())
                    {
#pragma warning disable CA1848
                        this.Logger.LogDebug(
                            "Agent returned ErrorContent: code={Code} message={Message}",
                            error.ErrorCode,
                            error.Message);
#pragma warning restore CA1848
                    }
                }

                yield return update;
            }
        }
        finally
        {
            if (faulted is true)
            {
                // An exception is already propagating; a throw from DisposeAsync here would REPLACE it (CLR
                // finally semantics), masking the already-logged/notified cause. Swallow a disposal failure.
#pragma warning disable CA1031
                try
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception disposeError)
                {
#pragma warning disable CA1848
                    this.Logger.LogDebug(disposeError, "Error disposing the agent stream enumerator after a run failure (suppressed so it cannot mask the original run error).");
#pragma warning restore CA1848
                }
#pragma warning restore CA1031
            }
            else
            {
                // Clean exit — no exception to mask, so let a genuine disposal failure surface normally.
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Builds the plain-text notification body for a failed run: a short note on the surfaces this covers,
    /// followed by the formatted exception detail.
    /// </summary>
    /// <param name="error">The run failure.</param>
    /// <returns>The notification body.</returns>
    private static string BuildFailureBody(Exception error)
    {
        return "A MuseLite agent run failed while streaming its response.\n\n"
            + "This fires on every run surface (local UI, Portal Playground, scheduled Routine). "
            + "For an unattended Routine this email is the only signal, and the Playground shows only "
            + "plain output, so neither surfaces the cause below.\n\n"
            + EmailTools.DescribeError(error);
    }
}
