using System.Text.Json;
using System.Globalization;
using System.Text;

namespace Sill.Windows.Host;

internal static class RecordingReport
{
    internal static bool TryParse(byte[] payload, out bool recording, out string device)
    {
        recording = false;
        device = "Device";
        if (payload.Length > 8192) return false;
        try
        {
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 24 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
                if (!keys.Add(property.Name)) return false;
            if (!Integer(root, "fps") || !Integer(root, "frameAgeMs") || !Integer(root, "rttMs") ||
                !root.TryGetProperty("device", out var name) || name.ValueKind != JsonValueKind.String)
                return false;
            foreach (var optional in new[] { "frameAgeMaxMs", "rttMaxMs", "audioBehindMs", "audioLate" })
                if (root.TryGetProperty(optional, out var number) && number.ValueKind != JsonValueKind.Null &&
                    (number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out _))) return false;
            if (root.TryGetProperty("recording", out var field))
            {
                if (field.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null)) return false;
                recording = field.ValueKind == JsonValueKind.True;
            }
            device = CleanName(name.GetString());
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static string CleanName(string? name)
    {
        var builder = new StringBuilder();
        foreach (var rune in (name ?? "").EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate) continue;
            builder.Append(rune.ToString());
        }
        var elements = StringInfo.GetTextElementEnumerator(builder.ToString());
        var label = new StringBuilder();
        for (int count = 0; count < 96 && elements.MoveNext(); count++)
        {
            string element = elements.GetTextElement();
            if (label.Length + element.Length > 256) break;
            label.Append(element);
        }
        string clean = label.ToString();
        return string.IsNullOrWhiteSpace(clean) ? "Device" : clean.Trim();
    }

    private static bool Integer(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _);
}
