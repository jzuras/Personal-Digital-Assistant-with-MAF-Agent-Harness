using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseLite.UI.Models;

/// <summary>
/// Represents a single RFC 6902 JSON Patch operation as received from the agent's STATE_DELTA events.
/// </summary>
/// <remarks>
/// Intentionally independent twin of the server's <c>MuseLite.AgenticUI.JsonPatchOperation</c> (separate
/// deployables over AG-UI JSON, no shared contract). Divergence by role: this is the CONSUMER copy, so
/// <see cref="Value"/> is a <c>JsonElement</c> (parsed on receipt) and the type is <c>public</c>; the server's
/// PRODUCER copy types the value as <c>object?</c> (serialized out) and is <c>internal</c>. Keep the
/// <c>op</c>/<c>path</c>/<c>value</c>/<c>from</c> wire names in sync.
/// </remarks>
public sealed class JsonPatchOperation
{
    /// <summary>Gets or sets the operation type (e.g. "replace").</summary>
    [JsonPropertyName("op")]
    public string Op { get; set; } = "";

    /// <summary>Gets or sets the JSON Pointer path to the target location.</summary>
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    /// <summary>Gets or sets the value to apply at the target location.</summary>
    [JsonPropertyName("value")]
    public JsonElement Value { get; set; }

    /// <summary>Gets or sets the source path (used by "move" and "copy" operations).</summary>
    [JsonPropertyName("from")]
    public string? From { get; set; }
}
