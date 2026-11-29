using System.Text.Json.Serialization;

namespace MuseLite.UI.Models;

/// <summary>
/// The <c>show_images</c> tool result: the set of images to render as an inline gallery. Recognized on the
/// wire by its <c>images</c> property, the same way the plan snapshot is recognized by <c>steps</c>.
/// </summary>
/// <remarks>
/// Intentionally independent twin of the server-side <c>MuseLite.DurableContext.ImageResult</c> — the two are
/// separate deployables that share only the AG-UI JSON shape (no shared contracts project). Structurally
/// identical today; keep the <c>images</c> wire shape in sync across both when editing either.
/// </remarks>
public sealed class ImageResult
{
    /// <summary>Gets or sets the images to display.</summary>
    [JsonPropertyName("images")]
    public List<ImageItem> Images { get; set; } = [];
}
