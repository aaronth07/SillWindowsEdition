using System.Runtime.InteropServices;

namespace Sill.Windows.Audio;

// ABI from fdk-aac 2.0.3 aacenc_lib.h. INT_PCM uses the upstream default of 16 bits.
internal sealed unsafe class FdkAacEncoder : IDisposable
{
    private nint library, encoder;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, uint, int> setParam;
    private readonly delegate* unmanaged[Cdecl]<nint, BufferDescriptor*, BufferDescriptor*, InputArguments*, OutputArguments*, int> encode;
    private readonly delegate* unmanaged[Cdecl]<nint*, int> close;
    internal int FramesPerPacket { get; }
    internal int PrimingFrames { get; }
    internal byte[] Cookie { get; }

    internal static bool Available => HasExports("aacEncOpen", "aacEncoder_SetParam", "aacEncEncode", "aacEncInfo", "aacEncClose");

    internal static bool HasExports(params string[] names)
    {
        if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, "fdk-aac.dll"), out var handle)) return false;
        try { return names.All(name => NativeLibrary.TryGetExport(handle, name, out _)); }
        finally { NativeLibrary.Free(handle); }
    }

    internal FdkAacEncoder()
    {
        library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "fdk-aac.dll"));
        try
        {
            var open = (delegate* unmanaged[Cdecl]<nint*, uint, uint, int>)NativeLibrary.GetExport(library, "aacEncOpen");
            setParam = (delegate* unmanaged[Cdecl]<nint, uint, uint, int>)NativeLibrary.GetExport(library, "aacEncoder_SetParam");
            encode = (delegate* unmanaged[Cdecl]<nint, BufferDescriptor*, BufferDescriptor*, InputArguments*, OutputArguments*, int>)NativeLibrary.GetExport(library, "aacEncEncode");
            close = (delegate* unmanaged[Cdecl]<nint*, int>)NativeLibrary.GetExport(library, "aacEncClose");
            var info = (delegate* unmanaged[Cdecl]<nint, EncoderInfo*, int>)NativeLibrary.GetExport(library, "aacEncInfo");
            nint opened = 0;
            Check(open(&opened, 0, 2));
            encoder = opened;
            Set(0x0100, 39); // AOT_ER_AAC_ELD
            Set(0x0101, 128000); // bitrate
            Set(0x0103, 48000); // sample rate
            Set(0x0104, 0); // disable SBR for the protocol's 48 kHz packets
            Set(0x0105, 512); // frame length
            Set(0x0106, 2); // stereo
            Set(0x0107, 1); // WAV channel order
            Set(0x0300, 0); // raw access units, ASC delivered separately
            Check(encode(encoder, null, null, null, null));
            EncoderInfo details = default;
            Check(info(encoder, &details));
            if (details.FrameLength != 512 || details.InputChannels != 2 || details.ConfigurationSize is 0 or > 64)
                throw new InvalidOperationException("AAC encoder returned an unsupported format.");
            FramesPerPacket = (int)details.FrameLength;
            PrimingFrames = (int)details.Delay;
            Cookie = new ReadOnlySpan<byte>(details.Configuration, (int)details.ConfigurationSize).ToArray();
        }
        catch { Dispose(); throw; }
    }

    internal byte[]? Encode(ReadOnlySpan<short> samples)
    {
        ObjectDisposedException.ThrowIf(encoder == 0, this);
        if (samples.Length != FramesPerPacket * 2) throw new ArgumentException("A stereo AAC frame is required.", nameof(samples));
        byte[] output = new byte[4096];
        fixed (short* inputPointer = samples)
        fixed (byte* outputPointer = output)
        {
            nint inputBuffer = (nint)inputPointer, outputBuffer = (nint)outputPointer;
            int inputId = 0, outputId = 3, inputSize = samples.Length * 2, outputSize = output.Length;
            int inputElement = 2, outputElement = 1;
            BufferDescriptor input = new() { Count = 1, Buffers = &inputBuffer, Identifiers = &inputId, Sizes = &inputSize, ElementSizes = &inputElement };
            BufferDescriptor result = new() { Count = 1, Buffers = &outputBuffer, Identifiers = &outputId, Sizes = &outputSize, ElementSizes = &outputElement };
            InputArguments arguments = new() { Samples = samples.Length };
            OutputArguments written = default;
            Check(encode(encoder, &input, &result, &arguments, &written));
            if (written.Samples != samples.Length || written.Bytes < 0 || written.Bytes > output.Length)
                throw new InvalidOperationException("AAC encoder returned invalid packet lengths.");
            return written.Bytes == 0 ? null : output.AsSpan(0, written.Bytes).ToArray();
        }
    }

    private void Set(uint parameter, uint value) => Check(setParam(encoder, parameter, value));
    private static void Check(int result)
    {
        if (result != 0) throw new InvalidOperationException($"AAC encoder failed (0x{result:X}).");
    }

    public void Dispose()
    {
        if (encoder != 0)
        {
            nint released = encoder;
            encoder = 0;
            if (close != null) close(&released);
        }
        if (library != 0) { NativeLibrary.Free(library); library = 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferDescriptor
    {
        internal int Count;
        internal nint* Buffers;
        internal int* Identifiers;
        internal int* Sizes;
        internal int* ElementSizes;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct InputArguments { internal int Samples, AncillaryBytes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct OutputArguments { internal int Bytes, Samples, AncillaryBytes, Reservoir; }
    [StructLayout(LayoutKind.Sequential)]
    private struct EncoderInfo
    {
        internal uint MaxOutputBytes, MaxAncillaryBytes, InputFill, InputChannels, FrameLength, Delay, CoreDelay;
        internal fixed byte Configuration[64];
        internal uint ConfigurationSize;
    }
}
