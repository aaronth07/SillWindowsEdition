using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sill.Windows.Protocol;

internal enum PenPhase { Hover, Down, Move, Up, Cancel, Leave }

internal sealed record PenSample(double X, double Y,
    [property: JsonPropertyName("p")] double? Pressure = null,
    [property: JsonPropertyName("alt")] double? Altitude = null,
    [property: JsonPropertyName("az")] double? Azimuth = null,
    [property: JsonPropertyName("t")] double? Time = null);

internal sealed record PenInput(PenPhase Phase, IReadOnlyList<PenSample> Samples)
{
    internal const int Generation = 1;
    internal const int MaxSamples = 32;

    internal static PenInput? Parse(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length > Wire.MaxPenPayload) return null;
        try
        {
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 24 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("phase", out var phaseValue) ||
                phaseValue.ValueKind != JsonValueKind.String) return null;
            PenPhase? phase = phaseValue.GetString() switch
            {
                "hover" => PenPhase.Hover, "down" => PenPhase.Down, "move" => PenPhase.Move,
                "up" => PenPhase.Up, "cancel" => PenPhase.Cancel, "leave" => PenPhase.Leave, _ => null
            };
            if (phase is null) return null;
            var samples = new List<PenSample>();
            if (root.TryGetProperty("samples", out var array) && array.ValueKind != JsonValueKind.Null)
            {
                if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > MaxSamples) return null;
                foreach (var item in array.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !Number(item, "x", true, out var x) ||
                        !Number(item, "y", true, out var y) || !Number(item, "p", false, out var p) ||
                        !Number(item, "alt", false, out var alt) || !Number(item, "az", false, out var az) ||
                        !Number(item, "t", false, out var time)) return null;
                    samples.Add(new PenSample(x!.Value, y!.Value, p is null ? null : Math.Clamp(p.Value, 0, 1),
                        alt is null ? null : Math.Clamp(alt.Value, 0, Math.PI / 2), az,
                        time is null ? null : Math.Max(0, time.Value)));
                }
            }
            if (phase == PenPhase.Leave) return new(phase.Value, []);
            if (phase == PenPhase.Move ? samples.Count < 1 : phase == PenPhase.Cancel ? samples.Count > 1 : samples.Count != 1)
                return null;
            return new(phase.Value, samples);
        }
        catch (JsonException) { return null; }
    }

    private static bool Number(JsonElement item, string name, bool required, out double? result)
    {
        result = null;
        if (!item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return !required;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number)) return false;
        result = number;
        return true;
    }

    internal byte[] Encode() => Wire.Encode(new
    {
        phase = Phase.ToString().ToLowerInvariant(),
        samples = Samples.Count == 0 ? null : Samples
    });
}
