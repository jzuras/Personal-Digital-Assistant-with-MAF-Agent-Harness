using System.Text;
using MuseLite.UI.Models;
using Microsoft.Extensions.AI;

namespace MuseLite.UI.Components.Pages.Chat;

// Connection cluster: the two reachability probes (chat warm-up + the SOFT custom-operations probe), the
// background auto-reconnect loop, manual retry, and history hydration. See Chat.razor.cs for the shared
// state these read and write.
public partial class Chat
{
    /// <summary>Backoff bounds for the auto-reconnect loop.</summary>
    private const int InitialRetryDelayMs = 1_000;
    private const int MaxRetryDelayMs = 8_000;

    /// <summary>True when the custom operations are reachable, so history/reset/remember are available.</summary>
    private bool OperationsAvailable => this.OperationsConnection == ConnectionStatus.Online;

    /// <summary>True when the custom operations are unreachable — binds the disabled state of their dependent controls.</summary>
    private bool OperationsUnavailable => this.OperationsAvailable is false;

    /// <summary>
    /// True when a completed connectivity check says the client is not online — drives the connection banner
    /// and the input-disabled state. False until the first check returns (see <see cref="InitialConnectDone"/>),
    /// so a healthy startup never flashes a banner.
    /// </summary>
    private bool ConnectionPending => this.InitialConnectDone && this.Connection != ConnectionStatus.Online;

    /// <summary>CSS modifier class for the connection banner, by status.</summary>
    private string ConnectionCssClass => this.Connection switch
    {
        ConnectionStatus.Offline => "connection-offline",
        ConnectionStatus.Connecting => "connection-connecting",
        _ => "connection-online",
    };

    /// <summary>
    /// Makes one attempt to reach the agent by POSTing a no-op <c>x-client-warmup</c> invocation. A hosted
    /// Foundry agent exposes no client-reachable readiness endpoint, so this synthesizes one on the only
    /// path the gateway proxies (<c>invocations</c>): the server answers the header with <c>204</c> before
    /// the agent runs, so no model is called and no durable state is written — and the inbound request alone
    /// wakes a scaled-to-zero micro-VM, so a reachable agent is also a warm one for the first real turn. Any
    /// HTTP response means reachable; a connection-level failure (<see cref="HttpRequestException"/> with no
    /// status, or a timeout) means not. Pure I/O with no component-state mutation, safe to call from the
    /// background loop; callers apply the result on the render thread. Identical local and hosted.
    /// </summary>
    private async Task<bool> WarmUpAgentAsync(CancellationToken cancellationToken)
    {
        try
        {
            string endpoint = this.Configuration["AgentEndpoint"] ?? "invocations";
            string query = this.Configuration["AgentEndpointQuery"] ?? string.Empty;
            HttpClient httpClient = this.HttpClientFactory.CreateClient("agent");

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}{query}")
            {
                // A minimal body is enough — the probe confirmed the gateway forwards it and the server's
                // warm-up middleware short-circuits before the body is even parsed.
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("x-client-warmup", "true");

            using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken);
            this.Logger.LogDebug("Agent warm-up returned {Status}.", (int)response.StatusCode);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested is true)
        {
            // Our own cancellation (disposing, or a manual retry restarting the loop); not a reachability
            // signal. The caller discards this.
            return false;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null)
        {
            // No HTTP status => the request never reached the agent (connection refused / DNS / socket): the
            // "agent not running yet" signal. Logged once on the state transition, not per retry attempt.
            return false;
        }
        catch (TaskCanceledException)
        {
            // HttpClient request timeout (distinct from our own cancellation above) => unreachable.
            return false;
        }
    }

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
        catch (Exception ex)
        {
            // Reached the server but the history call itself failed (e.g. a non-success status from
            // EnsureSuccessStatusCode). Don't treat as offline over a data error — reachable, empty chat.
            this.Logger.LogWarning(ex, "History hydration failed; starting with an empty chat.");
            return new OperationsProbe(Reached: true, History: null, Errored: true);
        }
    }

    /// <summary>
    /// Applies a <see cref="WarmUpAgentAsync"/> result to the agent's <see cref="Connection"/> state. This
    /// is the chat gate — offline/connecting disables input. Must run on the render thread.
    /// </summary>
    private void ApplyAgentReachability(bool reached)
    {
        if (reached is false)
        {
            // Log the outage once, on entering offline — the loop probes repeatedly and we do not want a
            // line per attempt. (A mid-turn drop logs its own message and sets Offline before reaching here,
            // so this will not double-log that case.)
            if (this.Connection != ConnectionStatus.Offline)
            {
                this.Logger.LogInformation("Agent not reachable; retrying until it returns.");
            }

            this.Connection = ConnectionStatus.Offline;
            return;
        }

        // Coming back from an outage: one line to mark recovery (skipped on the first successful connect,
        // where the status is still Connecting rather than Offline).
        if (this.Connection == ConnectionStatus.Offline)
        {
            this.Logger.LogInformation("Agent reachable again.");
        }

        // Recovering from a mid-turn drop: update the stale "Reconnecting…" notice so it tells the user
        // their message was not delivered and should be resent (we never auto-resend — double-send risk).
        if (this.OfflineNoticeMessage is not null)
        {
            this.MarkOfflineNoticeReconnected();
        }

        this.Connection = ConnectionStatus.Online;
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
    /// Rewrites the held "went offline" notice from its reconnecting text to a resend hint, now that the
    /// server is reachable again, and releases the reference.
    /// </summary>
    private void MarkOfflineNoticeReconnected()
    {
        ChatMessage notice = this.OfflineNoticeMessage!;
        TextContent? text = notice.Contents.OfType<TextContent>().FirstOrDefault();
        if (text is not null)
        {
            // Two things to get right here. (1) Be DEFINITE that no reply will arrive for this turn: a
            // response only streams back on the original request, which died with the connection; the
            // reconnect path just re-probes /history and never re-requests or delivers the lost turn's
            // reply, and we don't re-hydrate on reconnect. So "if there's no response" would be misleading —
            // there won't be one; resending is the only way forward. (2) HEDGE on receipt: the drop doesn't
            // tell us whether the server received (or even processed and stored) the turn before dying, so a
            // resend may duplicate it (we don't do idempotent dedup).
            text.Text = "The connection dropped during this message, so no reply will arrive for it. The "
                + "assistant may or may not have received it — resend to continue (if it did receive the "
                + "first one, resending could duplicate it in the assistant's history).";
        }

        ChatMessageItem.NotifyChanged(notice);
        this.OfflineNoticeMessage = null;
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

    /// <summary>Starts (or restarts) the background auto-reconnect loop.</summary>
    private void StartConnectionLoop()
    {
        this.CancelConnectionLoop();
        this.ConnectionLoopCancellation = new CancellationTokenSource();
        this.ConnectionLoopTask = this.RunConnectionLoopAsync(this.ConnectionLoopCancellation.Token);
    }

    /// <summary>
    /// Runs both reachability checks with exponential backoff until BOTH are online, applying each result on
    /// the render thread. Re-probes only the check(s) not already online — so a healthy agent is never
    /// re-warmed on the operations' account (no steady-state warm-up heartbeat), and vice-versa. The first
    /// iteration runs immediately (local connects flip fast); failures back off. Runs in the background.
    /// </summary>
    private async Task RunConnectionLoopAsync(CancellationToken cancellationToken)
    {
        int delayMs = 0;
        while (cancellationToken.IsCancellationRequested is false)
        {
            if (delayMs > 0)
            {
                try
                {
                    await Task.Delay(delayMs, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            bool agentReached = this.Connection == ConnectionStatus.Online
                || await this.WarmUpAgentAsync(cancellationToken);
            OperationsProbe? operationsProbe = this.OperationsConnection == ConnectionStatus.Online
                ? null
                : await this.ProbeOperationsAsync(cancellationToken);

            // CA1508: the analyzer wrongly concludes this is always false. The token can be cancelled during
            // the probe awaits (dispose, or a manual retry restarting the loop); the probes swallow that
            // cancellation, so this guard is what stops a stale result being applied to a torn-down component.
#pragma warning disable CA1508
            if (cancellationToken.IsCancellationRequested is true)
#pragma warning restore CA1508
            {
                return;
            }

            try
            {
                await this.InvokeAsync(() =>
                {
                    this.ApplyAgentReachability(agentReached);
                    if (operationsProbe is { } probe)
                    {
                        this.ApplyOperationsProbe(probe);
                    }

                    this.StateHasChanged();
                });
            }
            catch (ObjectDisposedException)
            {
                // The renderer/circuit was torn down (e.g. a prerender instance, or the user navigated away)
                // while the loop was running. Nothing more to do.
                return;
            }

            if (this.Connection == ConnectionStatus.Online && this.OperationsConnection == ConnectionStatus.Online)
            {
                return;
            }

            delayMs = (delayMs == 0) ? InitialRetryDelayMs : Math.Min(delayMs * 2, MaxRetryDelayMs);
        }
    }

    /// <summary>Manual "Retry now" from the offline banner: re-probe both back ends immediately, resuming auto-retry if either is still down.</summary>
    private async Task RetryNowAsync()
    {
        this.CancelConnectionLoop();
        if (this.Connection != ConnectionStatus.Online)
        {
            this.Connection = ConnectionStatus.Connecting;
        }

        bool agentReached = this.Connection == ConnectionStatus.Online
            || await this.WarmUpAgentAsync(CancellationToken.None);
        OperationsProbe? operationsProbe = this.OperationsConnection == ConnectionStatus.Online
            ? null
            : await this.ProbeOperationsAsync(CancellationToken.None);

        this.ApplyAgentReachability(agentReached);
        if (operationsProbe is { } probe)
        {
            this.ApplyOperationsProbe(probe);
        }

        if (this.Connection != ConnectionStatus.Online || this.OperationsConnection != ConnectionStatus.Online)
        {
            this.StartConnectionLoop();
        }
    }

    /// <summary>Cancels and disposes the current reconnect loop's token source, if any.</summary>
    private void CancelConnectionLoop()
    {
        if (this.ConnectionLoopCancellation is not null)
        {
            this.ConnectionLoopCancellation.Cancel();
            this.ConnectionLoopCancellation.Dispose();
            this.ConnectionLoopCancellation = null;
        }
    }

    /// <summary>
    /// True if <paramref name="exception"/> (or something in its inner chain) is a connection-level
    /// failure — an <see cref="HttpRequestException"/> with no HTTP status, or a socket error — i.e. the
    /// server could not be reached, as opposed to the server responding with an error.
    /// </summary>
    private static bool IsConnectionFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: null })
            {
                return true;
            }

            if (current is System.Net.Sockets.SocketException)
            {
                return true;
            }
        }

        return false;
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
