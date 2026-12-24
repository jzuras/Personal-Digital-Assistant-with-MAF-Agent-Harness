using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace MuseLite;

/// <summary>
/// Builds the web-search tools from Exa's hosted MCP server, replacing the MAF harness's default
/// <c>HostedWebSearchTool</c> (which on the Azure/Foundry Responses endpoint is executed as Grounding
/// with Bing and billed separately per search). The returned tools are ordinary function tools, not
/// hosted-tool markers, so they replay cleanly under client-managed history and carry no Bing charge.
/// </summary>
internal static class ExaMcpTools
{
    // Exa's hosted MCP endpoint. The ?tools= list is LOAD-BEARING: an explicit list REPLACES Exa's
    // defaults, so every tool we want must be named here. We request the two keyless read-only defaults
    // (web_search_exa, web_fetch_exa) plus web_search_advanced_exa (date/domain/category filters,
    // highlights, summaries). The connection is keyless (Exa's free rate limit) unless an API key is
    // supplied; keyless access requires a direct IPv4 connection.
    private const string Endpoint =
        "https://mcp.exa.ai/mcp?tools=web_search_exa,web_fetch_exa,web_search_advanced_exa";

    // Hard cap on the startup MCP probe (connect + list). StreamableHttp does NOT honor
    // HttpClientTransportOptions.ConnectionTimeout (that bound is SSE-path only), so without an explicit
    // token a slow or half-responsive Exa would stall the server's cold start for ~100s (HttpClient's
    // default) or indefinitely on a stalled stream read. This timeout turns a stall into the intended
    // fail-soft (empty tool list), keeping boot bounded.
    private const int StartupTimeoutSeconds = 8;

    // Bound on disposing a discarded client (failure / no-tools paths). The StreamableHttp transport's
    // DisposeAsync sends a session-terminating HTTP DELETE with CancellationToken.None, so on a stalled
    // connection it would otherwise block ~HttpClient.Timeout — re-introducing, on teardown, the very
    // cold-start stall StartupTimeoutSeconds prevents. We wait only this long, then move on.
    private const int DisposeTimeoutSeconds = 3;

    // First-party allowlist of tools eligible to be added UN-GATED. The un-gated classification is
    // decided HERE, in our code — never trusted wholesale from whatever the remote server advertises.
    // This NAME match is the authoritative gate: a server-side change (an added or renamed tool) can
    // never splice an unapproved tool into the agent's un-gated set. The server's read-only annotation
    // is used only as a secondary tripwire — a tool on this list is dropped only if the server marks it
    // EXPLICITLY not read-only (a known tool declaring it now mutates). A missing annotation does NOT
    // drop it: availability must not hinge on the remote stamping an optional hint (see CreateAsync).
    private static HashSet<string> ExpectedReadOnlyToolNames { get; } =
        new(StringComparer.Ordinal)
        {
            "web_search_exa",
            "web_fetch_exa",
            "web_search_advanced_exa",
        };

    /// <summary>
    /// Stable log <see cref="EventId"/>s so an Azure Monitor / Application Insights alert can key on a
    /// fixed identifier instead of message wording. The "web search is OFF" signals to alert on are
    /// <see cref="Unavailable"/> (1001) and <see cref="NoAdmissibleTools"/> (1002); <see cref="Enabled"/>
    /// (1003) is the success heartbeat.
    /// </summary>
    private static class Events
    {
        /// <summary>Startup connect/list failed or timed out — web search unavailable this process.</summary>
        internal static EventId Unavailable { get; } = new(1001, "ExaWebSearchUnavailable");

        /// <summary>Connected, but no tool passed allowlist/read-only admission — web search off.</summary>
        internal static EventId NoAdmissibleTools { get; } = new(1002, "ExaWebSearchNoAdmissibleTools");

        /// <summary>Web search enabled with the admitted tools (success heartbeat).</summary>
        internal static EventId Enabled { get; } = new(1003, "ExaWebSearchEnabled");

        /// <summary>A returned tool was dropped because its name is not on the allowlist.</summary>
        internal static EventId DroppedUnexpectedName { get; } = new(1004, "ExaToolDroppedUnexpectedName");

        /// <summary>An allowlisted tool was dropped because the server marked it not read-only.</summary>
        internal static EventId DroppedNotReadOnly { get; } = new(1005, "ExaToolDroppedNotReadOnly");
    }

    /// <summary>
    /// Connects to Exa's hosted MCP server and returns its read-only web-search tools as
    /// <see cref="AITool"/>s for the agent. When <c>MuseLite:Exa:ApiKey</c> is set it is sent as the
    /// <c>x-api-key</c> header to lift the keyless free rate limit (a pure config change, no redeploy);
    /// absent, the connection is keyless. Only tools on the first-party allowlist are admitted (un-gated),
    /// and an allowlisted tool is dropped only if the server EXPLICITLY marks it not read-only; everything
    /// off the allowlist is dropped and logged. Fail-soft: a connection,
    /// listing, or timeout failure logs a warning and returns an empty list, so the assistant still boots
    /// (without web search) rather than stalling or crash-looping on a slow/unreachable Exa. The tool
    /// set is fetched ONCE at startup — if Exa is unavailable then, web search stays off until the
    /// process restarts.
    /// </summary>
    /// <param name="configuration">App configuration, for the optional Exa API key.</param>
    /// <param name="loggerFactory">Logger factory for the MCP client and the fail-soft warnings.</param>
    /// <param name="emailTools">Owner-notification sender; emailed (best-effort) when web search comes up unavailable.</param>
    /// <returns>The admitted Exa web-search tools, or an empty list if none could be obtained.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Startup fail-soft boundary: ANY failure connecting to or listing from the "
            + "external Exa MCP server (network, protocol, timeout, auth) must degrade to no-web-search "
            + "so the assistant still boots; the specific exception type does not change that outcome.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1848:Use the LoggerMessage delegates",
        Justification = "One-shot startup diagnostics (tool-admission drops + the fail-soft warning); "
            + "LoggerMessage source-generated delegates are over-engineering for code that runs once.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1873:Avoid potentially expensive logging",
        Justification = "The only logged arguments are a trivial List.Count read and a tool name on "
            + "one-shot startup lines; there is no expensive evaluation to guard behind IsEnabled.")]
    public static async Task<IReadOnlyList<AITool>> CreateAsync(
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        EmailTools emailTools)
    {
        var transportOptions = new HttpClientTransportOptions
        {
            Endpoint = new Uri(Endpoint),

            // Exa serves streamable-HTTP (probe-confirmed: text/event-stream responses + an mcp-session-id
            // header). Pin the mode instead of AutoDetect so the client does not first probe the legacy
            // SSE transport on every cold start.
            TransportMode = HttpTransportMode.StreamableHttp,
            Name = "Exa",
        };

        string? apiKey = configuration["MuseLite:Exa:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey) is false)
        {
            transportOptions.AdditionalHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["x-api-key"] = apiKey,
            };
        }

        ILogger logger = loggerFactory.CreateLogger(nameof(ExaMcpTools));
        using var startupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(StartupTimeoutSeconds));

        McpClient? client = null;
        try
        {
            var transport = new HttpClientTransport(transportOptions, loggerFactory);
            client = await McpClient.CreateAsync(
                transport,
                loggerFactory: loggerFactory,
                cancellationToken: startupTimeout.Token).ConfigureAwait(false);
            IList<McpClientTool> tools = await client.ListToolsAsync(
                cancellationToken: startupTimeout.Token).ConfigureAwait(false);

            var admitted = new List<AITool>(ExpectedReadOnlyToolNames.Count);
            foreach (McpClientTool tool in tools)
            {
                if (ExpectedReadOnlyToolNames.Contains(tool.Name) is false)
                {
                    logger.LogWarning(
                        Events.DroppedUnexpectedName,
                        "Dropping unexpected Exa MCP tool '{ToolName}' (not on the first-party allowlist).",
                        tool.Name);
                    continue;
                }

                // Drop only on an EXPLICIT not-read-only declaration; a missing hint (null) is admitted
                // on the strength of the name allowlist, so the feature cannot silently vanish if Exa
                // stops stamping the annotation.
                bool declaredMutating = tool.ProtocolTool.Annotations?.ReadOnlyHint is false;
                if (declaredMutating is true)
                {
                    logger.LogWarning(
                        Events.DroppedNotReadOnly,
                        "Dropping allowlisted Exa MCP tool '{ToolName}': server now marks it NOT read-only.",
                        tool.Name);
                    continue;
                }

                admitted.Add(tool);
            }

            if (admitted.Count is 0)
            {
                // Nothing admitted — the connected client is not rooted by an empty tool list, so dispose
                // it here rather than let it dangle until finalization. Web search is simply absent.
                await DisposeClientSafelyAsync(client).ConfigureAwait(false);
                logger.LogWarning(
                    Events.NoAdmissibleTools,
                    "Exa MCP returned no admissible web-search tools; continuing without web search.");
                await NotifyWebSearchUnavailableAsync(emailTools, logger, cause: null).ConfigureAwait(false);
            }
            else
            {
                // Success-side signal paired with the fail-soft warnings: each boot states plainly in the
                // hosted logs whether web search is on, so an absent-feature condition is not silent.
                logger.LogInformation(Events.Enabled, "Exa web search enabled: {Count} tool(s).", admitted.Count);
            }

            // When tools ARE admitted, the McpClientTool instances hold the McpClient and call through it;
            // they live for the app lifetime as part of the agent's tool list, which keeps the client
            // rooted. App lifetime — intentionally not disposed (process teardown closes the connection),
            // matching the logger-factory idiom in ServerComposition.
            return admitted;
        }
        catch (Exception ex)
        {
            // Dispose a client that connected before the failure (e.g. CreateAsync succeeded but
            // ListToolsAsync threw or timed out) — on this path it never joins the rooted tool list.
            if (client is not null)
            {
                await DisposeClientSafelyAsync(client).ConfigureAwait(false);
            }

            logger.LogWarning(
                Events.Unavailable,
                ex,
                "Exa MCP web-search tools unavailable at startup; continuing without web search.");
            await NotifyWebSearchUnavailableAsync(emailTools, logger, ex).ConfigureAwait(false);
            return [];
        }
    }

    /// <summary>
    /// Best-effort owner notification that web search is OFF for this process. <paramref name="cause"/> is
    /// the startup failure when Exa was unreachable (EventId 1001), or <see langword="null"/> when Exa
    /// connected but advertised no admissible tools (EventId 1002).
    /// </summary>
    /// <param name="emailTools">The owner-notification sender.</param>
    /// <param name="logger">Sink for a notification-delivery failure.</param>
    /// <param name="cause">The connect/list failure, or <see langword="null"/> for the no-admissible-tools case.</param>
    /// <returns>A task that completes when the best-effort send finishes or is skipped.</returns>
    private static async Task NotifyWebSearchUnavailableAsync(EmailTools emailTools, ILogger logger, Exception? cause)
    {
        string reason = cause is null
            ? "Exa connected at startup but returned no admissible web-search tools, so web search is OFF "
                + "for this process until it restarts. (Fail-soft path - the assistant still booted.)"
            : "Exa MCP web search could not be reached at startup, so web search is OFF for this process "
                + "until it restarts. (Fail-soft path - the assistant still booted.)\n\n"
                + EmailTools.DescribeError(cause);
        await emailTools.TryNotifyOwnerAsync("MuseLite web search UNAVAILABLE", reason, logger).ConfigureAwait(false);
    }

    /// <summary>
    /// Disposes a discarded MCP client without letting a stalled teardown block startup. The
    /// StreamableHttp transport's <c>DisposeAsync</c> sends a session-terminating HTTP DELETE with no
    /// cancellation token, so a dead/stalled connection would otherwise hang ~<c>HttpClient.Timeout</c>.
    /// The wait is bounded; on timeout the teardown is abandoned — the in-flight DELETE cannot be
    /// cancelled (the SDK threads no token into it), so it keeps running up to ~<c>HttpClient.Timeout</c>
    /// and, if it then faults, its exception goes unobserved (benign on .NET — an unobserved task
    /// exception does not crash). Best-effort by design — this only runs on paths where the client is
    /// thrown away.
    /// </summary>
    /// <param name="client">The client to dispose.</param>
    /// <returns>A task that completes when disposal finishes or the bound elapses.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Best-effort teardown of an already-discarded client: a timeout or transport "
            + "error while disposing must not affect startup, so every failure is swallowed.")]
    private static async Task DisposeClientSafelyAsync(McpClient client)
    {
        try
        {
            await client.DisposeAsync().AsTask()
                .WaitAsync(TimeSpan.FromSeconds(DisposeTimeoutSeconds)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Swallow — see the justification above.
        }
    }
}
