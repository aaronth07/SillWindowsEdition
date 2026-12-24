using System.Buffers.Binary;

namespace Sill.Windows.Viewer;

// Full-range RGBA16, top-down, Rec.709 primaries and BT.709 transfer. This retains
// 4:4:4 chroma through decoding and lets the presenter apply the transfer once.
internal readonly record struct Rgb16VideoFormat(int Width, int Height)
{
    private static readonly Lazy<byte[]> srgb = new(() => Enumerable.Range(0, 65536).Select(code =>
    {
        double linear = ToLinear(code / 65535d);
        double signal = linear <= .0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1 / 2.4) - .055;
        return (byte)Math.Clamp((int)Math.Round(signal * 255), 0, 255);
    }).ToArray());

    internal static double ToLinear(double signal) => signal < .081 ? signal / 4.5 : Math.Pow((signal + .099) / 1.099, 1 / .45);
    internal static byte ToSrgb(ushort code) => srgb.Value[code];

    internal void ConvertToBgra(ReadOnlySpan<byte> rgba, Span<byte> bgra, bool bottomUp = true)
    {
        if (Width < 2 || Height < 2 || Width > 4096 || Height > 4096 || rgba.Length < checked(Width * Height * 8) || bgra.Length < checked(Width * Height * 4))
            throw new ArgumentException("Incomplete 16-bit RGB video frame.");
        var table = srgb.Value;
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int input = (y * Width + x) * 8, output = ((bottomUp ? Height - y - 1 : y) * Width + x) * 4;
                bgra[output] = table[BinaryPrimitives.ReadUInt16LittleEndian(rgba[(input + 4)..])];
                bgra[output + 1] = table[BinaryPrimitives.ReadUInt16LittleEndian(rgba[(input + 2)..])];
                bgra[output + 2] = table[BinaryPrimitives.ReadUInt16LittleEndian(rgba[input..])];
                bgra[output + 3] = 255;
            }
    }
}
