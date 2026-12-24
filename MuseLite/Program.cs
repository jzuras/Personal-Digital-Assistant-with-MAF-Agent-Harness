using Azure.Identity;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hosting.AGUI.AspNetCore;
using Microsoft.Extensions.AI;
using Microsoft.OpenTelemetry;
using OpenTelemetry.Trace;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace MuseLite;

#pragma warning disable OPENAI001 // Suppress experimental API warnings for Responses API usage.
#pragma warning disable MAAI001 // Suppress experimental API warnings for FileAccessStore.

internal static class Program
{

    public static async Task Main(string[] args)
    {
        // Opt into GenAI message-content (prompt/response) capture in the exported spans via the
        // OpenTelemetry GenAI sensitive-data environment variable. This must be set before the host builds
        // so it is in place before the agent's telemetry wrapper initializes (setting it later has no
        // effect). Set only as a default — any host/platform-provided value wins, so a deployment can turn
        // it off by supplying "false". Captured content is what powers the trace "user view" and feeds
        // evaluation. SINGLE-USER POSTURE: this records conversation content to Application Insights; it is
        // enabled deliberately and is acceptable only because this is an owner-only assistant.
        if (Environment.GetEnvironmentVariable("OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT") is null)
        {
            Environment.SetEnvironmentVariable("OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT", "true");
        }

        var builder = WebApplication.CreateBuilder(args);

        // Load Azure App Configuration (see LoadAppConfiguration for the two connection modes and why it is
        // skipped when neither is set). 
        Program.LoadAppConfiguration(builder);

        // AgenticUI from dojo
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Add(AGUIDojoServerSerializerContext.Default));

        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        jsonOptions.TypeInfoResolverChain.Add(AGUIDojoServerSerializerContext.Default);

        jsonOptions.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
        var server = await ServerComposition.CreateAsync(builder, jsonOptions);

        builder.Services.AddHttpClient().AddLogging();

        string[] allowedOrigins = builder.Configuration.GetSection("MuseLite:Cors:AllowedOrigins").Get<string[]>() ?? [];
        builder.Services.AddCors(options =>
            options.AddDefaultPolicy(policy =>
                policy.WithOrigins(allowedOrigins)
                    .AllowAnyHeader()
                    .AllowAnyMethod()));

        builder.Services.AddAGUIServer();

        // OpenTelemetry -> Azure Monitor / Application Insights (host-neutral, config-gated; see
        // ConfigureOpenTelemetry). Registered before Build so the exporter and sources are in place.
        Program.ConfigureOpenTelemetry(builder);

        var app = builder.Build();

        // Map the agent to OpenAI-compatible /responses endpoints
        app.MapOpenAIResponses(server.Agent);

        // Request pipeline + endpoint mounts. ORDER IS LOAD-BEARING (warm-up -> client-op dispatch -> payload
        // adapter -> explicit UseRouting -> AG-UI mount); the rationale for each step, and especially why
        // UseRouting must follow the adapter, lives in ConfigureRequestPipeline.
        ConfigureRequestPipeline(app, server, jsonOptions);

        await app.RunAsync();
    }

    /// <summary>
    /// Loads Azure App Configuration into the builder (it overrides local appsettings.json because the other
    /// providers are added first by CreateBuilder()). Two ways to connect: a connection string (local dev; its
    /// presence/absence is the on/off switch for App Config), or an endpoint URI authenticated with the running
    /// identity via DefaultAzureCredential (keyless: a managed/agent identity when hosted, your dev identity
    /// when running locally — the identity must hold the "App Configuration Data Reader" data-plane role on the
    /// store). If neither is set, App Configuration is skipped and only local appsettings.json is used.
    /// </summary>
    /// <param name="builder">The web application builder whose configuration is augmented.</param>
    private static void LoadAppConfiguration(WebApplicationBuilder builder)
    {
        var connectionString = builder.Configuration.GetConnectionString("AppConfig");
        var endpoint = builder.Configuration["AppConfig:Endpoint"];
        if (string.IsNullOrEmpty(connectionString) is false || string.IsNullOrEmpty(endpoint) is false)
        {
            builder.Configuration.AddAzureAppConfiguration(options =>
            {
                if (string.IsNullOrEmpty(connectionString) is false)
                {
                    options.Connect(connectionString);
                }
                else if (string.IsNullOrEmpty(endpoint) is false)
                {
                    options.Connect(new Uri(endpoint), new DefaultAzureCredential());
                }

                // Load all keys that start with "MuseLite:"
                options.Select("MuseLite:*")
                       // Configure to reload configuration if the registered sentinel key is modified.
                       .ConfigureRefresh(refreshOptions =>
                            refreshOptions.Register("MuseLite:Settings:Sentinel", refreshAll: true));

                options.UseFeatureFlags(featureFlagOptions =>
                {
                    featureFlagOptions.Select("MuseLite:*");
                });
            });
        }
    }

    /// <summary>
    /// Exports OpenTelemetry to Azure Monitor / Application Insights. Host-neutral and config-gated: wired
    /// only when APPLICATIONINSIGHTS_CONNECTION_STRING is present (the host sets it), a no-op otherwise, so
    /// no host-specific code is needed and local runs are unaffected. Logs, metrics and the harness's
    /// agent/chat gen_ai spans are exported on every host; on a Foundry hosted agent the agent spans are
    /// consequently exported twice (also by the platform) — a deliberate, load-bearing trade-off (required
    /// by the conversation.id eval tag), see the inline comment.
    /// Message-content capture is controlled by the GenAI sensitive-data environment variable set at the
    /// top of Main.
    /// </summary>
    /// <param name="builder">The web application builder whose telemetry pipeline is configured.</param>
    private static void ConfigureOpenTelemetry(WebApplicationBuilder builder)
    {
        if (string.IsNullOrEmpty(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]) is true)
        {
            return;
        }

        // Register the harness's gen_ai sources so this process's exporter forwards the agent (invoke_agent)
        // and chat spans. (Partly belt-and-suspenders: the Microsoft OpenTelemetry distro also auto-captures
        // these MAF sources.)
        //
        // LOAD-BEARING DUPLICATION ON A FOUNDRY HOSTED AGENT: there, the Foundry platform runtime runs its
        // own OpenTelemetry pipeline (which we do not configure and cannot reach) and ALSO exports these
        // gen_ai spans (stamped gen_ai.provider.name=microsoft.foundry) to the same Application Insights, so
        // every agent/chat turn is exported twice — once by the platform, once by this process
        // (gen_ai.provider.name=openai). It is invisible in the Foundry trace view (which dedupes by
        // provider); the cost is extra agent-span ingestion on the hosted path only. This dup CANNOT be
        // filtered away: a span processor sees only OUR pipeline, and OUR copy is the only one carrying the
        // gen_ai.conversation.id eval tag (set by the processor below) — the platform's untagged copy is the
        // one we would want to drop, and it is unreachable. So dropping our gen_ai span export would delete
        // conversation.id on this host, not fix the dup. The dup is therefore kept deliberately: the only way
        // to remove it is an upstream, supported way to set conversation.id WITHOUT going through
        // ChatOptions.ConversationId (which is the Responses previous_response_id and 400s under store=false)
        // — that does not exist in the current libraries. It also CANNOT be dodged by skipping this AddSource:
        // the distro auto-captures these MAF sources regardless. (App Service has no platform instrumentation,
        // so there this process is the sole exporter and there is no duplication.)
        const string agentSource = "Experimental.Microsoft.Agents.AI";
        const string chatSource = "Experimental.Microsoft.Extensions.AI";

        // The enriching processor stamps gen_ai.conversation.id (parked per-run in an AsyncLocal by
        // ConversationIdTaggingAgent) onto the two gen_ai sources' spans so a trace backend can group a
        // conversation's turns for multi-turn evaluation. It is done at the span level rather than via
        // ChatOptions.ConversationId — see ConversationIdScope for why.
        builder.Services.AddOpenTelemetry()
            .WithTracing(tracing => tracing
                .AddSource(agentSource)
                .AddSource(chatSource)
                .AddProcessor(new ConversationIdEnrichingProcessor(agentSource, chatSource)))
            .WithMetrics(metrics => metrics.AddMeter(agentSource).AddMeter(chatSource));

        // Logs + infrastructure telemetry (ILogger -> Application Insights) export in every host; the Azure
        // Monitor exporter auto-detects from APPLICATIONINSIGHTS_CONNECTION_STRING.
        builder.UseMicrosoftOpenTelemetry();
    }

    /// <summary>
    /// Wires the request pipeline and endpoint mounts. The order here is load-bearing — see the UseRouting
    /// comment for why the explicit routing call must follow the payload adapter.
    /// </summary>
    /// <param name="app">The built web application.</param>
    /// <param name="server">The composed assistant server (agent + durable stores).</param>
    /// <param name="jsonOptions">The serializer options used by the client state-operation dispatch.</param>
    private static void ConfigureRequestPipeline(WebApplication app, AssistantServer server, JsonSerializerOptions jsonOptions)
    {
        app.UseCors();

        // Warm-up short-circuit — answered here, BEFORE the AG-UI handler, so it never reaches the model or
        // the durable session. A hosted Foundry agent exposes no client-reachable readiness endpoint (the
        // platform /readiness probe is not proxied to callers), so the client probes availability by POSTing a
        // no-op "warm-up" invocation carrying this header. The x-client-* namespace is guaranteed forwarded to
        // the container, and the inbound request alone wakes a scaled-to-zero micro-VM — so a 204 both answers
        // "reachable" and warms the agent for the user's first real turn. Uniform local and hosted.
        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            if (string.Equals(context.Request.Headers["x-client-warmup"], "true", StringComparison.OrdinalIgnoreCase) is true)
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            await next(context).ConfigureAwait(false);
        });

        // Client state-operation dispatch — after the warm-up short-circuit, BEFORE the payload adapter. The
        // three custom durable operations (history / reset / approvals) ride the one gateway-legal route by
        // dispatching on an x-client-op header before any AG-UI or platform-payload parsing. The protocol-only
        // hosted gateway refuses sibling routes like GET /history, but forwards the x-client-* namespace, so
        // the client POSTs /invocations with this header instead. MUST precede the payload adapter below: that
        // adapter rejects (400) any JSON object body lacking messages/input/message, which is exactly the
        // approvals op body. A recognized op writes its response and stops here; anything else continues.
        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            if (await InvocationEndpoints.TryDispatchClientOpAsync(context, server, jsonOptions).ConfigureAwait(false) is true)
            {
                return;
            }

            await next(context).ConfigureAwait(false);
        });

        // Platform-native payload adaptation — after the warm-up short-circuit, BEFORE the AG-UI handler.
        // Foundry's own invokers (Portal Playground, Routines) deliver their prompt to /invocations in
        // non-AG-UI shapes (text/plain raw prompt; {"input": …} JSON), which the AG-UI endpoint would
        // otherwise 415 or run as an empty turn. The adapter rewrites those bodies into a RunAgentInput
        // whose threadId is a reserved transient session key, so the durable session store keeps such
        // runs away from the user's one durable context. Real AG-UI bodies pass through untouched.
        ILogger adapterLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(FoundryInvocationAdapter));
        var routineLauncher = new RoutineRunLauncher(
            app.Services.GetRequiredService<IHttpClientFactory>(),
            app.Services.GetRequiredService<IHostApplicationLifetime>(),
            app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(RoutineRunLauncher)),
            server.EmailTools,
            () => ResolveLoopbackBaseAddress(app.Urls));
        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            switch (await FoundryInvocationAdapter.TryAdaptAsync(context, adapterLogger).ConfigureAwait(false))
            {
                case FoundryInvocationAdapter.AdaptationOutcome.Rejected:
                    return;
                case FoundryInvocationAdapter.AdaptationOutcome.AdaptedForPlayground:
                    // The playground renders only the raw-text invocations wire format, so the
                    // AG-UI SSE output is buffered and rewritten as plain text for this face.
                    await FoundryInvocationAdapter.RunWithPlainTextResponseAsync(context, next).ConfigureAwait(false);
                    return;
                case FoundryInvocationAdapter.AdaptationOutcome.AdaptedForRoutine:
                {
                    // Fire-and-accept: the Routine dispatcher enforces a 30-second per-attempt
                    // timeout and needs only a 2xx acceptance — dispatch is a handshake, the work
                    // is expected to be asynchronous. The turn runs in the background (over
                    // loopback, through this same pipeline); a dispatch that arrives while a run
                    // is in flight (the dispatcher retries identical payloads) is acknowledged
                    // without starting a duplicate run.
                    byte[] routineRun;
                    using (var bodyBuffer = new MemoryStream())
                    {
                        await context.Request.Body.CopyToAsync(bodyBuffer, context.RequestAborted).ConfigureAwait(false);
                        routineRun = bodyBuffer.ToArray();
                    }

                    bool started = routineLauncher.TryLaunch(routineRun);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(
                        started is true
                            ? """{"accepted":true}"""
                            : """{"accepted":false,"reason":"a routine run is already in progress"}""",
                        context.RequestAborted).ConfigureAwait(false);
                    return;
                }

                default:
                    await next(context).ConfigureAwait(false);
                    return;
            }
        });

        // Explicit UseRouting, AFTER the adapter. WebApplication otherwise inserts routing at the very
        // START of the pipeline, so endpoint selection — including the content-type check that picks the
        // framework's "415 Unsupported Media Type" endpoint — would run against the ORIGINAL request and
        // pre-select the 415 endpoint before the adapter ever rewrites a text/plain body (probe-verified:
        // without this line the playground face still 415s even though the adapter ran). Placing routing
        // here makes endpoint selection see the rewritten request.
        app.UseRouting();

        // Single AG-UI mount. An Azure AI Foundry Hosted Agent forwards each invocation body to /invocations
        // and streams the AG-UI SSE response back; the local client targets the same route directly. The
        // three custom durable operations (history / reset / approvals) are NOT sibling routes — the
        // protocol-only gateway refuses those — but ride this same route via the x-client-op dispatch
        // middleware above (before routing), so one endpoint value drives both chat and the custom calls in
        // every environment (the query string the hosted path needs is a separate client-side config value).
        app.MapAGUIServer("/invocations", server.Agent);

        // Platform readiness probe (GET /readiness). The custom durable operations are served by the
        // x-client-op dispatch middleware above, not by mapped routes. See InvocationEndpoints.
        app.MapReadinessProbe();
    }

    /// <summary>
    /// Derives the server's own loopback base address from its listen addresses, for the routine
    /// launcher's self-call. Listen addresses use wildcard hosts (<c>0.0.0.0</c>, <c>[::]</c>,
    /// <c>+</c>) that are not directly connectable, so only the port is kept and the host becomes
    /// <c>localhost</c>. Addresses are only known after startup, which is why this is resolved at
    /// launch time rather than at composition time.
    /// </summary>
    /// <param name="urls">The server's listen addresses (<c>app.Urls</c>).</param>
    /// <returns>A connectable <c>http://localhost:port</c> base address.</returns>
    private static string ResolveLoopbackBaseAddress(ICollection<string> urls)
    {
        string? address = urls.FirstOrDefault(static url => url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            ?? urls.FirstOrDefault();
        if (address is null)
        {
            // The Dockerfile pins the hosted container to this port; a bare local run defaults here too.
            return "http://localhost:8088";
        }

        string connectable = address
            .Replace("0.0.0.0", "localhost", StringComparison.Ordinal)
            .Replace("[::]", "localhost", StringComparison.Ordinal)
            .Replace("+", "localhost", StringComparison.Ordinal)
            .Replace("*", "localhost", StringComparison.Ordinal);
        var uri = new Uri(connectable);
        return $"http://localhost:{uri.Port}";
    }

}
