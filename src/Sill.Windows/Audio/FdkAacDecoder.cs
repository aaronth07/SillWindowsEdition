using System.Runtime.InteropServices;
using Sill.Windows.Protocol;

namespace Sill.Windows.Audio;

internal sealed unsafe class FdkAacDecoder : IDisposable
{
    private nint library, decoder;
    private readonly delegate* unmanaged[Cdecl]<nint, byte**, uint*, uint*, int> fill;
    private readonly delegate* unmanaged[Cdecl]<nint, short*, int, uint, int> decode;
    private readonly delegate* unmanaged[Cdecl]<nint, int*> info;
    private readonly delegate* unmanaged[Cdecl]<nint, void> close;

    internal static bool Available => FdkAacEncoder.HasExports("aacDecoder_Open", "aacDecoder_ConfigRaw",
        "aacDecoder_Fill", "aacDecoder_DecodeFrame", "aacDecoder_GetStreamInfo", "aacDecoder_Close");

    internal static bool ValidFormat(AudioFormat format) => format is
        { Codec: AudioCodec.AacEld, SampleRate: 48000, Channels: 2, FramesPerPacket: 480 or 512,
          Epoch: >= 0 and <= 65535, PrimingFrames: null or >= 0 and <= 4096, Cookie.Length: >= 3 and <= 256 } &&
        format.Cookie[0] == 0xf8 && (format.Cookie[1] >> 5) == 7; // Extended audio object type 39.

    internal FdkAacDecoder(AudioFormat format)
    {
        if (!ValidFormat(format)) throw new InvalidDataException("Unsupported AAC audio format.");
        library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "fdk-aac.dll"));
        try
        {
            var open = (delegate* unmanaged[Cdecl]<int, uint, nint>)NativeLibrary.GetExport(library, "aacDecoder_Open");
            var config = (delegate* unmanaged[Cdecl]<nint, byte**, uint*, int>)NativeLibrary.GetExport(library, "aacDecoder_ConfigRaw");
            fill = (delegate* unmanaged[Cdecl]<nint, byte**, uint*, uint*, int>)NativeLibrary.GetExport(library, "aacDecoder_Fill");
            decode = (delegate* unmanaged[Cdecl]<nint, short*, int, uint, int>)NativeLibrary.GetExport(library, "aacDecoder_DecodeFrame");
            info = (delegate* unmanaged[Cdecl]<nint, int*>)NativeLibrary.GetExport(library, "aacDecoder_GetStreamInfo");
            close = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(library, "aacDecoder_Close");
            decoder = open(0, 1); // TT_MP4_RAW
            if (decoder == 0) throw new InvalidOperationException("Could not open the AAC decoder.");
            fixed (byte* cookie = format.Cookie!)
            {
                byte* data = cookie;
                uint length = (uint)format.Cookie!.Length;
                if (config(decoder, &data, &length) != 0) throw new InvalidDataException("Invalid AAC configuration.");
            }
        }
        catch { Dispose(); throw; }
    }

    internal bool Decode(ReadOnlySpan<byte> packet, Span<short> output, int frames)
    {
        if (decoder == 0 || packet.IsEmpty || frames is not (480 or 512) || output.Length != frames * 2) return false;
        fixed (byte* bytes = packet)
        fixed (short* pcm = output)
        {
            byte* data = bytes;
            uint length = (uint)packet.Length, remaining = length;
            if (fill(decoder, &data, &length, &remaining) != 0 || remaining != 0 ||
                decode(decoder, pcm, output.Length, 0) != 0) return false;
            int* details = info(decoder);
            return details != null && details[0] == 48000 && details[1] == frames && details[2] == 2;
        }
    }

    public void Dispose()
    {
        if (decoder != 0) { close(decoder); decoder = 0; }
        if (library != 0) { NativeLibrary.Free(library); library = 0; }
    }
}
