namespace MuseLite;

/// <summary>
/// Carries the current run's conversation id across the async flow so the OpenTelemetry span enricher can
/// stamp it onto the harness's gen_ai activities (see <see cref="ConversationIdEnrichingProcessor"/>).
/// </summary>
/// <remarks>
/// This type is the canonical explanation of WHY the id is applied at the span level rather than carried on the
/// chat request. The gen_ai <c>invoke_agent</c> and <c>chat</c> activities are created deep inside the harness
/// agent, where our code has no handle to set a tag at creation time. The tagging wrapper
/// (<see cref="MuseLite.AgenticUI.ConversationIdTaggingAgent"/>) sets this value immediately before delegating
/// into that inner chain; the value flows downward through the awaited calls, so it is visible in the
/// processor's <c>OnStart</c> when each activity begins.
/// <para>
/// The span-level route is deliberately chosen over writing <c>ChatOptions.ConversationId</c>: on the Azure
/// Responses API that property IS the <c>previous_response_id</c> response-chaining pointer, so under store=false
/// (client-managed history) setting it to a value that is not a real prior response id fails the request with
/// HTTP 400 (invalid_payload). Stamping the tag onto the activity instead sidesteps that entirely.
/// </para>
/// </remarks>
internal static class ConversationIdScope
{
    /// <summary>The current run's conversation id, or <see langword="null"/> when no run is active.</summary>
    public static AsyncLocal<string?> Current { get; } = new();
}
