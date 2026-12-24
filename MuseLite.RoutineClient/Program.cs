// MuseLite.RoutineClient — a local stand-in for the Foundry scheduled Routine, for the App Service
// (self-host) deployment, which has no Routine feature.
//
// It sends the daily-run prompt to the agent the SAME WAY a Foundry Routine does — POST /invocations,
// Content-Type application/json, body {"input":"Run the Daily Tasks"}. The server's
// FoundryInvocationAdapter recognizes that shape, stamps the reserved "foundry-routine" transient thread
// id (so the run is fully EPHEMERAL and never touches the durable context), and RoutineRunLauncher
// acknowledges with an immediate HTTP 200 and runs the real (minutes-long) turn in the background over
// loopback. So this tool just fires the dispatch and exits; it does NOT wait for the answer.
//
// It reuses the MuseLite.UI client's own appsettings.json + appsettings.<env>.json (and the same keys), so
// the target (local vs App Service) is configured in ONE place. The UI folder is located relative to this
// source file (../MuseLite.UI), so the working directory does not matter; MUSELITE_CONFIG_DIR overrides it.
// Auth mirrors the UI exactly: AgentAuthMode=AzureAD -> a bearer token via DefaultAzureCredential for
// AgentAuthScope (your az login identity); AgentAuthMode=None -> no token (local anonymous server).

using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace MuseLite.RoutineClient;

/// <summary>
/// Entry point for the daily-run dispatch tool. Loads the UI client's configuration, optionally acquires a
/// bearer token, posts the routine-shaped dispatch to the agent, and exits.
/// </summary>
internal static class Program
{
    /// <summary>The daily-run prompt — identical to the Foundry Routine's configured input.</summary>
    private const string Prompt = "Run the Daily Tasks";

    /// <summary>How long to wait for the dispatch, allowing for a scaled-to-zero App Service cold start.</summary>
    private static TimeSpan DispatchTimeout { get; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Loads configuration and dispatches the routine turn.
    /// </summary>
    /// <returns>0 when the dispatch was accepted (2xx); 2 when configuration was missing; otherwise 1.</returns>
    public static async Task<int> Main()
    {
        IConfigurationRoot? config = TryLoadConfiguration();
        if (config is null)
        {
            return 2;
        }

        string baseUrl = config["AgentBaseUrl"] ?? "http://localhost:5152";
        string endpoint = config["AgentEndpoint"] ?? "invocations";
        string query = config["AgentEndpointQuery"] ?? string.Empty;
        string scope = config["AgentAuthScope"] ?? "https://ai.azure.com/.default";
        bool useAzureAuth = string.Equals(config["AgentAuthMode"], "AzureAD", StringComparison.OrdinalIgnoreCase);
        string url = baseUrl.TrimEnd('/') + "/" + endpoint.TrimStart('/') + query;

        return await DispatchAsync(url, scope, useAzureAuth);
    }

    /// <summary>
    /// Builds configuration from the MuseLite.UI folder's <c>appsettings.json</c> + <c>appsettings.&lt;env&gt;.json</c>
    /// (plus environment variables). Defaults the environment to <c>Development</c> so the App Service target in
    /// the Development override is picked up without an env var set, matching how the UI runs locally.
    /// </summary>
    /// <returns>The configuration, or <see langword="null"/> when <c>appsettings.json</c> was not found.</returns>
    private static IConfigurationRoot? TryLoadConfiguration()
    {
        string configDir = ResolveConfigDirectory();
        string environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
            ?? "Development";

        try
        {
            return new ConfigurationBuilder()
                .SetBasePath(configDir)
                .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
                .AddJsonFile($"appsettings.{environment}.json", optional: true, reloadOnChange: false)
                .AddEnvironmentVariables()
                .Build();
        }
        catch (FileNotFoundException)
        {
            Console.Error.WriteLine(
                $"Could not find appsettings.json in '{configDir}'. Expected the MuseLite.UI folder; "
                + "set MUSELITE_CONFIG_DIR if it has moved.");
            return null;
        }
        catch (InvalidDataException exception)
        {
            // A malformed appsettings.json surfaces here from Build(); fail closed with a clear message
            // rather than a raw stack trace.
            Console.Error.WriteLine($"Could not parse configuration in '{configDir}': {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// Resolves the configuration folder: an explicit <c>MUSELITE_CONFIG_DIR</c> wins; otherwise the sibling
    /// <c>MuseLite.UI</c> project, located relative to this source file so the working directory is irrelevant.
    /// </summary>
    /// <returns>The absolute configuration folder path.</returns>
    private static string ResolveConfigDirectory()
    {
        string? overrideDir = Environment.GetEnvironmentVariable("MUSELITE_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(overrideDir) is false)
        {
            // Normalize so a relative override resolves predictably, not against the (by-design irrelevant)
            // working directory — matching the sibling-path branch below.
            return Path.GetFullPath(overrideDir);
        }

        string sourceDirectory = Path.GetDirectoryName(SourceFilePath()) ?? Directory.GetCurrentDirectory();
        return Path.GetFullPath(Path.Combine(sourceDirectory, "..", "MuseLite.UI"));
    }

    /// <summary>
    /// Posts the routine-shaped dispatch and reports the outcome.
    /// </summary>
    /// <param name="url">The fully composed <c>/invocations</c> URL.</param>
    /// <param name="scope">The token scope (used only when <paramref name="useAzureAuth"/> is set).</param>
    /// <param name="useAzureAuth">Whether to attach an Entra bearer token.</param>
    /// <returns>0 when accepted (2xx); otherwise 1.</returns>
    private static async Task<int> DispatchAsync(string url, string scope, bool useAzureAuth)
    {
        using var cts = new CancellationTokenSource(Program.DispatchTimeout);
        using var http = new HttpClient();

        try
        {
            if (useAzureAuth is true)
            {
                // Identical to the UI's AgentTokenProvider: DefaultAzureCredential picks up your az login / VS
                // identity locally. scope already carries the /.default suffix (e.g. api://<client-id>/.default).
                AccessToken token = await new DefaultAzureCredential()
                    .GetTokenAsync(new TokenRequestContext([scope]), cts.Token);
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            }

            // Build the routine body by hand with the prompt escaped via JsonEncodedText — avoids the
            // reflection-based serializer (and its trim/AOT warnings) for this tiny fixed payload.
            string bodyJson = $$"""{"input":"{{JsonEncodedText.Encode(Program.Prompt)}}"}""";
            using var content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

            await Console.Out.WriteLineAsync(
                $"Dispatching routine to {url} (auth: {(useAzureAuth is true ? "AzureAD" : "none")})...");
            using HttpResponseMessage response = await http.PostAsync(new Uri(url), content, cts.Token);

            if (response.IsSuccessStatusCode is true)
            {
                await Console.Out.WriteLineAsync(
                    $"Accepted (HTTP {(int)response.StatusCode}). The server is running the daily tasks in the "
                    + "background; this tool is done.");
                return 0;
            }

            string responseBody = await response.Content.ReadAsStringAsync(cts.Token);
            await Console.Error.WriteLineAsync($"FAILED: HTTP {(int)response.StatusCode}");
            await Console.Error.WriteLineAsync(responseBody);
            // A 401 here means App Service Authentication rejected the token: confirm az login + that the Azure
            // CLI is authorized for this API, and that AgentAuthScope matches api://<client-id>/.default.
            return 1;
        }
        catch (OperationCanceledException)
        {
            await Console.Error.WriteLineAsync("Timed out (cold start or an unreachable endpoint).");
            return 1;
        }
#pragma warning disable CA1031 // CLI entry-point boundary: any failure (e.g. no az login, unreachable host) is reported as a message + exit code.
        catch (Exception exception)
        {
            await Console.Error.WriteLineAsync($"FAILED: {exception.GetType().Name}: {exception.Message}");
            return 1;
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// Returns the absolute path of this source file, captured by the compiler. Used to locate the sibling
    /// <c>MuseLite.UI</c> folder independently of the working directory (the compiled binary lives under
    /// <c>bin/</c>, so a run-relative path would be fragile).
    /// </summary>
    /// <param name="path">Supplied by the compiler via <see cref="CallerFilePathAttribute"/>.</param>
    /// <returns>The source file path.</returns>
    private static string SourceFilePath([CallerFilePath] string path = "")
    {
        return path;
    }
}
