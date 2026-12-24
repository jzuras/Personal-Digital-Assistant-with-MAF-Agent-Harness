using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace MuseLite.UI.Components.Pages.Chat;

// Ops cluster: the custom durable operations the client drives over the x-client-op header — resetting the
// conversation (archive + clear the local view) and persisting a standing approval grant. Both build their
// request via CreateAgentOpRequest (Chat.Operations.cs). The reset-gating computed state lives here too.
public partial class Chat
{
    /// <summary>
    /// Whether "New conversation" is currently disabled: the agent is offline/connecting, the custom
    /// operations (which perform the archive) are unreachable, a reset is already in flight, an "Always
    /// approve" operation is mid-flight (see <see cref="AlwaysApproveInFlight"/>), or a response is streaming
    /// and has produced an update within <see cref="ResetBlockTimeout"/> (after that long with no update, a
    /// presumed-stuck turn no longer blocks). Disabling reset during a live turn keeps the reset archive from
    /// racing the server's per-turn snapshot write; the ETag backstop covers the residual window.
    /// </summary>
    private bool ResetBlocked =>
        this.ConnectionPending
        || this.ResetInFlight
        || this.AlwaysApproveInFlight
        || this.OperationsAvailable is false
        || (this.CurrentResponseMessage is not null
            && this.LastResponseActivityUtc is { } lastActivityUtc
            && DateTimeOffset.UtcNow - lastActivityUtc < ResetBlockTimeout);

    /// <summary>Hover explanation for a disabled "New conversation" button, or <see langword="null"/> when enabled.</summary>
    private string? NewConversationDisabledReason => this switch
    {
        { OperationsAvailable: false } => "The conversation store is unreachable right now, so a reset isn't available.",
        { ConnectionPending: true } => "Connecting to the assistant…",
        { ResetBlocked: true } => "Please wait for the current response to finish.",
        _ => null,
    };

    /// <summary>Opens the "new conversation" confirmation card.</summary>
    private void ShowResetConfirm() => this.ResetConfirmVisible = true;

    /// <summary>Dismisses the "new conversation" confirmation card without resetting.</summary>
    private void CancelResetConfirm() => this.ResetConfirmVisible = false;

    /// <summary>
    /// Starts a new conversation: asks the server to archive its one durable context (POST <c>/reset</c>),
    /// then clears the local chat view to match. Durable memory (the <c>working/</c> files) and standing
    /// approvals live server-side outside the transcript and are untouched — only the running conversation is
    /// reset. Best-effort: a failed reset call is logged and the UI is left as-is, so the user is never shown
    /// an empty chat while the server still holds the old transcript.
    /// </summary>
    private async Task NewConversationAsync()
    {
        // Defensive: the confirm button is disabled while a response streams or a reset is already in
        // flight, but guard here too so a race can never start an archive that competes with a live turn's
        // snapshot write.
        if (this.ResetBlocked is true)
        {
            return;
        }

        this.ResetConfirmVisible = false;

        // Block sending FIRST — before ANY await below — so the input is disabled for the WHOLE reset,
        // including the stuck-turn CancelAsync yield just below. (Previously ResetInFlight was set only after the
        // CTS-retire block, so a send could squeeze into that yield and then be silently wiped by the
        // Messages.Clear() at the end, orphaning its reply.) Render now so the disable lands in the DOM.
        this.ResetInFlight = true;
        this.StateHasChanged();

        // Give up on any in-flight (stuck) turn BEFORE archiving. The only way to reach here with a turn still
        // streaming is the inactivity timeout un-gating reset on a stuck turn.
        //
        // Null the in-flight pointer before the CancelAsync await below. The stuck-turn watchdog keys on
        // ReferenceEquals(CurrentResponseMessage, turnResponse); a queued watchdog tick that runs during the
        // CancelAsync yield (or during the later archive round-trip) while this still pointed at the turn would
        // StopCurrentResponse → commit + tag the partial "Timed out", and on an archive FAILURE (early return
        // below, no Clear) that tag would stick on the conversation the user just reset. Nulling here, before the
        // yield, makes any such tick a no-op.
        this.CurrentResponseMessage = null;

        // Cancel + dispose the stuck turn's CTS. Cancelling aborts its request so the agent server skips its
        // snapshot save (a cancelled turn does not write) — archiving while that save was in flight could
        // otherwise let a late save land after the archive and resurrect the just-reset conversation. We cancel
        // directly (not via CancelAnyCurrentResponse) because reset needs await CancelAsync() for that guarantee
        // and deliberately DROPS the partial rather than committing it. Operate on a CAPTURED local, never the
        // field: the field could be nulled across the CancelAsync await (e.g. by a racing teardown), so
        // re-reading it to Dispose would risk a NullReferenceException; disposing the captured reference tears
        // down exactly this turn, and the field is dropped only if it still points at this same CTS. Reset is
        // the one CTS-retiring site outside CancelAnyCurrentResponse's choke point.
        CancellationTokenSource? inFlightCts = this.CurrentResponseCancellation;
        if (inFlightCts is not null)
        {
            await inFlightCts.CancelAsync();
            inFlightCts.Dispose();
            if (ReferenceEquals(this.CurrentResponseCancellation, inFlightCts) is true)
            {
                this.CurrentResponseCancellation = null;
            }
        }

        try
        {
            HttpClient httpClient = this.HttpClientFactory.CreateClient("agent");
            using HttpRequestMessage request = this.CreateAgentOpRequest(
                "reset", new StringContent("{}", Encoding.UTF8, "application/json"));

            using HttpResponseMessage response = await httpClient.SendAsync(request, CancellationToken.None);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            // A non-success reset (including a 409 when the archive lost a race to a concurrent turn) is
            // logged and the UI is left as-is, so the user is never shown an empty chat while the server
            // still holds the old transcript.
            this.Logger.LogWarning(ex, "New-conversation reset failed; keeping the current chat.");
            return;
        }
        finally
        {
            // Archive round-trip done (success or failure): re-enable sending.
            this.ResetInFlight = false;
        }

        // Server transcript archived — clear the local view to match. The in-flight turn (if any) was already
        // cancelled above, before the archive, so no late streamed update can repaint into the fresh view;
        // CurrentResponseMessage was already nulled there too.
        this.PendingApproval = null;
        this.ApprovalRememberConfirmVisible = false;
        this.OfflineNoticeMessage = null;
        this.AgentState = null;
        this.Messages.Clear();
        this.StatefulMessageCount = 0;

        // Rotate the conversation id now that the server transcript is archived — this is the point a genuinely
        // new conversation begins, so its turns form a distinct conversation in the traces. ThreadId is NOT
        // rotated (see the ConversationId property for why the two are decoupled).
        this.ConversationId = Guid.NewGuid().ToString();

        this.StateHasChanged();
    }

    /// <summary>
    /// Asks the server to persist a standing approval for <paramref name="toolCall"/> via
    /// <c>POST /approvals</c>. The server re-checks the human-only floor and canonicalizes the arguments
    /// itself (so the stored rule matches the auto-approval predicate). Returns <see langword="true"/> only
    /// when the server reports the grant was saved; any failure or a non-persistable tool returns
    /// <see langword="false"/> so the caller falls back to a one-time approval.
    /// </summary>
    private async Task<bool> PersistApprovalAsync(FunctionCallContent toolCall)
    {
        try
        {
            HttpClient httpClient = this.HttpClientFactory.CreateClient("agent");

            // Serialize the arguments to a JSON object so the record carries a JsonElement (symmetric with
            // the server's request shape); the server canonicalizes it with the same ArgCanonicalizer the
            // auto-approval predicate uses. A call with no arguments becomes an empty object.
            JsonElement arguments = JsonSerializer.SerializeToElement(
                toolCall.Arguments ?? new Dictionary<string, object?>(StringComparer.Ordinal));
            var body = new PersistApprovalRequest(toolCall.Name, arguments);
            using HttpRequestMessage request = this.CreateAgentOpRequest("approvals", JsonContent.Create(body));
            using HttpResponseMessage response = await httpClient.SendAsync(request, CancellationToken.None);

            if (response.IsSuccessStatusCode is false)
            {
                this.Logger.LogWarning(
                    "Saving standing approval for {Tool} returned {Status}; approving once instead.",
                    toolCall.Name,
                    response.StatusCode);
                return false;
            }

            PersistApprovalResult? result = await response.Content.ReadFromJsonAsync<PersistApprovalResult>(CancellationToken.None);
            if (result is { Persisted: true })
            {
                this.Logger.LogInformation("Standing approval saved for {Tool}.", toolCall.Name);
                return true;
            }

            this.Logger.LogInformation(
                "Standing approval not saved for {Tool} (reason: {Reason}); approving once instead.",
                toolCall.Name,
                result?.Reason ?? "unknown");
            return false;
        }
        catch (Exception ex)
        {
            this.Logger.LogWarning(ex, "Could not save standing approval for {Tool}; approving once instead.", toolCall.Name);
            return false;
        }
    }

    /// <summary>
    /// Body of the "remember this grant permanently" request sent to the server's approvals operation
    /// (<c>x-client-op: approvals</c>): the gated tool's name and the exact arguments it was called with, as a JSON object. The
    /// server canonicalizes the arguments itself (so the stored rule matches the auto-approval predicate).
    /// Serialized camelCase.
    /// </summary>
    /// <remarks>
    /// Intentionally independent twin of the server-side <c>PersistApprovalRequest</c> (a private record in
    /// <c>MuseLite\InvocationEndpoints.cs</c>, which deserializes this) — separate deployables over the
    /// <c>/approvals</c> op JSON, no shared contract. Same <c>{toolName, arguments}</c> wire shape; keep in sync
    /// when editing either.
    /// </remarks>
    private sealed record PersistApprovalRequest(string ToolName, JsonElement Arguments);

    /// <summary>
    /// The server's reply to a persist-approval request: whether the grant was stored, and a reason when it
    /// was not (today only a human-only tool, which can never receive a durable grant).
    /// </summary>
    /// <remarks>
    /// Intentionally independent twin of the server-side <c>PersistApprovalResult</c> (a private record in
    /// <c>MuseLite\InvocationEndpoints.cs</c>) — same <c>{persisted, reason}</c> wire shape, separate
    /// deployables; keep in sync when editing either.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1812:Avoid uninstantiated internal classes",
        Justification = "Instantiated by System.Text.Json when deserializing the /approvals response.")]
    private sealed record PersistApprovalResult(bool Persisted, string? Reason);
}
