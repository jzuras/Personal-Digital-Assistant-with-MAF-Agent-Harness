using System.Text.Json.Serialization;

namespace MuseLite.UI.Models;

/// <summary>
/// The predictive state sent by the agentic_generative_ui agent.
/// Maps to the Plan/steps structure the server emits via STATE_SNAPSHOT events.
/// </summary>
/// <remarks>
/// Intentionally independent twin of the server's plan shape <c>MuseLite.AgenticUI.Plan</c> (and
/// <see cref="TaskStep"/> ↔ server <c>MuseLite.AgenticUI.Step</c>), sharing only the AG-UI <c>steps</c> JSON —
/// separate deployables, not a shared contract. Deliberate divergence: the server's <c>Step.Description</c> is
/// <c>required</c>, while <see cref="TaskStep"/>'s defaults to <c>""</c>. Keep the wire names in sync.
/// </remarks>
public sealed class AgentState
{
    /// <summary>Gets or sets the list of execution steps.</summary>
    [JsonPropertyName("steps")]
    public List<TaskStep> Steps { get; set; } = [];
}

/// <summary>
/// A single step in the agent's execution plan.
/// </summary>
public sealed class TaskStep
{
    /// <summary>Gets or sets the human-readable step description.</summary>
    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    /// <summary>Gets or sets the step's current status.</summary>
    [JsonPropertyName("status")]
    [JsonConverter(typeof(JsonStringEnumConverter<StepStatus>))]
    public StepStatus Status { get; set; } = StepStatus.Pending;
}

/// <summary>
/// Status values for a task step. Values are lowercase to match the AG-UI wire format.
/// </summary>
/// <remarks>
/// Intentionally independent twin of the server's <c>MuseLite.AgenticUI.StepStatus</c> — keep the lowercase
/// <c>pending</c>/<c>completed</c> wire values identical across both.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<StepStatus>))]
public enum StepStatus
{
    /// <summary>Step has not started yet.</summary>
    Pending,

    /// <summary>Step has been completed.</summary>
    Completed,
}
