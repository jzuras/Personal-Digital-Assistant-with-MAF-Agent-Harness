using System.Diagnostics;
using OpenTelemetry;

namespace MuseLite;

/// <summary>
/// Stamps <c>gen_ai.conversation.id</c> onto the harness's gen_ai spans from the current run's conversation id
/// (parked in <see cref="ConversationIdScope"/> by the tagging wrapper), so a trace backend can group a
/// conversation's turns for multi-turn evaluation.
/// </summary>
/// <remarks>
/// The tag is set in <see cref="OnStart"/>: the activity is mutated in place and the batch exporter reads its
/// tags when it ends, so a tag added at start is exported. The match is scoped to the two MAF gen_ai activity
/// sources so no unrelated ASP.NET / HTTP span is tagged. For why the id is applied here at the span level
/// rather than on the chat request, see <see cref="ConversationIdScope"/>.
/// </remarks>
internal sealed class ConversationIdEnrichingProcessor : BaseProcessor<Activity>
{
    private string AgentSourceName { get; }

    private string ChatSourceName { get; }

    /// <summary>
    /// Initializes the processor with the gen_ai activity source names it should tag. Takes exactly the two MAF
    /// gen_ai sources that exist today (the same ones registered in <c>Program.ConfigureOpenTelemetry</c>); if a
    /// third gen_ai source is ever added, widen this to a collection rather than adding another parameter.
    /// </summary>
    /// <param name="agentSourceName">The agent (<c>invoke_agent</c>) activity source name.</param>
    /// <param name="chatSourceName">The chat activity source name.</param>
    public ConversationIdEnrichingProcessor(string agentSourceName, string chatSourceName)
    {
        this.AgentSourceName = agentSourceName;
        this.ChatSourceName = chatSourceName;
    }

    /// <inheritdoc/>
    public override void OnStart(Activity data)
    {
        ArgumentNullException.ThrowIfNull(data);

        string? conversationId = ConversationIdScope.Current.Value;
        if (string.IsNullOrEmpty(conversationId) is true)
        {
            return;
        }

        string sourceName = data.Source.Name;
        if (string.Equals(sourceName, this.AgentSourceName, StringComparison.Ordinal) is true
            || string.Equals(sourceName, this.ChatSourceName, StringComparison.Ordinal) is true)
        {
            data.SetTag("gen_ai.conversation.id", conversationId);
        }
    }
}
