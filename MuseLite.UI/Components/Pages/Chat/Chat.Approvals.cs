using System.Text.Json;
using AGUI.Abstractions;
using Microsoft.Extensions.AI;

namespace MuseLite.UI.Components.Pages.Chat;

// Approvals cluster: answering a pending tool-approval request — approve once, deny, or the deliberate
// two-step "always approve" that persists a standing grant (via PersistApprovalAsync in Chat.Ops.cs). All
// three resume the paused server run through the shared streaming engine (Chat.Streaming.cs).
public partial class Chat
{
    /// <summary>Hover explanation for a disabled "Always approve" button, or <see langword="null"/> when enabled.</summary>
    private string? AlwaysApproveDisabledReason =>
        (this.OperationsAvailable is false)
            ? "Saving a standing approval needs the conversation store, which is unreachable right now. You can still approve once."
            : null;

    /// <summary>
    /// Whether the approval card's actions (Approve / Deny / Always-approve, and the dismiss-Stop) are
    /// currently blocked because a conversation reset is being confirmed or is in flight. The approval card
    /// only renders while the server is interrupted and waiting on the UI (<see cref="CurrentResponseMessage"/>
    /// is null then), so freezing its actions during a reset decision is a clean, complete "one card at a time"
    /// rule. It also closes a real race for the <em>answer</em> buttons: the reset's archive round-trip leaves
    /// <see cref="PendingApproval"/> live until it completes (<c>NewConversationAsync</c> only nulls it after a
    /// successful archive), so an un-gated Approve/Deny/Always would fire a <c>Resume</c> at the just-archived
    /// interrupt — the "resurrection" class that <see cref="AlwaysApproveInFlight"/> closes from the other
    /// direction. A failed archive clears <see cref="ResetInFlight"/> with the approval still pending, so the
    /// actions correctly re-enable. Deliberately NOT applied to the streaming Stop, which never co-occurs with
    /// the approval card and whose own stuck-turn path must stay interruptible.
    /// </summary>
    private bool ApprovalActionsBlocked => this.ResetConfirmVisible || this.ResetInFlight;

    private string? PendingApprovalToolName => (this.PendingApproval?.ToolCall as FunctionCallContent)?.Name;

    /// <summary>
    /// The pending tool call's arguments as display-ready key/value pairs, for the approval prompt.
    /// Empty when there is no pending request or the tool takes no arguments.
    /// </summary>
    private IReadOnlyList<KeyValuePair<string, string>> PendingApprovalArgs =>
        this.PendingApproval?.ToolCall is FunctionCallContent { Arguments: { Count: > 0 } args }
            ? [.. args.Select(kv => new KeyValuePair<string, string>(kv.Key, FormatArgValue(kv.Value)))]
            : [];

    /// <summary>
    /// Answers a pending <see cref="ToolApprovalRequestContent"/> with a one-time approve (<c>true</c>) or a
    /// deny (<c>false</c>), resuming the paused server run via <see cref="SendApprovalResponseAsync"/>. A deny
    /// tags the follow-up message with the inline "denied" marker. The durable "Always approve" path is
    /// <see cref="AlwaysApproveAsync"/>.
    /// </summary>
    private async Task RespondToApprovalAsync(bool approved)
    {
        var request = this.PendingApproval;
        if (request is null)
        {
            return;
        }

        this.PendingApproval = null;
        this.ApprovalRememberConfirmVisible = false;

        AdditionalPropertiesDictionary? markerProperties = null;
        if (approved is false)
        {
            // Subtle inline marker so the user sees the gate acted. The denied tool's result is a
            // plain "rejected" string the thread would not otherwise surface, so tag the follow-up
            // assistant message; ChatMessageItem renders a muted "denied" line above its text.
            var deniedTool = (request.ToolCall as FunctionCallContent)?.Name ?? "the tool";
            markerProperties = new AdditionalPropertiesDictionary { [ToolDeniedPropertyKey] = deniedTool };
        }

        await this.SendApprovalResponseAsync(request, approved, markerProperties);
    }

    /// <summary>
    /// Dismisses a pending tool approval without answering it — the Stop control's behavior when a request is
    /// awaiting a decision and nothing is streaming (the turn finalized at the interrupt; the paused run is
    /// server-side). Sends NO approval <c>Resume</c>, so the model does not react to the dismissal and the
    /// turn simply ends; the server auto-rejects the un-answered tool call on the next ordinary turn, so the
    /// gated tool never runs (verified behavior). This differs from Deny, which resumes the run and lets the
    /// model react — and a weaker model retry. Tags the tool-requesting assistant message so the transcript
    /// shows the request was dismissed and not run.
    /// </summary>
    private void StopPendingApproval()
    {
        if (this.PendingApproval is null)
        {
            return;
        }

        this.PendingApproval = null;
        this.ApprovalRememberConfirmVisible = false;

        // Mark the most recent assistant message — the turn that requested the tool, already finalized at the
        // interrupt — so ChatMessageItem renders the muted "dismissed, not run" note (the approval-case
        // counterpart of the stopped-partial indicator). Guarded in case there is somehow no assistant
        // message to attach it to.
        ChatMessage? requester = this.Messages.LastOrDefault(message => message.Role == ChatRole.Assistant);
        if (requester is not null)
        {
            (requester.AdditionalProperties ??= new())[ApprovalStoppedPropertyKey] = true;
            ChatMessageItem.NotifyChanged(requester);
        }

        this.StateHasChanged();
    }

    /// <summary>Opens the deliberate "remember permanently" confirmation step for the pending approval.</summary>
    private void ShowRememberConfirm() => this.ApprovalRememberConfirmVisible = true;

    /// <summary>
    /// Confirms "Always approve": persists a standing grant for the pending tool call, then approves this
    /// call. Persisting is best-effort — the call is approved either way, and remembering is a convenience,
    /// never a gate. A subtle inline marker tells the user whether the grant was saved.
    /// </summary>
    private async Task AlwaysApproveAsync()
    {
        var request = this.PendingApproval;
        if (request is null)
        {
            return;
        }

        var toolCall = request.ToolCall as FunctionCallContent;

        // Gate reset for the WHOLE operation, set BEFORE the first render below. Across the PersistApprovalAsync
        // await, PendingApproval is already null and CurrentResponseMessage is not yet set, so ResetBlocked would
        // otherwise fall un-blocked and offer "New conversation" during the persist round-trip — and a reset there
        // would archive the interrupt this operation then resumes against (repainting a bubble on the cleared
        // transcript). Holding the flag through the finally keeps reset blocked for the whole persist+resume, the
        // same way Approve-once/Deny stay blocked via CurrentResponseMessage; the finally clears it even if
        // persist or the resume throws.
        this.AlwaysApproveInFlight = true;
        try
        {
            // Clear the panel immediately so it does not linger during the persist round-trip.
            this.PendingApproval = null;
            this.ApprovalRememberConfirmVisible = false;
            this.StateHasChanged();

            // Write the durable grant server-side (where the auto-approval predicate reads it). Only an
            // exact-args tool call can be remembered; a request without a FunctionCallContent falls back to
            // approve-once.
            var remembered = toolCall is not null && await this.PersistApprovalAsync(toolCall);

            var toolName = toolCall?.Name ?? "the tool";
            var markerProperties = new AdditionalPropertiesDictionary
            {
                [(remembered is true) ? ToolRememberedPropertyKey : ToolRememberFailedPropertyKey] = toolName,
            };

            await this.SendApprovalResponseAsync(request, approved: true, markerProperties);
        }
        finally
        {
            this.AlwaysApproveInFlight = false;
        }
    }

    /// <summary>
    /// Resumes the paused server run with an approve/deny decision, tagging the follow-up assistant message
    /// with an optional inline marker (denied / remembered / couldn't-remember).
    /// </summary>
    /// <remarks>
    /// We build the AG-UI <c>Resume</c> entry OURSELVES and hand it to the client via
    /// <see cref="ChatOptions.RawRepresentationFactory"/> (see <see cref="GetStreamingResponseAsync"/>),
    /// sending NO approval message. Under our server-authoritative (delta) model the thread does not carry
    /// the original request, so the client-side approval pipeline cannot pair request↔response and silently
    /// drops a response sent as a message (empty Resume on the wire — verified by probe). The resume's
    /// <c>InterruptId</c> is the request's and the payload echoes the full tool call, which is what the
    /// server's AG-UI decode uses to rebuild the approval without the history we no longer replay. Approve
    /// vs. deny is carried by <c>Approved</c>.
    /// </remarks>
    private async Task SendApprovalResponseAsync(
        ToolApprovalRequestContent request,
        bool approved,
        AdditionalPropertiesDictionary? markerProperties)
    {
        // Retire the pre-approval turn's CTS through the choke point before starting the resume turn. That turn
        // was finalized by the approval-interrupt handler (which nulled CurrentResponseMessage but did not
        // dispose its CTS), so without this it would leak one CancellationTokenSource per Approve/Deny/Always.
        // CurrentResponseMessage is reliably null here (the approval handler nulled it before the approval panel
        // rendered), so this only disposes the stale CTS and does not commit anything.
        //
        // Nuance: in the sub-100ms window where the user Approves before the pre-approval stream's RUN_FINISHED
        // has arrived (so that stream is still being drained), this cancels it. That is safe — cancel-then-
        // dispose on a captured token — and harmless: the resume is a fresh request keyed on the interrupt id,
        // and the server already persisted the interrupt state, so nothing is lost by dropping the tail read.
        this.CancelAnyCurrentResponse();

        var responseText = new TextContent("");
        var responseMessage = new ChatMessage(ChatRole.Assistant, [responseText]);
        this.LastResponseActivityUtc = DateTimeOffset.UtcNow;
        if (markerProperties is not null)
        {
            responseMessage.AdditionalProperties = markerProperties;
        }

        this.CurrentResponseMessage = responseMessage;
        var cancellation = new CancellationTokenSource();
        this.CurrentResponseCancellation = cancellation;

        // Capture the token while the source is alive: a Stop/supersede can dispose this CTS during the resume
        // stream below, and CancellationTokenSource.Token throws once disposed — a captured CancellationToken
        // does not. The post-await finalize reads this struct, never cancellation.Token again.
        CancellationToken turnToken = cancellation.Token;

        var toolCall = request.ToolCall as FunctionCallContent;

        // Build the AG-UI Resume ourselves. Its InterruptId is the request id the paused run is keyed by,
        // and its payload echoes the tool call so the server can rebuild the approval without replayed history.
        var payload = JsonSerializer.SerializeToElement(new AGUIToolApprovalResumePayload
        {
            Approved = approved,
            ToolCall = toolCall is null
                ? null
                : new AGUIToolCallInfo
                {
                    CallId = toolCall.CallId,
                    Name = toolCall.Name,
                    Arguments = toolCall.Arguments,
                },
        });
        List<AGUIResume> resume =
        [
            new() { InterruptId = request.RequestId, Status = ResumeStatus.Resolved, Payload = payload },
        ];

        this.Logger.LogInformation(
            "Resuming approval (caller-supplied Resume): reqId={ReqId} approved={Approved}",
            request.RequestId,
            approved);

        await this.GetStreamingResponseAsync(
            [],
            responseText,
            responseMessage,
            turnToken,
            resume);

        this.FinalizeTurnIfNotSuperseded(responseMessage, turnToken);
    }
}
