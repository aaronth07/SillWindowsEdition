using System.Runtime.InteropServices;
using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Sill.Windows.Audio;

// Process loopback includes only the selected process and its children, independent of output device.
internal static class ProcessAudioCapture
{
    internal static async Task RunAsync(int processId, Action<short[], double> output, CancellationToken ct,
        Action? started = null, bool excludeProcess = false)
    {
        using var client = await ActivateAsync(processId, excludeProcess, ct).ConfigureAwait(false);
        await RunClientAsync(client, output, ct, started).ConfigureAwait(false);
    }

    internal static async Task RunClientAsync(AudioClient client, Action<short[], double> output,
        CancellationToken ct, Action? started = null, AudioPcmLayout? layout = null)
    {
        var format = layout ?? AudioPcmLayout.Stereo;
        client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback |
            AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
            200000, 0, format.CreateWaveFormat(), Guid.Empty);
        var capture = client.AudioCaptureClient;
        double clockOffset = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d -
            Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        client.Start();
        started?.Invoke();
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                while (capture.GetNextPacketSize() > 0)
                {
                    nint pointer = capture.GetBuffer(out int frames, out AudioClientBufferFlags flags, out _, out long qpc);
                    try
                    {
                        if (frames is < 0 or > 48000) throw new InvalidOperationException("Invalid process audio buffer length.");
                        short[] samples = new short[frames * format.Channels];
                        if ((flags & AudioClientBufferFlags.Silent) == 0)
                            Marshal.Copy(pointer, samples, 0, samples.Length);
                        double timestamp = (flags & AudioClientBufferFlags.TimestampError) == 0 && qpc > 0
                            ? clockOffset + qpc / 10_000_000d
                            : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d - frames / 48000d;
                        output(samples, timestamp);
                    }
                    finally { capture.ReleaseBuffer(frames); }
                }
        }
        finally { client.Stop(); }
    }

    private static async Task<AudioClient> ActivateAsync(int processId, bool excludeProcess, CancellationToken ct)
    {
        if (processId <= 0) throw new ArgumentOutOfRangeException(nameof(processId));
        nint parameters = Marshal.AllocHGlobal(12), variant = Marshal.AllocHGlobal(24);
        IActivateAudioInterfaceAsyncOperation? operation = null;
        var completion = new Completion();
        try
        {
            Marshal.WriteInt32(parameters, 0, 1); // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            Marshal.WriteInt32(parameters, 4, processId);
            Marshal.WriteInt32(parameters, 8, excludeProcess ? 1 : 0);
            for (int offset = 0; offset < 24; offset += 4) Marshal.WriteInt32(variant, offset, 0);
            Marshal.WriteInt16(variant, 65); // VT_BLOB
            Marshal.WriteInt32(variant, 8, 12);
            Marshal.WriteIntPtr(variant, 16, parameters);
            Guid iid = typeof(IAudioClient).GUID;
            Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid,
                variant, completion, out operation));
            try { return await completion.Result.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
            catch
            {
                _ = completion.Result.Task.ContinueWith(task => task.Result.Dispose(), CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
        }
        finally
        {
            if (operation is not null) Marshal.ReleaseComObject(operation);
            Marshal.FreeHGlobal(variant);
            Marshal.FreeHGlobal(parameters);
            GC.KeepAlive(completion);
        }
    }

    [DllImport("Mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync(string deviceInterfacePath, ref Guid iid,
        nint activationParameters, IActivateAudioInterfaceCompletionHandler completion,
        out IActivateAudioInterfaceAsyncOperation operation);

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Completion : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        internal TaskCompletionSource<AudioClient> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            object? activated = null;
            try
            {
                Marshal.ThrowExceptionForHR(operation.GetActivateResult(out int result, out activated));
                Marshal.ThrowExceptionForHR(result);
                if (activated is not IAudioClient client) throw new InvalidOperationException("Process audio activation returned no audio client.");
                Result.TrySetResult(new AudioClient(client));
                activated = null;
            }
            catch (Exception error) { Result.TrySetException(error); }
            finally { if (activated is not null && Marshal.IsComObject(activated)) Marshal.ReleaseComObject(activated); }
            return 0;
        }
    }
}
