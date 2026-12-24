using MuseLite.DurableContext;

namespace MuseLite;

/// <summary>
/// Decorates an <see cref="ISnapshotStore"/> to raise a best-effort owner notification when a durable
/// snapshot WRITE fails, then rethrows. A write failure means a completed turn was not persisted (silent
/// durable-memory loss), and it surfaces through the host's session-save path — OUTSIDE the agent
/// streaming path that <see cref="AgenticUI.StreamErrorReportingAgent"/> guards — so without this it goes
/// unreported. Reads and archives pass straight through: a read returning stale/none is handled upstream,
/// and an archive runs only on an attended reset, which surfaces its own failure to the caller.
/// <para>
/// VERIFIED (2026-12-10, MAF 1.28.0 Hosting.AGUI.AspNetCore): the AG-UI host persists the session via its
/// internal <c>SaveSessionAfterStreamingAsync</c> wrapper — i.e. AFTER the agent's streaming enumeration
/// completes — and this snapshot store is reached only through <see cref="MyAgentSessionStore"/>'s save
/// (the chat-history provider is in-memory and never writes here). So a snapshot-write failure cannot
/// occur inside the agent run, and this "durable save FAILED" notice can never double-fire with
/// <see cref="AgenticUI.StreamErrorReportingAgent"/>'s in-stream "agent run FAILED" for a single cause. This
/// was raised as a code-review question and is settled — do not re-surface it.
/// </para>
/// </summary>
internal sealed class NotifyingSnapshotStore : ISnapshotStore
{
    /// <summary>Stable EventId for a durable snapshot write that failed — the signal to alert/notify on.</summary>
    /// <remarks>EventId 30xx range (durable snapshot) — see the EventId-range registry in <c>EmailTools</c>.</remarks>
    private static EventId SaveFailedEventId { get; } = new(3001, "DurableSnapshotSaveFailed");

    private ISnapshotStore Inner { get; }

    private EmailTools Email { get; }

    private ILogger Logger { get; }

    /// <summary>
    /// Initializes the decorator.
    /// </summary>
    /// <param name="inner">The real snapshot store the operations delegate to.</param>
    /// <param name="email">The owner-notification sender.</param>
    /// <param name="logger">Sink for the save-failure diagnostic.</param>
    public NotifyingSnapshotStore(ISnapshotStore inner, EmailTools email, ILogger<NotifyingSnapshotStore> logger)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(logger);
        this.Inner = inner;
        this.Email = email;
        this.Logger = logger;
    }

    /// <inheritdoc/>
    public ValueTask<string?> ReadAsync(CancellationToken cancellationToken = default) =>
        this.Inner.ReadAsync(cancellationToken);

    /// <inheritdoc/>
    public ValueTask ArchiveAsync(CancellationToken cancellationToken = default) =>
        this.Inner.ArchiveAsync(cancellationToken);

    /// <inheritdoc/>
    public async ValueTask WriteAsync(string snapshot, CancellationToken cancellationToken = default)
    {
        try
        {
            await this.Inner.WriteAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        // S2139: deliberately log-then-rethrow — record the cause and notify the owner, but still propagate
        // the save failure so the caller knows the turn was not persisted. CA1848: LoggerMessage delegates
        // are over-engineering for a rare error path.
#pragma warning disable S2139
        catch (Exception ex)
        {
#pragma warning disable CA1848
            this.Logger.LogError(SaveFailedEventId, ex, "Durable snapshot save failed; the last turn was not persisted.");
#pragma warning restore CA1848
            // Fire-and-forget the notification: MyAgentSessionStore calls this WriteAsync while holding its
            // single-writer gate, so awaiting the (up-to-10s) send here would stall every other save — and
            // the next turn's save — behind it under a storage outage. TryNotifyOwnerAsync never throws, so
            // the detached task is safe; rethrow immediately to release the gate and propagate the failure.
            // TRADE-OFF: the email is best-effort and may be lost if the process exits before it completes;
            // the durable record of the failure is the Error log above (EventId 3001), not the email.
            string body = "A MuseLite durable snapshot write failed, so the last completed turn was NOT "
                + "persisted - the next turn may resume from stale or empty context (silent memory loss). "
                + "This path runs outside the agent run, so it is reported only here.\n\n"
                + EmailTools.DescribeError(ex);
            _ = this.Email.TryNotifyOwnerAsync("MuseLite durable save FAILED", body, this.Logger);
            throw;
        }
#pragma warning restore S2139
    }
}
