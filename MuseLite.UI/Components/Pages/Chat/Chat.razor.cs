using System.Text.Json;
using MuseLite.UI.Models;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.AI;

namespace MuseLite.UI.Components.Pages.Chat;

/// <summary>
/// Code-behind for the main chat page. Handles streaming responses from the AG-UI
/// agent and extracts predictive state snapshots and JSON patch deltas.
/// </summary>
/// <remarks>
/// This class is split across several partial files by responsibility, all in this folder:
/// <list type="bullet">
/// <item><c>Chat.razor.cs</c> — this core file: DI, lifecycle, shared state, disposal.</item>
/// <item><c>Chat.Connection.cs</c> — the chat warm-up probe, the reconnect loop, and manual retry.</item>
/// <item><c>Chat.Operations.cs</c> — the custom-operations probe (history/reset/remember) and history hydration.</item>
/// <item><c>Chat.Send.cs</c> — sending a turn, outbound-message building, the supersede guard.</item>
/// <item><c>Chat.Streaming.cs</c> — the AG-UI streaming engine.</item>
/// <item><c>Chat.Approvals.cs</c> — approve / deny / always-approve.</item>
/// <item><c>Chat.Ops.cs</c> — the custom reset / persist-approval ops.</item>
/// <item><c>Chat.PlanState.cs</c> — tool-result and generative-UI plan-card parsing.</item>
/// <item><c>Chat.Helpers.cs</c> — citation stripping and argument formatting.</item>
/// </list>
/// </remarks>
public partial class Chat : IAsyncDisposable
{
    [Inject]
    private ILogger<Chat> Logger { get; set; } = default!;

    [Inject]
    private AIAgent Agent { get; set; } = default!;

    [Inject]
    private IHttpClientFactory HttpClientFactory { get; set; } = default!;

    [Inject]
    private IConfiguration Configuration { get; set; } = default!;

    private static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);

    private AgentSession? ActiveSession { get; set; }
    private List<ChatMessage> Messages { get; } = [];
    private ChatInput? ChatInput { get; set; }
    private int StatefulMessageCount { get; set; }
    private string SessionId { get; set; } = Guid.Empty.ToString();

    /// <summary>
    /// Stable AG-UI thread id for this client instance, pinned on every turn (including approval-resume)
    /// via <see cref="ChatOptions.RawRepresentationFactory"/>. The server's <c>MyAgentSessionStore</c> routes
    /// any thread id to its one durable context, but a <em>stable</em> id is what lets an approval resume land
    /// on the same server session that holds the pending-approval binding (PR #8641 binding is ON). Created
    /// once per component instance; a page reload mints a new one (see the resume caveat in the design notes).
    /// </summary>
    private string ThreadId { get; } = Guid.NewGuid().ToString();

    /// <summary>
    /// Client-owned conversation id, carried to the server on every turn via
    /// <c>RunAgentInput.ForwardedProperties</c> and stamped as <c>gen_ai.conversation.id</c> so eval groups a
    /// conversation's turns. Deliberately decoupled from <see cref="ThreadId"/>: the thread id stays stable for
    /// the circuit because the approval-resume binding rides it, whereas this rotates when the user starts a new
    /// conversation (see <c>NewConversationAsync</c>), so a reset begins a distinct eval conversation without
    /// disturbing that binding. A page reload mints a fresh one along with a new thread id.
    /// <para>
    /// Safe against an in-flight turn: <c>ResetBlocked</c> prevents a reset — and thus a rotation of this id —
    /// while any turn (including an approval-resume turn) is active, so the value a turn's
    /// <c>RawRepresentationFactory</c> reads live cannot change mid-turn.
    /// </para>
    /// </summary>
    private string ConversationId { get; set; } = Guid.NewGuid().ToString();
    private ChatMessage? CurrentResponseMessage { get; set; }
    private CancellationTokenSource? CurrentResponseCancellation { get; set; }

    /// <summary>
    /// The background stuck-turn watchdog for the current in-flight turn, if any (see
    /// <c>WatchForStuckTurnAsync</c>). Held so the started Task is observed; it self-terminates when the
    /// turn's token is cancelled (completion, supersede, stop, or dispose), so it needs no separate teardown
    /// beyond cancelling that token.
    /// </summary>
    private Task? StuckTurnWatchdogTask { get; set; }
    private AgentState? AgentState { get; set; }

    /// <summary>
    /// Holds a pending approval request surfaced by a gated server tool. When non-null, the UI
    /// shows the tool + its arguments with Approve/Deny; the decision is sent back on the same
    /// session. Showing the arguments matters because approval can be keyed on the exact tool+args
    /// combination (e.g. record_note with a specific message).
    /// </summary>
    private ToolApprovalRequestContent? PendingApproval { get; set; }

    /// <summary>
    /// Gates the two-step "new conversation" confirmation. The header button sets this; the inline card
    /// then states what a reset keeps (the durable memory files + standing approvals) vs. discards (the
    /// running transcript) before the user commits. A deliberate confirm because the reset archives the
    /// conversation.
    /// </summary>
    private bool ResetConfirmVisible { get; set; }

    /// <summary>
    /// Timestamp of the most recent streaming activity for the in-progress response — set when a response
    /// is created and refreshed on every streamed update — or <see langword="null"/> before the first turn.
    /// Anchors the reset-block timeout on <em>inactivity</em>, not total elapsed time: a healthy long turn
    /// (e.g. one that streams a multi-step plan card by card, with pauses between steps) keeps refreshing
    /// this and so keeps reset disabled, while a turn that errors out or hangs stops refreshing it and lets
    /// the timeout re-enable reset. Only read while <see cref="CurrentResponseMessage"/> is non-null.
    /// </summary>
    private DateTimeOffset? LastResponseActivityUtc { get; set; }

    /// <summary>
    /// True while a "new conversation" reset request is in flight to the server. Blocks sending a new
    /// prompt during the archive, so a fresh turn's snapshot write cannot race the reset. Pairs with the
    /// storage-level ETag <c>If-Match</c> backstop on the archive (see <c>BlobSnapshotStore</c>).
    /// </summary>
    private bool ResetInFlight { get; set; }

    /// <summary>
    /// True for the full duration of the two-step "Always approve" operation — persisting the standing grant
    /// and then resuming the paused run. Folded into <see cref="ResetBlocked"/> so "New conversation" stays
    /// disabled across the whole operation. It matters specifically during the persist round-trip: there
    /// <see cref="PendingApproval"/> is already null and <see cref="CurrentResponseMessage"/> is not yet set,
    /// so without this flag reset would fall un-blocked and a reset in that window would archive the interrupt
    /// the resume then fires against (repainting a bubble on the just-cleared transcript). Approve-once/Deny
    /// have no such gap — they reach the <see cref="CurrentResponseMessage"/> assignment with no intervening
    /// await — so this flag is only needed for the "Always approve" path.
    /// </summary>
    private bool AlwaysApproveInFlight { get; set; }

    /// <summary>
    /// How long the in-progress response may go WITHOUT any streamed update before "New conversation" is
    /// re-enabled regardless (measured from <see cref="LastResponseActivityUtc"/>). The pending flag normally
    /// clears when the turn completes; this is the escape hatch for a turn that errors out or hangs without
    /// clearing it. Because it measures inactivity rather than total elapsed time, a legitimately long but
    /// actively-streaming turn (many plan steps, inter-step delays) never trips it.
    /// </summary>
    private static TimeSpan ResetBlockTimeout { get; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Current reachability of the agent server. Drives the connection banner and gates input — the client
    /// can do nothing useful until the server is <see cref="ConnectionStatus.Online"/>. Starts
    /// <see cref="ConnectionStatus.Connecting"/> on load; mostly a dev-env concern, since the client is
    /// often started before the server.
    /// </summary>
    private ConnectionStatus Connection { get; set; } = ConnectionStatus.Connecting;

    /// <summary>
    /// Current reachability of the server's custom durable operations (history / reset / remember), which are
    /// storage-backed and so can diverge from chat reachability (the container can be up while a durable read
    /// fails). Probed via the history op, independent of the chat warm-up: these being down degrades only
    /// those features and NEVER gates chat. Starts <see cref="ConnectionStatus.Connecting"/>; driven by the
    /// same background loop as the agent.
    /// </summary>
    private ConnectionStatus OperationsConnection { get; set; } = ConnectionStatus.Connecting;

    /// <summary>Cancels the background auto-reconnect loop (on success, a manual retry restart, or dispose).</summary>
    private CancellationTokenSource? ConnectionLoopCancellation { get; set; }

    /// <summary>The running auto-reconnect loop, awaited on dispose so it unwinds cleanly.</summary>
    private Task? ConnectionLoopTask { get; set; }

    /// <summary>
    /// True once the stored transcript has been hydrated on the first successful connect. Guards against
    /// RE-hydrating on a mid-session reconnect: the UI already holds the live conversation, so re-painting
    /// the server's copy on top would duplicate it (the "whole conversation reappears as if refreshed" bug).
    /// On a reconnect we keep the existing messages and simply go back online.
    /// </summary>
    private bool InitialHydrationDone { get; set; }

    /// <summary>
    /// The assistant message carrying the "went offline" notice for a turn whose connection dropped before
    /// a reply came back. Held so that when the server returns we can update its text from "Reconnecting…"
    /// to a resend hint, rather than leaving the stale reconnecting message on screen. Whether the server
    /// actually received the turn is unknown (the drop only tells us no reply arrived), so the turn is never
    /// auto-resent — a resend could duplicate it — and the notice hedges accordingly.
    /// </summary>
    private ChatMessage? OfflineNoticeMessage { get; set; }

    /// <summary>
    /// AdditionalProperties key set on the follow-up assistant message when a tool approval is
    /// denied, so <c>ChatMessageItem</c> can render a subtle inline "denied" marker. Client-only —
    /// it is display state, never sent to the agent as content.
    /// </summary>
    internal const string ToolDeniedPropertyKey = "tool_denied";

    /// <summary>
    /// AdditionalProperties key set on the follow-up assistant message when the user chose "Always
    /// approve" and the standing grant was saved, so <c>ChatMessageItem</c> can render a subtle inline
    /// "will auto-approve from now on" marker. Client-only display state, never sent to the agent.
    /// </summary>
    internal const string ToolRememberedPropertyKey = "tool_remembered";

    /// <summary>
    /// AdditionalProperties key set on the follow-up assistant message when the user chose "Always
    /// approve" but the grant could NOT be saved (the tool is human-only, or the request failed) — the
    /// call is still approved for this one time, and <c>ChatMessageItem</c> renders a subtle "approved
    /// once; couldn't be remembered" marker. Client-only display state, never sent to the agent.
    /// </summary>
    internal const string ToolRememberFailedPropertyKey = "tool_remember_failed";

    /// <summary>
    /// AdditionalProperties key under which the <c>show_images</c> tool's <see cref="ImageResult"/> is
    /// stashed on the assistant message that produced it, so <c>ChatMessageItem</c> can render the image
    /// gallery beneath that answer (and it stays with the answer in scrollback). Client-only display state,
    /// never sent to the agent.
    /// </summary>
    internal const string ImagesPropertyKey = "images";

    /// <summary>
    /// AdditionalProperties key set on an assistant reply whose turn was stopped — either by the user (the
    /// Stop control) or automatically by the stuck-turn watchdog on timeout. The value is a
    /// <see cref="StopReason"/>; <c>ChatMessageItem</c> pairs it with whether any text had streamed to render
    /// a subtle notice telling the user what happened (user-stopped vs. timed out, with or without a partial
    /// reply). The marker is set even when nothing streamed — otherwise a stopped empty turn vanishes with no
    /// trace. A stopped turn is not persisted on its own — cancelling the turn aborts its server-side save —
    /// so any partial reaches the durable context only when the next message carries it forward; the notice
    /// makes both the stop and that deferral visible rather than silent. Client-only display state, never sent
    /// to the agent.
    /// </summary>
    internal const string StoppedPartialPropertyKey = "stopped_partial";

    /// <summary>
    /// AdditionalProperties key set on the tool-requesting assistant message when the user dismisses a
    /// pending approval via the Stop control (<c>StopPendingApproval</c>) instead of answering it, so
    /// <c>ChatMessageItem</c> renders a muted "the pending request was dismissed and not run" note. No
    /// approval response is sent to the server; the paused run is left untouched and the gated tool never
    /// runs (the server auto-rejects the un-answered call on the next ordinary turn). Client-only display
    /// state, never sent to the agent.
    /// </summary>
    internal const string ApprovalStoppedPropertyKey = "approval_stopped";

    /// <summary>
    /// Gates the deliberate second step after the user clicks "Always approve" on a pending approval:
    /// the approval panel swaps its action buttons for a confirm card stating that the grant is permanent
    /// and how to revoke it, before anything is written. A permanent, cross-conversation grant is a
    /// deliberate act, so it is never one click.
    /// </summary>
    private bool ApprovalRememberConfirmVisible { get; set; }

    /// <summary>
    /// True once the first connectivity check has completed, so the <see cref="Connection"/> status is a
    /// real assessment rather than the starting default. Gates the connection banner / input-disabled state
    /// so neither the static prerender pass (which never runs the probe) nor the brief window before the
    /// first interactive probe returns paints a "Connecting…" banner that then flashes away on a healthy
    /// connect. Set only on the interactive render, after the initial probe.
    /// </summary>
    private bool InitialConnectDone { get; set; }

    /// <inheritdoc />
    protected override async Task OnInitializedAsync()
    {
        // Everything here is for the live client — creating the session, reaching the agent server, and (if
        // the server is not up yet) running a reconnect loop. During static prerender the component is a
        // throwaway instance with no circuit: it cannot keep a loop running or react to the user, so skip it
        // all and let the interactive render do the work. This also avoids duplicate startup probes and logs
        // (prerender + interactive each run OnInitializedAsync).
        if (this.RendererInfo.IsInteractive is false)
        {
            return;
        }

        this.ActiveSession = await this.Agent.CreateSessionAsync(CancellationToken.None);
        this.SessionId = Guid.NewGuid().ToString();
        this.Logger.LogInformation("Started session {SessionId}", this.SessionId);

        // Two independent reachability checks, both against the agent server, run by the background loop
        // (below) rather than awaited here, so a slow agent cold-start never blocks the first paint:
        //  • CHAT — reachability is a no-op "warm-up" invocation, because a hosted Foundry agent exposes no
        //    client-reachable readiness endpoint. Chat input is gated on this: no agent, no chat.
        //  • the custom OPERATIONS (history / reset / remember) — reachability is the history op, which
        //    doubles as hydration and, being storage-backed, can fail while chat is up. This is SOFT: it
        //    never gates chat, only the features that depend on it.
        // InitialConnectDone is set now (interactive only) so the connecting/offline banner and the disabled
        // input reflect the real agent state from the first interactive render while the warm-up is in flight.
        this.InitialConnectDone = true;
        this.StartConnectionLoop();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        this.CancelConnectionLoop();
        if (this.ConnectionLoopTask is not null)
        {
            try
            {
                // VSTHRD003: awaiting our own loop Task during async disposal is safe — it was started via
                // this component's dispatcher, it is already cancelled (CancelConnectionLoop above), and it
                // never blocks synchronously on the Dispatcher, so it cannot deadlock. Blazor Server has no
                // JoinableTaskFactory to route this through.
#pragma warning disable VSTHRD003
                await this.ConnectionLoopTask;
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException)
            {
                // Expected: the loop unwinds via its cancellation token.
            }
        }

        if (this.CurrentResponseCancellation is not null)
        {
            await this.CurrentResponseCancellation.CancelAsync();
        }

        if (this.StuckTurnWatchdogTask is not null)
        {
            // The watchdog observes the token cancelled just above and swallows its own cancellation, so this
            // completes promptly without throwing. VSTHRD003: awaiting our own background Task during async
            // disposal is safe — it is already cancelled and never blocks on the Dispatcher, so no deadlock.
#pragma warning disable VSTHRD003
            await this.StuckTurnWatchdogTask;
#pragma warning restore VSTHRD003
        }

        this.CurrentResponseCancellation?.Dispose();

        GC.SuppressFinalize(this);
    }
}

/// <summary>Reachability of the agent server, driving the connection banner and input gating.</summary>
internal enum ConnectionStatus
{
    /// <summary>A reachability attempt is in flight (initial load or a manual retry).</summary>
    Connecting,

    /// <summary>The server responded; chat is usable.</summary>
    Online,

    /// <summary>The server could not be reached; the banner offers retry and a loop reconnects.</summary>
    Offline,

    /// <summary>
    /// The server was reached (or a token could not even be acquired), but authentication/authorization
    /// failed — a bearer token could not be obtained client-side, or the edge rejected it (401/403). Distinct
    /// from <see cref="Offline"/>: retrying the same bad credential will not help until sign-in/authorization
    /// is fixed, so the banner says so rather than implying a transient outage.
    /// </summary>
    AuthFailed,
}

/// <summary>
/// Why an in-flight response was stopped. Carried on the stopped assistant message (see
/// <see cref="Chat.StoppedPartialPropertyKey"/>) so the transcript can explain what happened.
/// </summary>
internal enum StopReason
{
    /// <summary>The user clicked the Stop control.</summary>
    UserStopped,

    /// <summary>The stuck-turn watchdog auto-stopped a turn that went idle past the timeout.</summary>
    TimedOut,
}
