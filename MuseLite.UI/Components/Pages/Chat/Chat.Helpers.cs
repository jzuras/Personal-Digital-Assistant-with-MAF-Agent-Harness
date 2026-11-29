using System.Text;
using System.Text.Json;

namespace MuseLite.UI.Components.Pages.Chat;

// Helpers cluster: pure, stateless display formatting — stripping OpenAI web-search citation glyphs from
// streamed/hydrated text, and rendering a tool-argument value for the approval prompt. StripCitationMarkers
// is internal because ChatMessageItem's markup calls it directly.
public partial class Chat
{
    // Private Use Area characters OpenAI uses to delimit inline web-search citation markers: U+E200 opens a
    // marker, U+E201 closes it, U+E202 separates "cite" from the refs (the run that surfaces as the garbage
    // "citeturn1search7" glyphs). Referenced by code point (0xE200...) so the source carries no invisible char.
    private const char CitationStartMarker = (char)0xE200;
    private const char CitationEndMarker = (char)0xE201;
    private const char CitationResidueMax = (char)0xE206;

    /// <summary>
    /// Removes OpenAI web-search inline citation markers from assistant text for display. When an answer is
    /// grounded in web search, the model embeds citation tokens delimited by Private Use Area characters
    /// (U+E200 start, U+E201 end, with a U+E202 separator) that surface as a garbage "citeturn1search7" run.
    /// The citation targets (url/title) are not carried in our stored history, so there is nothing to turn
    /// them into real links; the markers are pure display noise. This strips each span (plus any stray
    /// citation-range PUA residue from a partial span mid-stream) and leaves the durable snapshot untouched
    /// -- it is a render-time, display-only cleanup applied to both live and hydrated text.
    /// </summary>
    internal static string StripCitationMarkers(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Contains(CitationStartMarker, StringComparison.Ordinal) is false)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        bool insideMarker = false;
        foreach (char c in text)
        {
            if (insideMarker is true)
            {
                // Drop everything through the closing delimiter (an unterminated marker runs to the end).
                if (c == CitationEndMarker)
                {
                    insideMarker = false;
                }

                continue;
            }

            if (c == CitationStartMarker)
            {
                insideMarker = true;
                continue;
            }

            // Drop any stray citation-range PUA residue sitting outside a well-formed marker.
            if (c is > CitationStartMarker and <= CitationResidueMax)
            {
                continue;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Renders a tool-argument value for display/logging. Over the wire, argument values arrive as
    /// <see cref="JsonElement"/>; strings are unwrapped, everything else shown as raw JSON.
    /// </summary>
    private static string FormatArgValue(object? value) => value switch
    {
        null => "null",
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } je => je.GetString() ?? string.Empty,
        JsonElement je => je.GetRawText(),
        _ => value.ToString() ?? string.Empty,
    };
}
