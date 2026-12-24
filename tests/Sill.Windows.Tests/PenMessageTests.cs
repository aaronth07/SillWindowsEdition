using System.Text;
using Sill.Windows.Protocol;

namespace Sill.Windows.Tests;

internal static class PenMessageTests
{
    internal static async Task RunAsync()
    {
        static PenInput? Parse(string json) => PenInput.Parse(Encoding.UTF8.GetBytes(json));
        static void Check(bool ok, string message) { if (!ok) throw new Exception("Pen: " + message); }
        var move = Parse("""{"phase":"move","samples":[{"alt":1.05,"az":0.3,"p":0.42,"t":4.2,"x":0.51234,"y":0.4},{"x":-0.25,"y":1.25,"p":2,"alt":-1,"az":-7,"t":-2}]}""");
        Check(move is { Phase: PenPhase.Move, Samples.Count: 2 }, "stock-shaped move");
        var sample = move!.Samples[1];
        Check(sample.X == -0.25 && sample.Y == 1.25 && sample.Pressure == 1 && sample.Altitude == 0 && sample.Azimuth == -7 && sample.Time == 0, "sample normalization");
        Check(Parse("""{"phase":"down","samples":[{"x":0,"y":1,"p":-1,"alt":4}]}""")?.Samples[0] is { Pressure: 0, Altitude: Math.PI / 2 }, "sample upper and lower bounds");
        foreach (var phase in new[] { "hover", "down", "up" })
        {
            Check(Parse($$"""{"phase":"{{phase}}","samples":[{"x":0,"y":1}]}""") is not null, phase + " accepts one");
            Check(Parse($$"""{"phase":"{{phase}}"}""") is null, phase + " requires one");
            Check(Parse($$"""{"phase":"{{phase}}","samples":[{"x":0,"y":1},{"x":0,"y":1}]}""") is null, phase + " rejects two");
        }
        Check(Parse("""{"phase":"cancel"}""") is { Samples.Count: 0 }, "cancel without sample");
        Check(Parse("""{"phase":"cancel","samples":[{"x":0,"y":1}]}""") is not null, "cancel with sample");
        Check(Parse("""{"phase":"cancel","samples":[{"x":0,"y":1},{"x":1,"y":0}]}""") is null, "cancel rejects two");
        Check(Parse("""{"phase":"leave","samples":[{"x":0,"y":0}]}""") is { Samples.Count: 0 }, "leave discards samples");
        Check(Parse("""{"phase":"move","samples":[]}""") is null, "move requires sample");
        var samples = string.Join(',', Enumerable.Repeat("""{"x":0,"y":1}""", 32));
        Check(Parse($$"""{"phase":"move","samples":[{{samples}}]}""")?.Samples.Count == 32, "32 samples");
        Check(Parse($$"""{"phase":"move","samples":[{{samples}},{"x":0,"y":1}]}""") is null, "33 samples");
        foreach (var json in new[] { "{}", "null", "{", """{"phase":"future"}""", """{"phase":"down","samples":[{"x":0}]}""", """{"phase":"down","samples":[{"x":1e999,"y":0}]}""", """{"phase":"down","samples":[{"x":0,"y":0,"p":"bad"}]}""", """{"phase":"leave","samples":"bad"}""" })
            Check(Parse(json) is null, "reject malformed payload");
        var encoded = new PenInput(PenPhase.Down, [new PenSample(.5, .25, .75, 1, .3)]).Encode();
        Check(Encoding.UTF8.GetString(encoded) == """{"phase":"down","samples":[{"x":0.5,"y":0.25,"p":0.75,"alt":1,"az":0.3}]}""", "stock field names and omitted time");
        Check(Encoding.UTF8.GetString(new PenInput(PenPhase.Move, [new PenSample(.5, .25, Time: 4.2)]).Encode()) ==
            """{"phase":"move","samples":[{"x":0.5,"y":0.25,"t":4.2}]}""", "elapsed time on wire");
        Check(PenInput.Parse(encoded) is { Phase: PenPhase.Down, Samples.Count: 1 } roundTrip && roundTrip.Samples[0].Pressure == .75, "encoded round trip");
        var extended = Encoding.UTF8.GetBytes("{\"phase\":\"down\",\"samples\":[{\"x\":0,\"y\":1}],\"extension\":\"" + new string('a', 20_000) + "\"}");
        Check(extended.Length > 16 * 1024 && PenInput.Parse(extended) is { Phase: PenPhase.Down }, "large unknown extension");
        Check((byte)MessageKind.Pen == 45, "message kind");
        using var stream = new MemoryStream();
        await Wire.WriteAsync(stream, MessageKind.Pen, encoded, default);
        stream.Position = 0;
        Check((await Wire.ReadAsync(stream, Wire.MaxClientPayload, default))?.Kind == MessageKind.Pen, "wire framing");
        using var extensionStream = new MemoryStream();
        await Wire.WriteAsync(extensionStream, MessageKind.Pen, extended, default);
        extensionStream.Position = 0;
        Check((await Wire.ReadAsync(extensionStream, Wire.MaxClientPayload, default))?.Payload.SequenceEqual(extended) == true, "large extension framing");
        try { await Wire.WriteAsync(Stream.Null, MessageKind.Pen, new byte[Wire.MaxPenPayload + 1], default); throw new Exception("Pen: oversized payload accepted"); }
        catch (InvalidDataException) { }
    }
}
