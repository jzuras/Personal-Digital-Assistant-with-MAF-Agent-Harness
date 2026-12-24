using System.Runtime.CompilerServices;
using System.Text.Json;
using AGUI.Abstractions;
using AGUI.Server;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace MuseLite.AgenticUI;

/// <summary>
/// Captures the current run's conversation id into <see cref="ConversationIdScope"/> so the OpenTelemetry
/// enricher can stamp it as <c>gen_ai.conversation.id</c> on the harness's gen_ai spans — letting a trace
/// backend group a conversation's turns for multi-turn evaluation.
/// </summary>
/// <remarks>
/// This wrapper only reads an id and parks it in an <see cref="AsyncLocal{T}"/> for the duration of the run; it
/// never writes <c>ChatOptions.ConversationId</c> (see <see cref="ConversationIdScope"/> for why the id is
/// applied at the span level rather than on the request). It wraps the base harness agent directly (innermost)
/// so the value is set immediately before the inner chain creates the activities, and clears it when the run
/// completes so a pooled thread cannot leak a stale id into a later untagged run.
/// <para>
/// It prefers a client-supplied conversation id carried in the AG-UI <c>RunAgentInput.ForwardedProperties</c>
/// (the local UI rotates that per conversation, decoupled from the stable thread id the approval-resume binding
/// depends on), and falls back to the AG-UI thread id — already the right per-conversation key for surfaces
/// that do not send one (Portal Playground, scheduled Routines).
/// </para>
/// </remarks>
internal sealed class ConversationIdTaggingAgent : DelegatingAIAgent
{
    /// <summary>
    /// Upper bound on an accepted client-supplied conversation id. A GUID is 36 chars; this leaves generous
    /// room for other opaque ids while rejecting an abusive multi-KB value before it is stamped onto spans.
    /// </summary>
    private const int MaxConversationIdLength = 200;

    public ConversationIdTaggingAgent(AIAgent innerAgent)
        : base(innerAgent)
    {
    }

    /// <inheritdoc/>
    protected override Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return this.RunStreamingAsync(messages, session, options, cancellationToken).ToAgentResponseAsync(cancellationToken);
    }

    /// <inheritdoc/>
    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Set before delegating so the value flows downward into the inner chain, where the gen_ai activities
        // are created. Explicitly clear when no id is recovered, so an unrecognized (non-AG-UI) run goes
        // untagged rather than inheriting any id left in the ambient context.
        ConversationIdScope.Current.Value =
            TryGetConversationId(options, out string? conversationId) is true ? conversationId : null;

        try
        {
            await foreach (AgentResponseUpdate update in
                this.InnerAgent.RunStreamingAsync(messages, session, options, cancellationToken).ConfigureAwait(false))
            {
                yield return update;
            }
        }
        finally
        {
            ConversationIdScope.Current.Value = null;
        }
    }

    /// <summary>
    /// Recovers the conversation id for this run from the per-run options. The AG-UI hosting layer stashes the
    /// originating <see cref="RunAgentInput"/> on the request's <see cref="ChatOptions.AdditionalProperties"/>;
    /// <see cref="RunAgentInputExtensions.TryGetRunAgentInput"/> reads it back without depending on host
    /// internals. A client-supplied <c>conversationId</c> in <see cref="RunAgentInput.ForwardedProperties"/> is
    /// preferred (the local UI rotates it per conversation); otherwise the AG-UI thread id is used.
    /// </summary>
    /// <param name="options">The per-run options passed to the agent.</param>
    /// <param name="conversationId">The recovered conversation id when present; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when a non-empty conversation id was recovered.</returns>
    private static bool TryGetConversationId(AgentRunOptions? options, out string? conversationId)
    {
        conversationId = null;

        if (options is not ChatClientAgentRunOptions cc
            || cc.ChatOptions is not { } co
            || co.TryGetRunAgentInput(out RunAgentInput? input) is false
            || input is null)
        {
            return false;
        }

        // Any client that wants its turns grouped in telemetry sends the conversation id under this EXACT key
        // in ForwardedProperties; a mismatch (or an absent/invalid value) silently degrades to the thread-id
        // fallback below. The value is client-supplied and /invocations is unauthenticated, so it is bounded
        // (length + opaque-id character set) before being accepted — see IsAcceptableConversationId — so an
        // oversized or control-character value cannot inflate telemetry ingestion or skew the grouping.
        if (input.ForwardedProperties is { } props
            && props.ValueKind is JsonValueKind.Object
            && props.TryGetProperty("conversationId", out JsonElement idElement) is true
            && idElement.ValueKind is JsonValueKind.String)
        {
            string? forwarded = idElement.GetString();
            if (string.IsNullOrEmpty(forwarded) is false && IsAcceptableConversationId(forwarded) is true)
            {
                conversationId = forwarded;
                return true;
            }
        }

        if (string.IsNullOrEmpty(input.ThreadId) is false)
        {
            conversationId = input.ThreadId;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Validates a client-supplied conversation id before it is stamped onto spans: it must be within
    /// <see cref="MaxConversationIdLength"/> and contain only opaque-id characters (alphanumerics plus
    /// <c>- _ : .</c>). Anything else is rejected so the caller falls back to the trusted thread id.
    /// </summary>
    /// <param name="value">The candidate id (already confirmed non-empty).</param>
    /// <returns><see langword="true"/> when the value is an acceptable opaque id.</returns>
    private static bool IsAcceptableConversationId(string value)
    {
        if (value.Length > MaxConversationIdLength)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (char.IsLetterOrDigit(c) is true)
            {
                continue;
            }

            if (c is '-' or '_' or ':' or '.')
            {
                continue;
            }

            return false;
        }

        return true;
    }
}
