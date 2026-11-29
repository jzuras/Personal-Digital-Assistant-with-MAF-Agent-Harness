using Microsoft.Extensions.AI;

namespace MuseLite.UI.Components.Pages.Chat;

// Send cluster: starting a user turn, building the delta-only outbound message set, and the supersede
// guard that lets a newer turn cancel an in-flight one without dropping or double-committing its partial.
// The streaming itself lives in Chat.Streaming.cs; the shared turn state lives in Chat.razor.cs.
public partial class Chat
{
    /// <summary>
    /// Whether to show the first-run suggestion chips. Once the agent is online AND either the initial
    /// history has hydrated or the operations are confirmed offline (no history is coming). Waiting for
    /// hydration avoids a client with an existing conversation flashing the chips before the stored
    /// transcript paints; the operations-offline case still shows them so an operations outage is not a blank
    /// empty state while chat itself works.
    /// </summary>
    private bool ShowSuggestions => this.Connection == ConnectionStatus.Online
        && (this.InitialHydrationDone is true || this.OperationsConnection == ConnectionStatus.Offline);

    private async Task AddUserMessageAsync(ChatMessage userMessage)
    {
        this.CancelAnyCurrentResponse();
        this.PendingApproval = null;
        this.ApprovalRememberConfirmVisible = false;

        // If the user starts a turn before the stored transcript has hydrated (operations slow or unreachable),
        // suppress a later hydration so it can't repaint prior history on top of this live conversation.
        this.InitialHydrationDone = true;

        this.Messages.Add(userMessage);

        // Mark the turn in flight BEFORE the FocusAsync await below — do not move this under the await.
        // FocusAsync is a JS-interop round-trip that yields the circuit, so the UI re-renders while it is
        // pending. ResetBlocked keys off CurrentResponseMessage; if it were still null across that yield,
        // "New conversation" would render enabled mid-turn, and a reset clicked in that window clears
        // Messages — losing the just-added user message and sending the turn out empty. Assigning the
        // response pointer + CTS here keeps the reset disabled for the whole turn.
        var responseText = new TextContent("");
        var responseMessage = new ChatMessage(ChatRole.Assistant, [responseText]);
        var cancellation = new CancellationTokenSource();

        // Capture the token NOW, while the source is alive, and use the captured struct from here on. A Stop or
        // supersede can dispose THIS CTS during the streaming await below (CancelAnyCurrentResponse disposes it),
        // and CancellationTokenSource.Token throws ObjectDisposedException once disposed — but a captured
        // CancellationToken stays safe to query (IsCancellationRequested). So the post-await finalize must read
        // this struct, never cancellation.Token again.
        CancellationToken turnToken = cancellation.Token;
        this.CurrentResponseMessage = responseMessage;
        this.LastResponseActivityUtc = DateTimeOffset.UtcNow;
        this.CurrentResponseCancellation = cancellation;

        if (this.ChatInput is not null)
        {
            await this.ChatInput.FocusAsync();
        }

        var outboundMessages = this.BuildOutboundMessages();
        await this.GetStreamingResponseAsync(outboundMessages, responseText, responseMessage, turnToken);

        this.FinalizeTurnIfNotSuperseded(responseMessage, turnToken);
    }

    private async Task SendSuggestionAsync(string text)
    {
        await this.AddUserMessageAsync(new ChatMessage(ChatRole.User, text));
    }

    // DESIGN TRIP-WIRE — empty assistant messages reach the wire from here, and today that is fine.
    // A turn that was stopped, timed out, or superseded BEFORE its first streamed token leaves a
    // content-free assistant message in Messages (the stopped/timed-out one is kept so ChatMessageItem can
    // render its display-only notice; a superseded one renders nothing). This method deliberately does NOT
    // filter them, so an empty assistant turn goes out between user turns. Every model tried — including the
    // weakest OpenRouter model — handles that without a 400 or a degraded reply, so filtering would be
    // unearned complexity now. IF that changes (a provider rejects empty assistant content, or an empty turn
    // visibly degrades the reply), the fix is one line: drop empty assistant messages here, e.g.
    //     .Where(m => m.Role != ChatRole.Assistant || m.Text is { Length: > 0 })
    // That keeps a stopped turn WITH partial text (it has text, so it still rides forward), and relies on the
    // current invariant that client-side assistant messages are text-only — tool calls and the image gallery
    // ride as AdditionalProperties, not Contents. If that invariant ever changes, also exclude non-text
    // content from the "empty" test, or the filter would wrongly drop a tool-call-only message.
    private IEnumerable<ChatMessage> BuildOutboundMessages()
    {
        // Send only the messages added since the last stateful checkpoint
        return this.Messages.Skip(this.StatefulMessageCount);
    }

    // DESIGN TRIP-WIRE — read before adding a "stop generating" control. This commits the in-flight
    // turn's partial message to the transcript BEFORE cancelling, and the turn-finalize tails in
    // AddUserMessageAsync / SendApprovalResponseAsync (the latter in Chat.Approvals.cs) deliberately SKIP
    // their own commit when their token was cancelled (so a superseded turn neither double-adds nor nulls
    // the newer turn's in-progress pointer). Those two facts are coupled: a stop control must route through
    // here (or otherwise commit the partial itself). Cancelling this.CurrentResponseCancellation directly
    // would cancel the token — making the tail skip — WITHOUT committing the partial, silently dropping the
    // user's partial reply.
    /// <summary>
    /// Stops the in-flight response — shared by the manual Stop control and the stuck-turn watchdog. Routes
    /// through <see cref="CancelAnyCurrentResponse"/> so the streamed-so-far partial is committed to the
    /// transcript before the turn's token is cancelled — the sanctioned stop path (see the DESIGN TRIP-WIRE on
    /// <see cref="CancelAnyCurrentResponse"/>). Cancelling the token aborts the AG-UI client's HTTP call to the
    /// agent server, which the server sees as a client disconnect. Tags the committed message with
    /// <paramref name="reason"/> so the UI can tell the user what happened. No-op when nothing is streaming.
    /// </summary>
    /// <param name="reason">Why the turn was stopped — a user click or an automatic timeout.</param>
    private void StopCurrentResponse(StopReason reason)
    {
        ChatMessage? partial = this.CurrentResponseMessage;
        if (partial is null)
        {
            return;
        }

        // Commit the partial + cancel (the sanctioned stop path). Cancelling aborts the turn's save on the
        // agent server, so any streamed text is NOT persisted now — it rides to the durable context on the
        // next message. Always tag the committed message with the stop reason: ChatMessageItem pairs it with
        // whether any text streamed to say exactly what happened. Even an empty partial (stopped before any
        // text arrived, or an auto-timeout on a hung turn) is tagged — otherwise the turn vanishes with no
        // trace, which is the gap this closes.
        this.CancelAnyCurrentResponse();

        (partial.AdditionalProperties ??= new())[StoppedPartialPropertyKey] = reason;
        ChatMessageItem.NotifyChanged(partial);

        this.StateHasChanged();
    }

    /// <summary>
    /// Interval between stuck-turn checks by <see cref="WatchForStuckTurnAsync"/>. Short relative to
    /// <see cref="ResetBlockTimeout"/> so a hung turn is auto-stopped promptly once it trips, with negligible
    /// idle overhead.
    /// </summary>
    private static TimeSpan StuckTurnCheckInterval { get; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Background watchdog for one in-flight turn: auto-fires <see cref="StopCurrentResponse"/> if the turn
    /// goes <see cref="ResetBlockTimeout"/> without any streamed update — a hung turn self-cancels (which
    /// aborts its request so the agent server skips the save) instead of spinning forever and leaving the
    /// user to intervene. It is the automatic counterpart of the manual Stop control, on the same inactivity
    /// threshold that re-enables "New conversation". Tied to this turn's <paramref name="turnResponse"/> and
    /// <paramref name="turnToken"/>: it exits as soon as the turn finalizes (the shared pointer moves off
    /// <paramref name="turnResponse"/>), is superseded or stopped, or the component is disposed (each cancels
    /// the token). Runs in the background.
    /// </summary>
    /// <param name="turnResponse">The in-progress assistant message this watchdog is guarding.</param>
    /// <param name="turnToken">The turn's cancellation token.</param>
    private async Task WatchForStuckTurnAsync(ChatMessage turnResponse, CancellationToken turnToken)
    {
        try
        {
            while (turnToken.IsCancellationRequested is false
                && ReferenceEquals(this.CurrentResponseMessage, turnResponse) is true)
            {
                await Task.Delay(StuckTurnCheckInterval, turnToken);

                await this.InvokeAsync(() =>
                {
                    // Re-check on the render thread: still THIS turn, still in progress, and now idle past the
                    // threshold. Reuse the manual stop so the partial is committed and the indicator shown,
                    // tagged TimedOut so the notice reads as an auto-stop rather than a user action.
                    if (ReferenceEquals(this.CurrentResponseMessage, turnResponse) is true
                        && this.LastResponseActivityUtc is { } lastActivityUtc
                        && DateTimeOffset.UtcNow - lastActivityUtc >= ResetBlockTimeout)
                    {
                        this.StopCurrentResponse(StopReason.TimedOut);
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
            // The turn ended (completed / superseded / stopped) or the component was disposed; the token was
            // cancelled, so the watchdog is done.
        }
        catch (ObjectDisposedException)
        {
            // The renderer/circuit was torn down mid-check (navigated away / disposed); nothing more to do.
        }
    }

    /// <summary>
    /// Commits a finished turn's assistant message to the transcript — but ONLY if this turn is still the
    /// current, un-superseded, not-already-finalized one. Shared turn-finalize used at THREE sites: the send
    /// tail (<see cref="AddUserMessageAsync"/>), the approval-resume tail (<see cref="SendApprovalResponseAsync"/>
    /// in Chat.Approvals.cs), and the approval-INTERRUPT (the streaming engine calls this the moment a gated tool
    /// surfaces, so the UI transitions cleanly from "streaming" to "approval pending" with no window in which
    /// both states are live — see Chat.Streaming.cs). Commits the LOCAL <paramref name="turnMessage"/>, never
    /// <see cref="CurrentResponseMessage"/>, which a newer turn may have reassigned.
    /// </summary>
    /// <remarks>
    /// The guard has TWO independent skip conditions, each guarding a different invariant — keep BOTH:
    /// <list type="bullet">
    /// <item><b>token cancelled</b> — a newer send, a Stop, the watchdog, or a reset cancelled this turn.
    /// <see cref="CancelAnyCurrentResponse"/> (the first three) already committed this turn's partial, and reset
    /// deliberately drops it; re-committing here would duplicate or resurrect it. This is the robust "the turn
    /// was torn down" signal, independent of which field a given teardown path happens to clear.</item>
    /// <item><b><see cref="CurrentResponseMessage"/> is no longer <paramref name="turnMessage"/></b> — the
    /// approval-interrupt path finalizes this turn (commits it and nulls the field) WITHOUT cancelling the token,
    /// so this is the only condition that catches that case and stops the caller's tail double-adding it.</item>
    /// </list>
    /// (Some teardown paths satisfy both conditions — e.g. reset nulls <see cref="CurrentResponseMessage"/> AND
    /// cancels the token — which is fine; the two conditions overlap but neither is redundant.)
    /// Coupled to the DESIGN TRIP-WIRE on <see cref="CancelAnyCurrentResponse"/> — read it before changing
    /// either. Reads <paramref name="turnToken"/>'s <c>IsCancellationRequested</c>, which is safe even after
    /// <see cref="CancelAnyCurrentResponse"/> disposed the source (unlike <c>Cancel()</c>, which would throw).
    /// </remarks>
    /// <param name="turnMessage">This turn's assistant message, committed on clean (non-superseded) completion.</param>
    /// <param name="turnToken">The cancellation token captured when this turn started.</param>
    private void FinalizeTurnIfNotSuperseded(ChatMessage turnMessage, CancellationToken turnToken)
    {
        if (turnToken.IsCancellationRequested is false
            && ReferenceEquals(this.CurrentResponseMessage, turnMessage) is true)
        {
            this.Messages.Add(turnMessage);
            this.StatefulMessageCount = this.ActiveSession is not null ? this.Messages.Count : 0;
            this.CurrentResponseMessage = null;
        }
    }

    private void CancelAnyCurrentResponse()
    {
        if (this.CurrentResponseMessage is not null)
        {
            this.Messages.Add(this.CurrentResponseMessage);
        }

        // Cancel, dispose, and drop this path's superseded/stopped turn CTS. This is the common disposal point
        // for the supersede, Stop, and watchdog paths AND the approval-resume path (SendApprovalResponseAsync
        // calls this on entry to retire the pre-approval turn's CTS) — so none of them leak a CTS per turn. The
        // reset path (NewConversationAsync) is the one CTS-retiring site that stays OUTSIDE this method: it needs
        // await CancelAsync() (its resurrection-race guard) and deliberately drops the partial rather than
        // committing it, so it cancels+disposes+nulls inline there instead. If you add another cancel/replace
        // site, dispose there too. Disposing now is safe: the token is already cancelled, so the still-unwinding
        // stream only reads IsCancellationRequested and disposes its own existing registrations (both fine on a disposed source)
        // and nothing re-registers on it. Nulling the field is REQUIRED, not cosmetic — a later Cancel() through
        // this same path would otherwise throw ObjectDisposedException on the disposed CTS; the turn-finalize
        // tail never reads this CTS field (it reads its own captured token, safe post-dispose).
        this.CurrentResponseCancellation?.Cancel();
        this.CurrentResponseCancellation?.Dispose();
        this.CurrentResponseCancellation = null;
        this.CurrentResponseMessage = null;
    }
}
