using System.Text.Json;
using MuseLite.UI.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace MuseLite.UI.Components.Pages.Chat;

// PlanState cluster: turning tool results and AG-UI state events into the generative-UI plan card. Handles
// both transports — state carried as a tool result (the AGUI.Client build in use) and state carried as
// DataContent snapshots/deltas — plus the RFC 6902 patch application that drives per-step updates.
public partial class Chat
{
    /// <summary>
    /// Extracts agent state from a tool result. AGUI.Client v0.0.4 does not emit
    /// DataContent for STATE_SNAPSHOT/STATE_DELTA — state arrives as tool results instead.
    /// Handles two formats: full AgentState JSON object (create_plan) and RFC 6902 patch
    /// array (update_plan_step).
    /// </summary>
    private bool TryExtractStateFromToolResult(FunctionResultContent fr)
    {
        var json = ExtractResultJson(fr.Result);
        if (json is null)
        {
            return false;
        }

        // A generic (non plan-state) tool result — e.g. record_note, or the deny sentinel
        // "Tool call invocation rejected." — is a plain string, not JSON. Only create_plan /
        // update_plan_step return a JSON object/array, so skip anything that is not JSON-shaped
        // rather than parsing it and catching a JsonReaderException on every generic tool.
        var jsonSpan = json.AsSpan().TrimStart();
        if (jsonSpan.IsEmpty || (jsonSpan[0] != '{' && jsonSpan[0] != '['))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("steps", out _))
            {
                var state = JsonSerializer.Deserialize<AgentState>(json, JsonOptions);
                if (state is not null)
                {
                    this.AgentState = state;
                    this.Logger.LogInformation(
                        "State snapshot from tool result ({CallId}): {Count} steps",
                        fr.CallId,
                        state.Steps.Count);
                    return true;
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Array && this.AgentState is not null)
            {
                var patches = JsonSerializer.Deserialize<List<JsonPatchOperation>>(json, JsonOptions);
                if (patches is { Count: > 0 })
                {
                    this.ApplyJsonPatch(patches);
                    this.Logger.LogInformation(
                        "State delta from tool result ({CallId}): {Count} ops",
                        fr.CallId,
                        patches.Count);
                    return true;
                }
            }
        }
        catch (JsonException ex)
        {
            this.Logger.LogWarning(ex, "Could not parse tool result as state ({CallId})", fr.CallId);
        }

        return false;
    }

    /// <summary>
    /// Detects a <c>show_images</c> tool result and, if found, stashes its <see cref="ImageResult"/> on the
    /// assistant message that produced it so <c>ChatMessageItem</c> renders the gallery beneath that answer.
    /// An image result is a JSON object with an <c>images</c> array — distinct from the plan snapshot
    /// (<c>steps</c>) and the plan delta (a bare array), so it does not collide with
    /// <see cref="TryExtractStateFromToolResult"/>. Returns <see langword="true"/> when images were attached.
    /// </summary>
    private bool TryAttachImagesFromToolResult(FunctionResultContent fr, ChatMessage responseMessage)
    {
        var json = ExtractResultJson(fr.Result);
        if (json is null)
        {
            return false;
        }

        // Only an image result is a JSON object; skip anything that is not object-shaped (plan deltas are
        // arrays, generic tool results are plain strings) rather than parsing and catching on every result.
        var jsonSpan = json.AsSpan().TrimStart();
        if (jsonSpan.IsEmpty || jsonSpan[0] != '{')
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || doc.RootElement.TryGetProperty("images", out _) is false)
            {
                return false;
            }

            var result = JsonSerializer.Deserialize<ImageResult>(json, JsonOptions);
            if (result is { Images.Count: > 0 })
            {
                responseMessage.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                responseMessage.AdditionalProperties[ImagesPropertyKey] = result;
                this.Logger.LogInformation(
                    "Images from tool result ({CallId}): {Count}",
                    fr.CallId,
                    result.Images.Count);
                ChatMessageItem.NotifyChanged(responseMessage);
                return true;
            }
        }
        catch (JsonException ex)
        {
            this.Logger.LogWarning(ex, "Could not parse tool result as images ({CallId})", fr.CallId);
        }

        return false;
    }

    /// <summary>
    /// Normalizes a tool result's payload to its JSON text, or <see langword="null"/> when there is nothing
    /// usable. Over the wire a <see cref="FunctionResultContent.Result"/> arrives as a raw string or a
    /// <see cref="JsonElement"/> (anything else is a best-effort <c>ToString()</c>); a null or blank payload
    /// returns <see langword="null"/> so callers can early-return. Shared by
    /// <see cref="TryExtractStateFromToolResult"/> and <see cref="TryAttachImagesFromToolResult"/>, which both
    /// run on every tool result in the streaming hot path — so the result is normalized once per call site
    /// rather than the same switch being evaluated twice per result.
    /// </summary>
    /// <param name="result">The raw <see cref="FunctionResultContent.Result"/> value.</param>
    /// <returns>The payload as JSON text, or <see langword="null"/> when it is null/blank.</returns>
    private static string? ExtractResultJson(object? result)
    {
        var json = result switch
        {
            null => null,
            string s => s,
            JsonElement je => je.GetRawText(),
            _ => result.ToString(),
        };

        return string.IsNullOrWhiteSpace(json) is true ? null : json;
    }

    private void ProcessStateSnapshot(AgentResponseUpdate update)
    {
        foreach (var content in update.Contents)
        {
            if (content is DataContent dc && string.Equals(dc.MediaType, "application/json", StringComparison.Ordinal))
            {
                var state = JsonSerializer.Deserialize<AgentState>(dc.Data.Span, JsonOptions);
                if (state is not null)
                {
                    this.AgentState = state;
                    this.Logger.LogInformation(
                        "State snapshot received: {Count} steps",
                        state.Steps.Count);
                }
            }
        }
    }

    private void ProcessStateDelta(AgentResponseUpdate update)
    {
        if (this.AgentState is null)
        {
            return;
        }

        foreach (var content in update.Contents)
        {
            if (content is DataContent dc
                && string.Equals(dc.MediaType, "application/json-patch+json", StringComparison.Ordinal))
            {
                var patches = JsonSerializer.Deserialize<List<JsonPatchOperation>>(dc.Data.Span, JsonOptions);
                if (patches is not null)
                {
                    this.ApplyJsonPatch(patches);
                }
            }
        }
    }

    /// <summary>
    /// Applies RFC 6902 replace operations to the current agent state.
    /// Supports /steps/{index}/status and /steps/{index}/description paths.
    /// </summary>
    private void ApplyJsonPatch(List<JsonPatchOperation> operations)
    {
        foreach (var op in operations)
        {
            if (string.Equals(op.Op, "replace", StringComparison.OrdinalIgnoreCase) is false)
            {
                continue;
            }

            var segments = op.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length != 3
                || string.Equals(segments[0], "steps", StringComparison.Ordinal) is false
                || int.TryParse(segments[1], out var index) is false)
            {
                continue;
            }

            if (this.AgentState is null
                || index < 0
                || index >= this.AgentState.Steps.Count)
            {
                continue;
            }

            var step = this.AgentState.Steps[index];

            if (string.Equals(segments[2], "status", StringComparison.Ordinal) is true)
            {
                var statusStr = op.Value.ValueKind == System.Text.Json.JsonValueKind.String
                    ? op.Value.GetString()
                    : null;
                step.Status = string.Equals(statusStr, "completed", StringComparison.OrdinalIgnoreCase) is true
                    ? StepStatus.Completed
                    : StepStatus.Pending;

                this.Logger.LogInformation(
                    "Step {Index} status → {Status}",
                    index,
                    step.Status);
            }
            else if (string.Equals(segments[2], "description", StringComparison.Ordinal) is true)
            {
                step.Description = op.Value.ValueKind == System.Text.Json.JsonValueKind.String
                    ? op.Value.GetString() ?? ""
                    : "";
            }
        }
    }
}
