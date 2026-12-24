using System.Text.Json;
using AGUI.Abstractions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace MuseLite.UI.Components.Pages.Chat;

// Streaming cluster: the single AG-UI streaming engine shared by the send path (Chat.Send.cs) and the
// approval-resume path (Chat.Approvals.cs). It dispatches each streamed update to the approval, tool-result,
// plan-state, error, and text handlers, and classifies a mid-turn connection drop into the offline/reconnect
// flow (Chat.Connection.cs).
public partial class Chat
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell",
        "S138:Functions should not have too many lines of code",
        Justification = "This is a one-branch-per-update-type dispatch loop; no extraction brings it under the " +
            "80-line threshold without fragmenting that dispatch structure, because the loop body drives control " +
            "flow with continue/break and splitting it would merely relocate the lines behind a disposition enum " +
            "plus continue/break translation. The cleanly-decoupled per-update diagnostics are already factored " +
            "into LogUpdateDiagnostics; what remains is the irreducible dispatch over a trip-wired seam.")]
    private async Task GetStreamingResponseAsync(
        IEnumerable<ChatMessage> outboundMessages,
        TextContent responseText,
        ChatMessage responseMessage,
        CancellationToken cancellationToken,
        List<AGUIResume>? resume = null)
    {
        this.Logger.LogInformation("Streaming started");
        var updateCount = 0;

        // Watchdog: auto-stop this turn if it hangs with no streamed update for ResetBlockTimeout. Tied to
        // this responseMessage + token, so it exits when the turn finalizes, is superseded/stopped, or the
        // component is disposed. Held in a field so the started Task is observed; it self-terminates.
        this.StuckTurnWatchdogTask = this.WatchForStuckTurnAsync(responseMessage, cancellationToken);

        // Server-authoritative history. Pass a null AgentSession so the client-side AGUIChatClient session does
        // NOT replay its accumulated thread into RunAgentInput. outboundMessages is already delta-only
        // (statefulMessageCount advances off the non-null this.ActiveSession FIELD), so only the new user turn
        // goes on the wire and the server's one durable context (store=false) supplies the rest of history.
        //
        // RawRepresentationFactory pins a STABLE AG-UI thread id (this.ThreadId) on every turn — including the
        // approval-resume turn, since RespondToApprovalAsync funnels through here. We do this via a RunAgentInput
        // rather than a ConversationId on purpose: a non-null ConversationId puts ChatClientAgent in
        // service-managed mode, which requires the inner client to echo a ConversationId back — but AGUIChatClient
        // deliberately nulls ConversationId on every response (#4869), so that path throws "Service did not return
        // a valid conversation id". Driving the wire format through RawRepresentationFactory -> RunAgentInput is
        // the AGUI.Client-sanctioned seam (see AGUIClientInternalKeys' own guidance) and sets RunAgentInput.ThreadId
        // directly (its top-priority thread-id source). Verified against Microsoft.Agents.AI 1.26 / AGUI.Client
        // 1.0.1: delta-only, thread id forwarded, no service-managed crash. The stable thread id is what lets
        // approval binding (PR #8641, kept ON) resume onto the same durable server session that holds the
        // pending-approval binding.
        //
        // `resume` (non-null only on the approval round-trip from RespondToApprovalAsync) is handed to the client
        // via the SAME RawRepresentationFactory -> RunAgentInput seam. AGUIChatClient.BuildRunAgentInput treats a
        // caller-supplied Resume as authoritative (its callerSuppliedResume path) and forwards it straight to the
        // transport, deliberately BYPASSING the client-side approval pipeline (ApprovalResponseBindingChatClient ->
        // FunctionInvokingChatClient). That pipeline pairs a ToolApprovalRequest/Response by matching them in the
        // message list, which our server-authoritative (delta) model does not carry — so sending the response AS A
        // MESSAGE yields an empty Resume (the resume silently dropped; verified by probe). Building the AGUIResume
        // ourselves and sending it here (with NO approval message) is the AGUI-sanctioned way to resume without
        // replaying history. See RespondToApprovalAsync.
        var runOptions = new ChatClientAgentRunOptions(new ChatOptions
        {
            RawRepresentationFactory = _ => new RunAgentInput
            {
                ThreadId = this.ThreadId,
                Resume = resume,

                // The conversation id for telemetry eval-grouping, forwarded untouched (ForwardedProperties is
                // the AG-UI application pass-through), decoupled from the stable ThreadId above (see the
                // ConversationId property for why). The server reads this EXACT key from ForwardedProperties to
                // recover it — this literal must match the key the server looks for, or the id silently falls
                // back to the thread id.
                ForwardedProperties = JsonSerializer.SerializeToElement(
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["conversationId"] = this.ConversationId }),
            },
        });

        try
        {
            await foreach (var update in this.Agent.RunStreamingAsync(
                outboundMessages,
                (AgentSession?)null,
                runOptions,
                cancellationToken: cancellationToken))
            {
                if (update is null)
                {
                    continue;
                }

                updateCount++;

                // Refresh the activity timestamp on every streamed update so the reset-block timeout
                // measures inactivity, not elapsed time: a long but live turn keeps this fresh (reset stays
                // disabled), while a hung turn stops updating it and the timeout re-enables reset.
                this.LastResponseActivityUtc = DateTimeOffset.UtcNow;
                this.LogUpdateDiagnostics(update, updateCount);

                // A gated tool surfaces a ToolApprovalRequestContent instead of executing. Stash it
                // and show Approve/Deny with the tool's arguments; the turn ends here
                // (RUN_FINISHED outcome=interrupt).
                var approvalRequest = update.Contents.OfType<ToolApprovalRequestContent>().FirstOrDefault();
                if (approvalRequest is not null)
                {
                    // Finalize this streaming turn BEFORE surfacing the approval, in one synchronous block (no
                    // await until StateHasChanged below), so the UI never renders "streaming" and "approval
                    // pending" simultaneously. Committing the tool-requesting message and nulling
                    // CurrentResponseMessage here closes the window where the Stop control would route to
                    // StopCurrentResponse — leaving the approval live and double-tagging the message with both a
                    // "stopped" and a "dismissed" notice. FinalizeTurnIfNotSuperseded's ReferenceEquals guard then
                    // makes the caller's own finalize tail a no-op for this turn (no double-add). If the turn was
                    // concurrently superseded, its token is already cancelled and this is a no-op — correct.
                    this.FinalizeTurnIfNotSuperseded(responseMessage, cancellationToken);

                    // Defensive: do NOT surface an approval for a turn that was already torn down (Stopped /
                    // superseded). Today this cannot happen — the handler body is synchronous from the stream
                    // delivering this update through the assignment below, so a Stop cannot interleave mid-body,
                    // and a Stop during the delivery await aborts the loop via OperationCanceledException before
                    // this runs. The guard makes that invariant explicit (and would still hold if an await were
                    // ever added above), so a pending panel can never outlive its turn.
                    if (cancellationToken.IsCancellationRequested is true)
                    {
                        continue;
                    }

                    this.PendingApproval = approvalRequest;
                    var fcc = approvalRequest.ToolCall as FunctionCallContent;
                    this.Logger.LogInformation(
                        "  >>> Approval request received: reqId={ReqId} tool={Tool} args={Args}",
                        approvalRequest.RequestId,
                        fcc?.Name,
                        fcc?.Arguments is { Count: > 0 } a
                            ? string.Join("; ", a.Select(kv => $"{kv.Key}={FormatArgValue(kv.Value)}"))
                            : "(none)");
                    this.StateHasChanged();
                    continue;
                }

                var handledToolResult = false;
                foreach (var fr in update.Contents.OfType<FunctionResultContent>())
                {
                    this.Logger.LogInformation("  Tool result ({CallId}): {Result}", fr.CallId, fr.Result);
                    if (this.TryExtractStateFromToolResult(fr) is true)
                    {
                        handledToolResult = true;
                        continue;
                    }

                    if (this.TryAttachImagesFromToolResult(fr, responseMessage) is true)
                    {
                        handledToolResult = true;
                    }
                }

                if (handledToolResult is true)
                {
                    this.StateHasChanged();
                    continue;
                }

                // State snapshot: full replacement of agent state.
                // Primary signal: DataContent with application/json (confirmed by integration tests).
                // Fallback: AdditionalProperties flag set by AGUIChatClient.
                var isSnapshot = update.Contents.Any(c => c is DataContent { MediaType: "application/json" })
                    || (update.AdditionalProperties?.TryGetValue("is_state_snapshot", out var snapshotFlag) is true && snapshotFlag is true);
                if (isSnapshot is true)
                {
                    this.ProcessStateSnapshot(update);
                    this.StateHasChanged();
                    continue;
                }

                // State delta: JSON Patch applied to current agent state.
                // is_state_delta is untested in the NuGet package — use media type as primary signal.
                var isDelta = update.Contents.Any(c => c is DataContent { MediaType: "application/json-patch+json" })
                    || (update.AdditionalProperties?.TryGetValue("is_state_delta", out var deltaFlag) is true && deltaFlag is true);
                if (isDelta is true)
                {
                    this.ProcessStateDelta(update);
                    this.StateHasChanged();
                    continue;
                }

                // Error from agent
                var errorContent = update.Contents.OfType<ErrorContent>().FirstOrDefault();
                if (errorContent is not null)
                {
                    this.Logger.LogError(
                        "Agent returned error (code: {Code}): {Message}",
                        errorContent.ErrorCode,
                        errorContent.Message);
                    responseText.Text = $"Sorry, something went wrong: {errorContent.Message}";
                    ChatMessageItem.NotifyChanged(responseMessage);
                    this.StateHasChanged();
                    break;
                }

                // Regular streamed text
                if (update.Role == ChatRole.Assistant && update.Text is { Length: > 0 })
                {
                    // S1643: not a local string build — this appends each streamed delta to the bound
                    // TextContent so the UI repaints incrementally; a StringBuilder assigned once after the
                    // loop would defeat live streaming.
#pragma warning disable S1643
                    responseText.Text += update.Text;
#pragma warning restore S1643
                    ChatMessageItem.NotifyChanged(responseMessage);
                }

                // DESIGN TRIP-WIRE — render each update as it arrives; DO NOT throttle stream CONSUMPTION
                // here (e.g. a per-update Task.Delay). The server relays the whole response as fast as the
                // model produces it, so a per-update delay makes the UI drain buffered updates slower than
                // they arrived and fall seconds behind a server that has already finished — and saved — the
                // turn. That lag is what makes a reload paint faster than the live stream and makes "Stop"
                // catch an already-done turn. If render volume ever becomes a problem, throttle
                // StateHasChanged by elapsed time while STILL consuming the stream at full speed — never slow
                // the consumption itself.
                this.StateHasChanged();
            }
        }
        catch (OperationCanceledException)
        {
            // S6667: cancellation is normal control flow (the user sent a new turn / reset), not an error —
            // we deliberately log it at Information without the exception, since no stack trace is useful.
#pragma warning disable S6667
            this.Logger.LogInformation("Streaming cancelled after {Count} updates", updateCount);
#pragma warning restore S6667
        }
        catch (JsonException ex)
        {
            this.Logger.LogError(
                ex,
                "JSON parsing error at position {Position}. The agent returned an unexpected format.",
                ex.BytePositionInLine);
            responseText.Text = "Error: The agent returned an unexpected response format.";
            ChatMessageItem.NotifyChanged(responseMessage);
            this.StateHasChanged();
        }
        // S2139: deliberately log-with-local-context-then-rethrow — updateCount is only known here and is
        // worth capturing at the failure site; the rethrow lets the Blazor circuit handle/surface it. The
        // pragma spans the catch because the analyzer anchors the finding on the catch clause itself.
#pragma warning disable S2139
        catch (Exception ex)
        {
            // A connection-level failure means the server went down (not ready at startup, or killed
            // mid-turn — common in dev). It is expected and handled, so log it quietly (no stack) and switch
            // to offline/reconnect, rather than logging a full error stack and tearing down the circuit.
            if (IsConnectionFailure(ex) is true)
            {
#pragma warning disable S6667
                this.Logger.LogInformation(
                    "Streaming lost the connection to the agent server after {Count} updates; going offline to reconnect.",
                    updateCount);
#pragma warning restore S6667
                responseText.Text = "Lost connection to the assistant while sending this message. Reconnecting…";
                this.OfflineNoticeMessage = responseMessage;
                ChatMessageItem.NotifyChanged(responseMessage);
                this.Connection = ConnectionStatus.Offline;
                this.StartConnectionLoop();
                this.StateHasChanged();
                return;
            }

            this.Logger.LogError(ex, "Unexpected streaming error after {Count} updates", updateCount);
            throw;
        }
#pragma warning restore S2139
        finally
        {
            this.Logger.LogInformation("Streaming exited after {Count} updates", updateCount);
        }
    }

    /// <summary>
    /// Emits the per-update streaming diagnostics: a Debug-level dump of the update's shape, plus an
    /// Information-level line per tool call. Pure logging — no control flow and no state change — so it lives
    /// outside the dispatch loop to keep that loop's branch-per-update-type structure legible.
    /// </summary>
    /// <param name="update">The streamed update being logged.</param>
    /// <param name="updateCount">The 1-based index of this update within the turn.</param>
    private void LogUpdateDiagnostics(AgentResponseUpdate update, int updateCount)
    {
        this.Logger.LogDebug(
            "Update #{Count}: role={Role} contents=[{Types}] props=[{Props}] text={Text}",
            updateCount,
            update.Role,
            string.Join(", ", update.Contents.Select(c => c is DataContent dc
                ? $"Data({dc.MediaType},{dc.Data.Length}b)"
                : c.GetType().Name)),
            string.Join(", ", update.AdditionalProperties?.Keys ?? []),
            update.Text is { Length: > 0 } t ? $"\"{t[..Math.Min(t.Length, 40)]}\"" : "-");

        foreach (var fc in update.Contents.OfType<FunctionCallContent>())
        {
            this.Logger.LogInformation("  Tool call: {Name} ({CallId})", fc.Name, fc.CallId);
        }
    }
}
