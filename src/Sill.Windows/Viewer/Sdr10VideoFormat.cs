using System.Runtime.InteropServices;

namespace Sill.Windows.Viewer;

// Top-down, limited-range BT.709 P010. ChromaLocation uses the HEVC top-field siting value.
internal readonly record struct Sdr10VideoFormat(int Width, int Height, int ChromaLocation)
{
    internal void ConvertToBgra(byte[] data, byte[] destination, CancellationToken token)
    {
        int pixels = checked(Width * Height);
        if (Width < 2 || Height < 2 || (Width & 1) != 0 || (Height & 1) != 0 ||
            data.Length < checked(pixels * 3) || destination.Length < checked(pixels * 4))
            throw new InvalidDataException("Incomplete 10-bit SDR picture.");
        var source = MemoryMarshal.Cast<byte, ushort>(data);
        var output = MemoryMarshal.Cast<byte, uint>(destination.AsSpan());
        for (int y = 0; y < Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < Width; x++) output[y * Width + x] = Sample(source, x, y);
        }
    }

    internal uint Sample(ReadOnlySpan<ushort> source, int x, int y)
    {
        // Sample between chroma texel centers as the Direct3D linear-clamp sampler does.
        int u = Math.Clamp(2 * x - (ChromaLocation & 1), 0, 4 * (Width / 2 - 1));
        int v = Math.Clamp(2 * y + (ChromaLocation switch { 2 or 3 => 0, 4 or 5 => -2, _ => -1 }), 0, 4 * (Height / 2 - 1));
        int uv = Width * Height + (v / 4) * Width + (u / 4) * 2;
        int nextX = (u & 3) != 0 ? 2 : 0;
        int nextY = (v & 3) != 0 ? Width : 0;
        float cb = Chroma(source, uv, nextX, nextY, u & 3, v & 3);
        float cr = Chroma(source, uv + 1, nextX, nextY, u & 3, v & 3);
        float luma = ((source[y * Width + x] >> 6) - 64) / 876f;
        uint red = Srgb(luma + 1.5748f * cr);
        uint green = Srgb(luma - .187324f * cb - .468124f * cr);
        uint blue = Srgb(luma + 1.8556f * cb);
        return 0xff000000u | red << 16 | green << 8 | blue;
    }

    private static float Chroma(ReadOnlySpan<ushort> plane, int i, int right, int down, int fx, int fy)
    {
        int top = (plane[i] >> 6) * (4 - fx) + (plane[i + right] >> 6) * fx;
        int bottom = (plane[i + down] >> 6) * (4 - fx) + (plane[i + down + right] >> 6) * fx;
        return ((top * (4 - fy) + bottom * fy) / 16f - 512) / 896f;
    }

    private static byte Srgb(float signal) =>
        Rgb16VideoFormat.ToSrgb((ushort)MathF.Round(Math.Clamp(signal, 0, 1) * ushort.MaxValue));
}
