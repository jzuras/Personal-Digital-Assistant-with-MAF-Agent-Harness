using Azure.Identity;
using Microsoft.Extensions.AI;

namespace MuseLite.UI.Components.Pages.Chat;

// Connection cluster: the chat warm-up reachability probe (the hard gate), the background auto-reconnect
// loop that drives both it and the SOFT custom-operations probe, and manual retry. The custom-operations
// probe + history hydration it performs live in Chat.Operations.cs. See Chat.razor.cs for the shared state
// these read and write.
public partial class Chat
{
    /// <summary>Backoff bounds for the auto-reconnect loop.</summary>
    private const int InitialRetryDelayMs = 1_000;
    private const int MaxRetryDelayMs = 8_000;

    /// <summary>
    /// True when a completed connectivity check says the client is not online — drives the connection banner
    /// and the input-disabled state. False until the first check returns (see <see cref="InitialConnectDone"/>),
    /// so a healthy startup never flashes a banner.
    /// </summary>
    private bool ConnectionPending => this.InitialConnectDone && this.Connection != ConnectionStatus.Online;

    /// <summary>
    /// The configured Entra scope the agent token is requested for (e.g. <c>api://&lt;client-id&gt;/.default</c>),
    /// surfaced in the auth-failure banner and log so the remediation can name the exact resource. Falls back
    /// to a generic phrase when unset (the anonymous local target never reaches the auth-failure path).
    /// </summary>
    private string AgentAuthScope => this.Configuration["AgentAuthScope"] ?? "the agent's API";

    /// <summary>CSS modifier class for the connection banner, by status.</summary>
    private string ConnectionCssClass => this.Connection switch
    {
        ConnectionStatus.Offline => "connection-offline",
        ConnectionStatus.Connecting => "connection-connecting",
        ConnectionStatus.AuthFailed => "connection-auth-failed",
        _ => "connection-online",
    };

    /// <summary>
    /// Makes one attempt to reach the agent by POSTing a no-op <c>x-client-warmup</c> invocation, returning
    /// a three-way outcome. A hosted agent exposes no client-reachable readiness endpoint, so this synthesizes
    /// one on the only path the gateway proxies (<c>invocations</c>): the server answers the header with
    /// <c>204</c> before the agent runs, so no model is called and no durable state is written — and the
    /// inbound request alone wakes a scaled-to-zero micro-VM, so a reachable agent is also a warm one for the
    /// first real turn.
    /// <para>
    /// Only a <c>2xx</c> is <see cref="AgentReachability.Online"/>. A token that cannot be acquired
    /// client-side, or an edge rejection (<c>401</c>/<c>403</c>), is <see cref="AgentReachability.AuthFailed"/>
    /// — a credential/authorization problem that retrying the same token will not clear, so it is surfaced
    /// distinctly rather than as a transient outage. Everything else — a connection-level failure
    /// (<see cref="HttpRequestException"/> with no status, or a timeout) or any other non-success status
    /// (e.g. a stale-bits <c>404</c> or a crash/cold-start <c>503</c>) — is <see cref="AgentReachability.Unreachable"/>,
    /// which the loop keeps retrying with backoff.
    /// </para>
    /// Pure I/O with no component-state mutation, safe to call from the background loop; callers apply the
    /// result on the render thread. Identical local and hosted.
    /// </summary>
    private async Task<AgentReachability> WarmUpAgentAsync(CancellationToken cancellationToken)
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

            if (response.IsSuccessStatusCode is true)
            {
                return AgentReachability.Online;
            }

            // For an auth-protected agent, 401 = the request was rejected as unauthenticated / with an
            // invalid token, and 403 = authenticated but not authorized for this agent. Both are credential /
            // authorization problems the user must fix (sign in, get authorized), so they map to AuthFailed
            // rather than looking like a transient outage.
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized
                or System.Net.HttpStatusCode.Forbidden)
            {
                return AgentReachability.AuthFailed;
            }

            // Any other non-success status (e.g. a 404 for an unmapped route, or a 5xx from a server that is
            // up but not serving a usable agent): reached the server but got no usable response — treat as
            // unreachable so the loop keeps retrying.
            return AgentReachability.Unreachable;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested is true)
        {
            // Our own cancellation (disposing, or a manual retry restarting the loop); not a reachability
            // signal. The caller discards this.
            return AgentReachability.Unreachable;
        }
        catch (AuthenticationFailedException)
        {
            // The bearer token could not be acquired at all — DefaultAzureCredential threw before any HTTP
            // call (not signed in, consent missing/revoked, the API not exposed, or the dev client's id
            // changed). Also covers CredentialUnavailableException (a subtype). This is the case that
            // previously went uncaught and left the banner stuck on "Connecting…" forever. The actionable
            // one-liner is logged once on the state transition (ApplyAgentReachability).
            return AgentReachability.AuthFailed;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null)
        {
            // No HTTP status => the request never reached the agent (connection refused / DNS / socket): the
            // "agent not running yet" signal. Logged once on the state transition, not per retry attempt.
            return AgentReachability.Unreachable;
        }
        catch (TaskCanceledException)
        {
            // HttpClient request timeout (distinct from our own cancellation above) => unreachable.
            return AgentReachability.Unreachable;
        }
    }

    /// <summary>
    /// Applies a <see cref="WarmUpAgentAsync"/> outcome to the agent's <see cref="Connection"/> state. This
    /// is the chat gate — any non-online state disables input. Must run on the render thread.
    /// </summary>
    private void ApplyAgentReachability(AgentReachability outcome)
    {
        if (outcome != AgentReachability.Online)
        {
            // A non-online outcome is either a plain connectivity failure (Offline — the loop keeps retrying)
            // or an authentication/authorization failure (AuthFailed — a token could not be acquired or was
            // rejected at the edge). Log once on entering each state — the loop probes repeatedly and we do
            // not want a line per attempt. (A mid-turn drop logs its own message and sets Offline before
            // reaching here, so this will not double-log that case.)
            ConnectionStatus target = (outcome == AgentReachability.AuthFailed)
                ? ConnectionStatus.AuthFailed
                : ConnectionStatus.Offline;

            if (this.Connection != target)
            {
                if (target == ConnectionStatus.AuthFailed)
                {
                    this.Logger.LogWarning(
                        "Agent authentication failed: could not acquire a token for {Scope}. Two common "
                        + "local-dev causes: (1) you are not signed in to the Azure CLI — run az login; or "
                        + "(2) the Azure CLI (app id 04b07795-8ddb-461a-bbee-02f9e1bf7b46) is not listed in "
                        + "this API's authorized client applications — add it there. Otherwise confirm you "
                        + "are signed in to the correct tenant.",
                        this.AgentAuthScope);
                }
                else
                {
                    this.Logger.LogInformation("Agent not reachable; retrying until it returns.");
                }
            }

            this.Connection = target;
            return;
        }

        // Coming back from a non-online state: one line to mark recovery (skipped on the first successful
        // connect, where the status is still Connecting rather than Offline/AuthFailed).
        if (this.Connection is ConnectionStatus.Offline or ConnectionStatus.AuthFailed)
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

            AgentReachability agentReachability = (this.Connection == ConnectionStatus.Online)
                ? AgentReachability.Online
                : await this.WarmUpAgentAsync(cancellationToken);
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
                    this.ApplyAgentReachability(agentReachability);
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

        AgentReachability agentReachability = (this.Connection == ConnectionStatus.Online)
            ? AgentReachability.Online
            : await this.WarmUpAgentAsync(CancellationToken.None);
        OperationsProbe? operationsProbe = this.OperationsConnection == ConnectionStatus.Online
            ? null
            : await this.ProbeOperationsAsync(CancellationToken.None);

        this.ApplyAgentReachability(agentReachability);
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

    /// <summary>Three-way outcome of one <see cref="WarmUpAgentAsync"/> attempt.</summary>
    private enum AgentReachability
    {
        /// <summary>The server answered the warm-up with a 2xx — reachable and usable.</summary>
        Online,

        /// <summary>No usable response: a connection-level failure, a timeout, or a non-auth error status.</summary>
        Unreachable,

        /// <summary>
        /// A bearer token could not be acquired client-side, or the edge rejected it (401/403). An
        /// authentication/authorization problem, not a transient outage.
        /// </summary>
        AuthFailed,
    }
}
