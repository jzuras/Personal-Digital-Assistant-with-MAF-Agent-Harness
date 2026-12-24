using System.Text;
using Azure.Identity;
using MuseLite.UI.Models;
using Microsoft.Extensions.AI;

namespace MuseLite.UI.Components.Pages.Chat;

// Custom-operations cluster: the SOFT reachability probe for the server's durable operations (history /
// reset / remember) and the history hydration it doubles as. Split out of Chat.Connection.cs (which keeps
// the chat warm-up, the reconnect loop, and manual retry) so each file stays a cohesive unit. These are
// SOFT — they degrade only their dependent features and never gate chat. See Chat.razor.cs for the shared
// state these read and write.
public partial class Chat
{
    /// <summary>True when the custom operations are reachable, so history/reset/remember are available.</summary>
    private bool OperationsAvailable => this.OperationsConnection == ConnectionStatus.Online;

    /// <summary>True when the custom operations are unreachable — binds the disabled state of their dependent controls.</summary>
    private bool OperationsUnavailable => this.OperationsAvailable is false;

    /// <summary>
    /// Builds a POST to the agent's <c>/invocations</c> route carrying an <c>x-client-op</c> header — the
    /// gateway-legal way the client reaches the server's custom durable operations (history / reset /
    /// approvals). The protocol-only hosted gateway refuses sibling routes like <c>/history</c>, but forwards
    /// the <c>x-client-*</c> namespace, and the server dispatches on this header before any chat parsing. Uses
    /// the same endpoint + query + bearer auth as chat (the <c>"agent"</c> client), so one config value and
    /// one auth path cover chat and the custom ops in every environment.
    /// </summary>
    /// <param name="op">The operation name (<c>history</c> / <c>reset</c> / <c>approvals</c>).</param>
    /// <param name="content">The request body, or <see langword="null"/> for a body-less op.</param>
    /// <returns>The request message; the caller owns disposal and sends it on the <c>"agent"</c> client.</returns>
    private HttpRequestMessage CreateAgentOpRequest(string op, HttpContent? content)
    {
        string endpoint = this.Configuration["AgentEndpoint"] ?? "invocations";
        string query = this.Configuration["AgentEndpointQuery"] ?? string.Empty;
        var request = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}{query}") { Content = content };
        request.Headers.TryAddWithoutValidation("x-client-op", op);
        return request;
    }

    /// <summary>
    /// Makes one attempt to reach the server's history operation (POST <c>/invocations</c> with
    /// <c>x-client-op: history</c>). Reaching it (any HTTP response, including an empty history) means the
    /// server's custom ops are up; a connection-level failure means they are not. The call doubles as
    /// hydration: a clean reach carries the stored transcript back. Pure I/O with no component-state
    /// mutation, safe to call from the background loop; callers apply the result via
    /// <see cref="ApplyOperationsProbe"/> on the render thread. This state is SOFT — it never gates chat, only
    /// the features that depend on it (history / reset / remember).
    /// </summary>
    private async Task<OperationsProbe> ProbeOperationsAsync(CancellationToken cancellationToken)
    {
        try
        {
            HttpClient httpClient = this.HttpClientFactory.CreateClient("agent");
            using HttpRequestMessage request = this.CreateAgentOpRequest(
                "history", new StringContent("{}", Encoding.UTF8, "application/json"));

            using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            var history = await response.Content.ReadFromJsonAsync<List<HistoryMessage>>(cancellationToken);
            return new OperationsProbe(Reached: true, History: history, Errored: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested is true)
        {
            // Our own cancellation; the caller discards this. Not a reachability signal.
            return new OperationsProbe(Reached: false, History: null, Errored: false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null)
        {
            // No HTTP status => the request never reached the server (connection refused / DNS / socket).
            // Logged once on the state transition, not per retry attempt.
            return new OperationsProbe(Reached: false, History: null, Errored: false);
        }
        catch (TaskCanceledException)
        {
            // HttpClient request timeout => unreachable.
            return new OperationsProbe(Reached: false, History: null, Errored: false);
        }
        catch (AuthenticationFailedException)
        {
            // The bearer token could not be acquired — the same credential failure the chat warm-up reports
            // (see WarmUpAgentAsync). This is NOT a data error, so don't fall into the generic catch below
            // (which would dump the whole DefaultAzureCredential chain and, worse, mark the ops "reachable").
            // Report unreachable so the dependent features disable cleanly; the chat-side auth banner/log is
            // the single breadcrumb. Covers CredentialUnavailableException (a subtype).
            return new OperationsProbe(Reached: false, History: null, Errored: false);
        }
        catch (Exception ex)
        {
            // Reached the server but the history call itself failed (e.g. a non-success status from
            // EnsureSuccessStatusCode). Don't treat as offline over a data error — reachable, empty chat.
            this.Logger.LogWarning(ex, "History hydration failed; starting with an empty chat.");
            return new OperationsProbe(Reached: true, History: null, Errored: true);
        }
    }

    /// <summary>
    /// Applies a <see cref="ProbeOperationsAsync"/> result to the <see cref="OperationsConnection"/> state
    /// and, on the first clean reach, paints the hydrated transcript. The operations are SOFT — this never
    /// touches the chat gate. Must run on the render thread.
    /// </summary>
    private void ApplyOperationsProbe(OperationsProbe probe)
    {
        if (probe.Reached is false)
        {
            if (this.OperationsConnection != ConnectionStatus.Offline)
            {
                this.Logger.LogInformation(
                    "Custom operations not reachable; history/reset/remember are unavailable until they return.");
            }

            this.OperationsConnection = ConnectionStatus.Offline;
            return;
        }

        if (this.OperationsConnection == ConnectionStatus.Offline)
        {
            this.Logger.LogInformation("Custom operations reachable again.");
        }

        // Hydrate the stored transcript only on the FIRST successful reach, and never after the
        // user has started a turn (AddUserMessageAsync also sets InitialHydrationDone) — otherwise a late
        // or reconnect hydration would repaint prior history on top of the live conversation.
        if (probe.Errored is false && this.InitialHydrationDone is false)
        {
            this.ApplyHydratedHistory(probe.History);
        }

        this.InitialHydrationDone = true;
        this.OperationsConnection = ConnectionStatus.Online;
    }

    /// <summary>
    /// Paints the server's stored transcript into the chat so a freshly-opened client shows the whole
    /// conversation instead of starting blank. The server owns history (one durable context); this appends
    /// the minimal {role, text} projection returned by its <c>/history</c> endpoint.
    /// </summary>
    private void ApplyHydratedHistory(List<HistoryMessage>? history)
    {
        if (history is not { Count: > 0 })
        {
            return;
        }

        foreach (HistoryMessage item in history)
        {
            ChatRole role = (string.Equals(item.Role, "user", StringComparison.Ordinal) is true)
                ? ChatRole.User
                : ChatRole.Assistant;
            var message = new ChatMessage(role, item.Text);

            // Re-attach an inline image gallery the server reconstructed for this answer from the stored
            // show_images result — the same AdditionalProperties stash the live streaming path sets, so
            // ChatMessageItem renders the gallery beneath the hydrated answer exactly as it did live.
            if (item.Images is { Images.Count: > 0 } hydratedImages)
            {
                message.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                message.AdditionalProperties[ImagesPropertyKey] = hydratedImages;
            }

            this.Messages.Add(message);
        }

        // The server already holds this history, so it must NOT be re-sent as new input on the next
        // turn. Advance the delta checkpoint past the hydrated messages (BuildOutboundMessages sends
        // only the messages after statefulMessageCount).
        this.StatefulMessageCount = this.Messages.Count;
    }

    /// <summary>
    /// Minimal display projection returned by the server's history operation (<c>x-client-op: history</c>):
    /// a role (<c>"user"</c> / <c>"assistant"</c>), the message text, and any inline image gallery the server
    /// reconstructed for an assistant answer (<see cref="ImageResult"/>, <see langword="null"/> when none).
    /// </summary>
    /// <remarks>
    /// Intentionally independent twin of the server-side <c>MuseLite.DurableContext.HistoryMessage</c> (the type
    /// this deserializes) — separate deployables over the history op's JSON, no shared contract. Same
    /// <c>{role, text, images?}</c> wire shape; each side references its own <c>ImageResult</c> copy. Keep in
    /// sync when editing either.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1812:Avoid uninstantiated internal classes",
        Justification = "Instantiated by System.Text.Json when deserializing the history operation's response.")]
    private sealed record HistoryMessage(string Role, string Text, ImageResult? Images = null);

    /// <summary>Result of one <see cref="ProbeOperationsAsync"/> attempt.</summary>
    /// <param name="Reached">True if the server responded at all (even with an empty history).</param>
    /// <param name="History">The hydrated transcript when the probe reached cleanly; otherwise null.</param>
    /// <param name="Errored">True if the server was reached but the history call itself failed.</param>
    private readonly record struct OperationsProbe(bool Reached, List<HistoryMessage>? History, bool Errored);
}
