using System.Runtime.InteropServices;

namespace Sill.Windows.Viewer;

// SDR output for a decoded HLG picture when the scRGB presenter loses its device.
// The transfer functions and gamut conversion match HdrViewerSurface's SDR shader.
internal static class HlgSdrBitmap
{
    private const int TableSize = 16384;
    private static readonly float[] inverseHlg = Table(signal => signal <= .5 ? signal * signal / 3 :
        (Math.Exp((signal - .55991073) / .17883277) + .28466892) / 12);
    private static readonly float[] displayGain = Table(luma =>
    {
        double gain = Math.Pow(Math.Max(luma, 1e-10), .2) * (1000d / 203);
        double relative = luma * gain;
        return gain * (1 + relative / 25) / (1 + relative);
    });
    private static readonly byte[] srgb = Enumerable.Range(0, TableSize + 1).Select(i =>
    {
        double value = (double)i / TableSize;
        return (byte)Math.Round(255 * (value <= .0031308 ? 12.92 * value : 1.055 * Math.Pow(value, 1 / 2.4) - .055));
    }).ToArray();

    internal static void Convert(byte[] p010, HlgVideoFormat format, byte[] destination, CancellationToken token)
    {
        int width = format.Width, height = format.Height;
        if (width is < 2 or > 4096 || height is < 2 or > 4096 || ((width | height) & 1) != 0 ||
            p010.Length < width * height * 3 || destination.Length < width * height * 4)
            throw new ArgumentException("Incomplete P010 video frame.");
        Parallel.For(0, height, new ParallelOptions { CancellationToken = token,
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) }, y =>
        {
            var samples = MemoryMarshal.Cast<byte, ushort>(p010.AsSpan());
            var row = MemoryMarshal.Cast<byte, uint>(destination.AsSpan(y * width * 4, width * 4));
            for (int x = 0; x < width; x++)
                row[x] = Sample(samples, format, x, y);
        });
    }

    internal static uint Sample(ReadOnlySpan<ushort> p010, HlgVideoFormat format, int x, int y)
    {
        int width = format.Width, height = format.Height;
        // Sample the same clamped 4:2:0 chroma grid as the shader, including HEVC chroma siting.
        float cx = Math.Clamp(x * .5f + (format.ChromaLocation is 0 or 2 or 4 ? 0 : -.25f), 0, width / 2 - 1);
        float cy = Math.Clamp(y * .5f + (format.ChromaLocation switch { 2 or 3 => 0, 4 or 5 => -.5f, _ => -.25f }), 0, height / 2 - 1);
        int left = (int)cx, top = (int)cy, right = Math.Min(left + 1, width / 2 - 1);
        int firstRow = width * height + top * width;
        int nextRow = width * height + Math.Min(top + 1, height / 2 - 1) * width;
        float fx = cx - left, fy = cy - top;
        float cb = Chroma(p010, firstRow, nextRow, left * 2, right * 2, fx, fy);
        float cr = Chroma(p010, firstRow, nextRow, left * 2 + 1, right * 2 + 1, fx, fy);
        float luma = ((p010[y * width + x] >> 6) - 64) / 876f;
        float r = inverseHlg[Index(luma + 1.4746f * cr)];
        float g = inverseHlg[Index(luma - .164553f * cb - .571353f * cr)];
        float b = inverseHlg[Index(luma + 1.8814f * cb)];
        float gain = displayGain[Index(.2627f * r + .6780f * g + .0593f * b)];
        float red   = (1.660491f * r - .587641f * g - .072850f * b) * gain;
        float green = (-.124550f * r + 1.132900f * g - .008349f * b) * gain;
        float blue  = (-.018151f * r - .100579f * g + 1.118730f * b) * gain;
        float peak = Math.Max(1, Math.Max(red, Math.Max(green, blue)));
        return 0xff000000u | (uint)srgb[Index(red / peak)] << 16 | (uint)srgb[Index(green / peak)] << 8 | srgb[Index(blue / peak)];
    }

    private static float Chroma(ReadOnlySpan<ushort> samples, int first, int next, int left, int right, float fx, float fy)
    {
        float a = float.Lerp(samples[first + left] >> 6, samples[first + right] >> 6, fx);
        float b = float.Lerp(samples[next + left] >> 6, samples[next + right] >> 6, fx);
        return (float.Lerp(a, b, fy) - 512) / 896;
    }

    private static int Index(float value) => Math.Clamp((int)(value * TableSize + .5f), 0, TableSize);
    private static float[] Table(Func<double, double> function) =>
        Enumerable.Range(0, TableSize + 1).Select(i => (float)function((double)i / TableSize)).ToArray();
}
