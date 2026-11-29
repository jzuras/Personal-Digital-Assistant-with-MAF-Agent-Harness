using System.Text.Json.Serialization;

namespace MuseLite.AgenticUI;

/// <summary>
/// The full plan state produced by the <c>create_plan</c> tool and sent to the client as a state
/// snapshot. The client mirrors this shape (property name <c>steps</c>) to render its Task Progress card.
/// </summary>
/// <remarks>
/// The client mirrors this as the intentionally independent <c>MuseLite.UI.Models.AgentState</c> (its
/// <see cref="Step"/> ↔ <c>MuseLite.UI.Models.TaskStep</c>), sharing only the AG-UI <c>steps</c> JSON —
/// separate deployables, not a shared contract. Keep the wire shape in sync across both.
/// </remarks>
internal sealed class Plan
{
    /// <summary>Gets or sets the ordered list of steps in the plan.</summary>
    [JsonPropertyName("steps")]
    public List<Step> Steps { get; set; } = [];
}
