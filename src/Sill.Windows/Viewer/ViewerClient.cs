using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;
using Sill.Windows.Audio;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Video;

namespace Sill.Windows.Viewer;

internal sealed record SavedHost(string Address, int Port, byte[] Fingerprint, bool ClipboardEnabled = false, string? Name = null,
    bool ClipboardImages = false, bool? MacCompatibilityOverride = null, string? HostPlatform = null,
    string[]? SillMacFeatures = null, bool PenPressure = false)
{
    private string? fingerprintKey;
    internal string FingerprintKey => fingerprintKey ??= Base64Url.Encode(Fingerprint);
}
internal sealed record PairReply(bool Ok, string? Proof, string? Reason, string? MacID, string? Name = null,
    string? HostPlatform = null, string[]? SillMacFeatures = null);
internal sealed record VideoReceiveOptions(bool HardwareAcceleration = true, string? HardwareMethod = null,
    string PreferredCodec = "auto", int PreferredBitDepth = 8, bool PreferChroma444 = false);

internal sealed partial class ViewerClient(HostIdentity identity, string pinsPath, string ffmpeg)
{
    internal string FfmpegPath => ffmpeg;
    internal volatile bool AudioMuted;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Address, int Port), SavedHost> pins = new(LoadPins(pinsPath));

    internal (string Address, int Port)[] SavedHosts => pins.Keys.OrderBy(host => host.Address, StringComparer.OrdinalIgnoreCase)
        .ThenBy(host => host.Port).ToArray();

    internal KnownHost[] KnownHosts => pins.Values.Select(host => new KnownHost(host.Address, host.Port, host.Name)).ToArray();

    internal bool IsPaired(string address, int port) => pins.ContainsKey(Key(address, port));

    internal string? PairedDevice(string address, int port) =>
        pins.TryGetValue(Key(address, port), out var host) ? host.FingerprintKey : null;
    internal string[] PairedDevices => pins.Values.Select(host => host.FingerprintKey).Distinct().ToArray();

    internal bool ClipboardEnabled(string address, int port) => pins.TryGetValue(Key(address, port), out var host) && host.ClipboardEnabled;

    internal bool ClipboardImagesEnabled(string address, int port) => pins.TryGetValue(Key(address, port), out var host) && host.ClipboardImages;

    internal void SetClipboardEnabled(string address, int port, bool enabled, bool? images = null)
    {
        lock (compatibilityGate)
        {
            var key = Key(address, port);
            if (!pins.TryGetValue(key, out var previous)) throw new ArgumentException("Pair with this host before saving clipboard sharing.");
            var next = previous with { ClipboardEnabled = enabled, ClipboardImages = images ?? previous.ClipboardImages };
            if (next == previous) return;
            pins[key] = next;
            try { SavePins(); }
            catch { pins[key] = previous; throw; }
        }
    }

    internal void Forget(string address, int port)
    {
        lock (compatibilityGate)
        {
            var key = Key(address, port);
            if (activeCompatibility.ContainsKey(key)) throw new ArgumentException("Disconnect before forgetting this computer.");
            if (!pins.TryRemove(key, out var saved)) return;
            try { SavePins(); }
            catch { pins.TryAdd(key, saved); throw; }
            compatibilityCache.TryRemove((key.Address, key.Port, false), out _);
            compatibilityCache.TryRemove((key.Address, key.Port, true), out _);
            if (!pins.Values.Any(host => host.FingerprintKey == saved.FingerprintKey))
                rawCatalogs.TryRemove(saved.FingerprintKey, out _);
        }
    }

    internal async Task PairAsync(string address, int port, string enteredCode, CancellationToken ct)
    {
        var key = Key(address, port);
        if (pins.ContainsKey(key))
            throw new ArgumentException("Forget the saved pairing before pairing this address again.");
        var code = enteredCode.Replace(" ", "").Replace("-", "").Replace("\u00a0", "");
        if (!PairingCrypto.IsValidCode(code))
            throw new ArgumentException("Enter the complete 12-digit code shown on the host.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var session = await ConnectAsync(key.Address, key.Port, LanServer.PairingProtocol, null, deadline.Token);
        byte[] fingerprint = session.Fingerprint;
        byte[] proofKey = PairingCrypto.CodeKey(code, fingerprint);
        try
        {
            var request = new PairRequest(1, "code", Base64Url.Encode(PairingCrypto.DeviceProof(proofKey,
                identity.Fingerprint, fingerprint)), "Sill for Windows", "Windows");
            await Wire.WriteAsync(session.Tls, MessageKind.PairRequest, Wire.Encode(request), deadline.Token);
            var message = await Wire.ReadAsync(session.Tls, Wire.MaxPairingPayload, deadline.Token);
            var result = message?.Kind == MessageKind.PairResult ? Wire.Decode<PairReply>(message.Payload) : null;
            if (result?.Ok != true)
                throw new IOException(result?.Reason == "code" ? "The host declined the code. Open a fresh pairing code on the host."
                    : "The host did not accept pairing. Open pairing on the host and check its address and port.");
            var proof = Base64Url.Decode(result.Proof);
            if (proof is null || !CryptographicOperations.FixedTimeEquals(proof,
                PairingCrypto.HostProof(proofKey, fingerprint, identity.Fingerprint)) || result.MacID != HostIdentity.MakeHostId(fingerprint) || !MacCompatibility.ValidFeatures(result.SillMacFeatures))
                throw new AuthenticationException("The host's pairing response did not verify.");
            lock (compatibilityGate)
            {
                if (activeCompatibility.ContainsKey(key)) throw new ArgumentException("Disconnect before pairing this computer.");
                var peers = pins.Where(item => item.Value.Fingerprint.AsSpan().SequenceEqual(fingerprint)).ToArray();
                var peer = peers.FirstOrDefault().Value;
                var saved = new SavedHost(key.Address, key.Port, fingerprint, Name: PairingManager.CleanLabel(result.Name, key.Address),
                    MacCompatibilityOverride: peer?.MacCompatibilityOverride, HostPlatform: result.HostPlatform,
                    SillMacFeatures: result.SillMacFeatures, PenPressure: peer?.PenPressure == true);
                if (!pins.TryAdd(key, saved)) throw new ArgumentException("This host is already paired.");
                foreach (var item in peers) pins[item.Key] = item.Value with
                { HostPlatform = result.HostPlatform, SillMacFeatures = result.SillMacFeatures };
                try { SavePins(); }
                catch
                {
                    pins.TryRemove(key, out _);
                    foreach (var item in peers) pins[item.Key] = item.Value;
                    throw;
                }
                rawCatalogs.TryRemove(Base64Url.Encode(fingerprint), out _);
            }
        }
        finally { CryptographicOperations.ZeroMemory(proofKey); }
    }

    internal async Task ViewAsync(string address, int port, ChannelReader<WireMessage> outbound,
        Action<RemoteCatalog> catalog, Action<ViewerVideoFrame> frame, CancellationToken ct,
        ViewerCallbacks? callbacks = null, ViewerViewport? initialViewport = null, Action? clear = null,
        bool hdrSurfaceReady = false, Action<bool>? hdrNegotiated = null, bool playAudio = false,
        VideoReceiveOptions? videoOptions = null, string? audioEndpoint = null, bool highPrecisionSurfaceReady = false,
        string audioCodec = "auto", int audioChannels = 2, ViewerFileSession? files = null,
        Func<bool>? autoDetectMacFeatures = null, ViewerRecordingSession? recording = null)
    {
        autoDetectMacFeatures ??= () => true;
        var key = Key(address, port);
        pins.TryGetValue(key, out var pin);
        videoOptions ??= new();
        var formatSupportTask = VideoFormatSupport.ProbeDecoderAsync(ffmpeg, ct);
        bool hdrAvailable = hdrSurfaceReady && await HevcViewerDecoder.SupportsHdrAsync(ffmpeg, ct,
            videoOptions.HardwareAcceleration ? videoOptions.HardwareMethod : "none");
        VideoFormatSupport? requestedFormats = null;
        if (videoOptions.PreferredCodec == "av1" || videoOptions.PreferredBitDepth == 10 || videoOptions.PreferChroma444)
        {
            try { requestedFormats = await formatSupportTask.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
            catch (TimeoutException error) { throw new IOException("Video capability checks timed out. Reconnect or choose automatic HEVC video.", error); }
        }
        VideoFormatSupport formatSupport;
        try { formatSupport = requestedFormats ?? await formatSupportTask.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); }
        catch (TimeoutException) { formatSupport = new(false, false, false); }
        // Finish local probes before opening the transport. Some hosts only wait briefly for Hello.
        using var audio = playAudio ? ViewerAudioPlayback.TryCreate(audioEndpoint) : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var connection = await ConnectSessionAsync(key.Address, key.Port, pin?.Fingerprint, deadline.Token);
        callbacks?.RemoteRoute?.Invoke(connection.RemoteRoute);
        var sessionHost = pin ?? new SavedHost(key.Address, key.Port, connection.Fingerprint);
        bool hdrEnabled = hdrAvailable && MacCompatibility.Evaluate(sessionHost,
            rawCatalogs.GetValueOrDefault(sessionHost.FingerprintKey), autoDetectMacFeatures()).CanOfferHlg;
        if (pin is null) files = null;
        var compatibilitySession = new CompatibilitySession(key, autoDetectMacFeatures, catalog, files, hdrEnabled, hdrAvailable,
            sessionHost, pin is not null);
        using var compatibilityLifetime = RegisterSession(compatibilitySession);
        hdrNegotiated?.Invoke(hdrEnabled);
        try
        {
            await Wire.WriteAsync(connection.Tls, MessageKind.Hello, EncodeHello(hdrEnabled, audio is not null || recording is not null,
                formatSupport.ToPeer(videoOptions.PreferredCodec, videoOptions.PreferredBitDepth, videoOptions.PreferChroma444), audioCodec,
                Math.Min(audioChannels, audio?.MaximumChannels ?? (recording is null ? 2 : audioChannels)), files is not null), deadline.Token,
                timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d);
        }
        catch (IOException error) when (pin is null) { throw OpenSessionError(error); }
        var effectiveCallbacks = FilterCallbacks(callbacks, () => CompatibilityForKey(key, autoDetectMacFeatures()), pin is not null);
        if (initialViewport is not null)
        {
            var viewport = BuildViewport(address, port, initialViewport, autoDetectMacFeatures());
            await Wire.WriteAsync(connection.Tls, viewport.Kind, viewport.Payload, deadline.Token);
        }
        RemoteCatalog initialCatalog;
        while (true)
        {
            WireMessage? first;
            try { first = await Wire.ReadAsync(connection.Tls, Wire.MaxFramePayload, deadline.Token); }
            catch (IOException error) when (pin is null) { throw OpenSessionError(error); }
            if (first?.Kind == MessageKind.Goodbye)
            {
                var goodbye = Wire.Decode<RemoteGoodbye>(first.Payload) ?? new();
                callbacks?.Goodbye?.Invoke(goodbye);
                throw new IOException(goodbye.Message ?? "The host declined this session. Update Sill and check the host's pairing settings.");
            }
            if (first is null)
                throw pin is null ? OpenSessionError() : new IOException("The host did not open a Sill session. Check whether it still lists this device as paired.");
            if (first.Kind == MessageKind.WindowList && Wire.Decode<RemoteCatalog>(first.Payload) is { IsValid: true } initial)
            {
                recording?.UpdateCatalog(initial);
                await ApplyCatalogAsync(compatibilitySession, initial);
                initialCatalog = initial;
                break;
            }
            if (files != null && first.Kind == MessageKind.HostSettings &&
                Wire.Decode<RemoteHostSettings>(first.Payload) is { Settings: not null } settings)
                await files.UpdatePairingAsync(settings.SessionPaired == true);
            Dispatch(first, effectiveCallbacks);
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var recovery = new ViewerKeyframeRecovery();
        await using var decoder = new ViewerVideoSession(ffmpeg, frame, clear ?? (() => { }), hdrEnabled, lifetime.Token,
            videoOptions.HardwareAcceleration, videoOptions.HardwareMethod, highPrecisionSurfaceReady, recovery);
        var frames = new ViewerFrameQueue(recovery);
        var video = frames.RunAsync(decoder.WriteAsync, lifetime.Token);
        var reads = ReceiveAsync(connection.Tls, decoder, frames, recovery, initialCatalog, compatibilitySession, effectiveCallbacks, audio, files, recording, lifetime.Token);
        var writes = SendAsync(connection.Tls, outbound, recovery, () => CompatibilityForKey(key, autoDetectMacFeatures()),
            compatibilitySession, effectiveCallbacks?.SendingInput, lifetime.Token);
        try { await await Task.WhenAny(reads, writes, video, decoder.Completion); }
        finally
        {
            await lifetime.CancelAsync();
            connection.Dispose();
            try { await Task.WhenAll(reads, writes, video); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally { if (recording is not null) await recording.StopAsync().ConfigureAwait(false); }
        }
    }

    internal static byte[] EncodeHello(bool hdrEnabled, bool audioEnabled = false, VideoPeerCapabilities? videoCapabilities = null,
        string audioCodec = "auto", int audioChannels = 2, bool receiveFiles = false) => Wire.Encode(new
    {
        device = "Sill for Windows",
        appVersion = typeof(ViewerClient).Assembly.GetName().Version!.ToString(3),
        @protocol = 1,
        files = receiveFiles ? (int?)1 : null,
        audio = audioEnabled ? AudioCodec.Offer(audioCodec == "auto" && audioChannels != 2 ? AudioCodec.Pcm16 : audioCodec, FdkAacDecoder.Available) : null,
        audioChannels = audioChannels is 1 or 2 or 6 or 8 ? audioChannels : 2,
        videoHDR = hdrEnabled ? HevcConfiguration.HlgCapability : null,
        videoCapabilities
    });

    private async Task ReceiveAsync(Stream connection, ViewerVideoSession decoder, ViewerFrameQueue frames, ViewerKeyframeRecovery recovery,
        RemoteCatalog initialCatalog, CompatibilitySession compatibilitySession,
        ViewerCallbacks? callbacks, ViewerAudioPlayback? audio, ViewerFileSession? files, ViewerRecordingSession? recording, CancellationToken ct)
    {
        static (SourceChoice? Source, int? Display) VideoSource(RemoteCatalog catalog)
        {
            var selected = catalog.AllowsInput ? SourceChoice.Parse(catalog.Active) : null;
            return (selected, selected?.Kind == SourceKind.Desktop ? catalog.DesktopDisplay : null);
        }
        var source = VideoSource(initialCatalog);
        byte[]? configuration = null;
        if (source.Source is { Kind: not SourceKind.None }) recovery.AwaitKeyframe(Environment.TickCount64);
        while (true)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var message = await Wire.ReadAsync(connection, Wire.MaxFramePayload, deadline.Token);
            if (message is null)
                return;
            switch (message.Kind)
            {
                case MessageKind.WindowList when message.Payload.Length <= Wire.MaxOtherHostPayload:
                    if (Wire.Decode<RemoteCatalog>(message.Payload) is { IsValid: true } list)
                    {
                        var active = VideoSource(list);
                        recording?.UpdateCatalog(list);
                        if (!list.AllowsInput || source != active) audio?.Clear();
                        // Revoke controls and clear the picture before waiting on a busy decoder.
                        if (!list.AllowsInput) await ApplyCatalogAsync(compatibilitySession, list);
                        if (source != active)
                        {
                            await frames.ResetAsync();
                            await decoder.ChangeSourceAsync(active.Source is { Kind: not SourceKind.None });
                        }
                        source = active;
                        if (list.AllowsInput) await ApplyCatalogAsync(compatibilitySession, list);
                    }
                    break;
                case MessageKind.Audio:
                    if (source.Source is null) break;
                    recording?.Receive(message);
                    audio?.Receive(message.Payload, AudioMuted);
                    break;
                case MessageKind.ParameterSets:
                    if (source.Source is null) break;
                    if (configuration is null || !message.Payload.AsSpan().SequenceEqual(configuration))
                    {
                        await frames.ResetAsync();
                        configuration = await decoder.ConfigureAsync(message.Payload) ? message.Payload : null;
                    }
                    if (configuration is not null)
                        recording?.Receive(message);
                    else
                    {
                        recording?.InvalidateVideo();
                        recovery.ReportDamage(Environment.TickCount64);
                    }
                    break;
                case MessageKind.Frame:
                    if (source.Source is null or { Kind: SourceKind.None }) break;
                    // The decoder may rewrite length-prefixed HEVC in place. Recording owns its copy.
                    recording?.Receive(message);
                    frames.Submit(message);
                    break;
                case MessageKind.FileChunk or MessageKind.FileTransfer:
                    if (files != null) await files.ReceiveAsync(message, ct);
                    break;
                default:
                    if (files != null && message.Kind == MessageKind.HostSettings &&
                        Wire.Decode<RemoteHostSettings>(message.Payload) is { Settings: not null } settings)
                        await files.UpdatePairingAsync(settings.SessionPaired == true);
                    if (message.Kind == MessageKind.Pong && message.Payload.Length == 8)
                        recovery.ReportRoundTrip((Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency -
                            BinaryPrimitives.ReadDoubleBigEndian(message.Payload)) * 1000);
                    Dispatch(message, callbacks);
                    if (message.Kind == MessageKind.Goodbye) return;
                    break;
            }
        }
    }

    internal static void Dispatch(WireMessage message, ViewerCallbacks? callbacks)
    {
        if (callbacks is null) return;
        switch (message.Kind)
        {
            case MessageKind.HostSettings:
                if (Wire.Decode<RemoteHostSettings>(message.Payload) is { Settings: not null } settings)
                    callbacks.Settings?.Invoke(settings);
                break;
            case MessageKind.AppList:
                if (Wire.Decode<RemoteApp[]>(message.Payload) is { } apps && apps.All(app => app is not null && app.Name is not null && app.BundleID is not null))
                    callbacks.Apps?.Invoke(apps);
                break;
            case MessageKind.MacMenu:
                if (Wire.Decode<RemoteMenu>(message.Payload) is { } menu &&
                    (menu.Menus is null || menu.Menus.All(item => item is not null)) &&
                    (menu.Items is null || menu.Items.All(item => item is not null))) callbacks.Menu?.Invoke(menu);
                break;
            case MessageKind.Clipboard when callbacks.Clipboard is not null && message.Payload.Length <= Wire.MaxClipboardPayload:
                if (Wire.Decode<RemoteClipboard>(message.Payload) is { } clipboard &&
                    (clipboard.Image is { } image ? Desktop.ClipboardImage.IsImage(image) : ViewerClipboardSync.ValidText(clipboard.Text)))
                    callbacks.Clipboard?.Invoke(clipboard);
                break;
            case MessageKind.MacPointer:
                if (Wire.Decode<RemotePointer>(message.Payload) is { } pointer &&
                    (pointer.Inside != true || pointer.X is >= 0 and <= 1 && pointer.Y is >= 0 and <= 1))
                    callbacks.Pointer?.Invoke(pointer);
                break;
            case MessageKind.Goodbye:
                callbacks.Goodbye?.Invoke(Wire.Decode<RemoteGoodbye>(message.Payload) ?? new());
                break;
            case MessageKind.Pong:
                callbacks.PongPayload?.Invoke(message.Payload);
                if (message.Payload.Length == 8)
                {
                    var sent = BinaryPrimitives.ReadDoubleBigEndian(message.Payload);
                    double milliseconds = (Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency - sent) * 1000;
                    if (double.IsFinite(milliseconds) && milliseconds >= 0) callbacks.Pong?.Invoke(milliseconds);
                }
                break;
            case MessageKind.Thumbnail:
                if (ViewerCommands.Thumbnail(message.Payload) is { } thumbnail) callbacks.Thumbnail?.Invoke(thumbnail);
                break;
            case MessageKind.AppIcon:
                if (ViewerCommands.AppIcon(message.Payload) is { } icon) callbacks.AppIcon?.Invoke(icon);
                break;
            case MessageKind.CursorShape:
                if (ViewerCommands.Cursor(message.Payload) is { } cursor) callbacks.Cursor?.Invoke(cursor);
                break;
        }
    }

    private static async Task SendAsync(Stream connection, ChannelReader<WireMessage> outbound, ViewerKeyframeRecovery recovery,
        Func<MacCompatibilityState> compatibility, CompatibilitySession session, Action? sendingInput, CancellationToken ct)
    {
        if (session.AllowsInput)
            await Wire.WriteAsync(connection, MessageKind.FetchMenu, Wire.Encode(new { token = 0 }), ct);
        long nextPing = Environment.TickCount64 + 3000;
        while (true)
        {
            await SendMaintenance();
            using var interval = CancellationTokenSource.CreateLinkedTokenSource(ct);
            recovery.ArmSender(interval, nextPing);
            bool available;
            try { available = await outbound.WaitToReadAsync(interval.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                continue;
            }
            finally { recovery.DisarmSender(); }
            if (!available)
                return;
            while (outbound.TryRead(out var message))
            {
                // ClientStats includes the notice that a local recording has stopped.
                if (!session.AllowsInput && message.Kind is not (MessageKind.Ping or MessageKind.Pong or MessageKind.ClientStats or MessageKind.Goodbye)) continue;
                if (!session.Pinned && (message.Kind is MessageKind.FileChunk or MessageKind.FileTransfer ||
                    message.Kind == MessageKind.Clipboard && !message.ManualClipboard)) continue;
                if (message.CanSend is { } allowed && !allowed()) continue;
                if (message.Payload.Length > (message.Kind == MessageKind.Clipboard ? Wire.MaxClipboardPayload : Wire.MaxClientPayload))
                    throw new InvalidDataException("The command exceeds the client message size limit.");
                var filtered = MacCompatibility.FilterCommand(message, compatibility());
                if (filtered is null) continue;
                // The host acknowledges received input, excluding stale commands
                // discarded during a privacy pause or a failed paste.
                if (filtered.Kind is MessageKind.Input or MessageKind.Pen) sendingInput?.Invoke();
                await Wire.WriteAsync(connection, filtered.Kind, filtered.Payload, ct, filtered.Timestamp, filtered.IsKeyframe);
                await SendMaintenance();
            }
        }

        async ValueTask SendMaintenance()
        {
            long now = Environment.TickCount64;
            if (recovery.TryRequest(now))
                await Wire.WriteAsync(connection, MessageKind.KeyframeRequest, ReadOnlyMemory<byte>.Empty, ct);
            if (now < nextPing) return;
            var ping = new byte[8];
            BinaryPrimitives.WriteDoubleBigEndian(ping, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
            await Wire.WriteAsync(connection, MessageKind.Ping, ping, ct);
            nextPing = now + 3000;
        }
    }

    private async Task<ViewerTls> ConnectAsync(string address, int port, string alpn, byte[]? pin, CancellationToken ct)
    {
        var tcp = new TcpClient();
        SslStream? tls = null;
        try
        {
            await tcp.ConnectAsync(address, port, ct);
            tcp.NoDelay = true;
            if (pin is null && alpn == LanServer.SessionProtocol && IsRemoteRoute(tcp.Client.RemoteEndPoint, tcp.Client.LocalEndPoint))
                throw new AuthenticationException("Pair with this host on its local network before connecting remotely.");
            byte[]? fingerprint = null;
            tls = new SslStream(tcp.GetStream());
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = address,
                ClientCertificates = new X509CertificateCollection { identity.Certificate },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity.Certificate,
                EnabledSslProtocols = SslProtocols.Tls13, AllowTlsResume = false, AllowRenegotiation = false,
                ApplicationProtocols = [new(alpn)],
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    fingerprint = HostIdentity.GetFingerprint(certificate);
                    return fingerprint is not null && (pin is null || CryptographicOperations.FixedTimeEquals(pin, fingerprint));
                }
            }, ct);
            if (fingerprint is null || tls.SslProtocol != SslProtocols.Tls13 || !tls.IsMutuallyAuthenticated ||
                tls.NegotiatedApplicationProtocol.ToString() != alpn)
                throw new AuthenticationException("The host did not negotiate the Sill TLS protocol.");
            return new(tcp, tls, fingerprint);
        }
        catch { tls?.Dispose(); tcp.Dispose(); throw; }
    }

    private async Task<ViewerTls> ConnectSessionAsync(string address, int port, byte[]? pin, CancellationToken ct)
    {
        try { return await ConnectAsync(address, port, LanServer.SessionProtocol, pin, ct); }
        catch (Exception error) when (pin is null && error is AuthenticationException or IOException)
        {
            throw OpenSessionError(error);
        }
    }

    private static IOException OpenSessionError(Exception? error = null) => new(
        "The host did not accept a connection without pairing. If it requires pairing, open pairing on the host and enter its 12-digit code. Pair on the local network before connecting remotely.", error);

    internal static bool IsHostAddress(string address)
    {
        address = address.Trim().Trim('[', ']');
        return address.Length is > 0 and <= 255 && Uri.CheckHostName(address) != UriHostNameType.Unknown;
    }

    private static (string Address, int Port) Key(string address, int port)
    {
        address = address.Trim().Trim('[', ']').ToLowerInvariant();
        if (!IsHostAddress(address) || port is < 1 or > 65535)
            throw new ArgumentException("Enter the host's IP address or DNS name and its Sill port.");
        return (address, port);
    }

    private static Dictionary<(string, int), SavedHost> LoadPins(string path)
    {
        if (!File.Exists(path)) return [];
        var data = SecretFile.Read(path);
        try
        {
            var hosts = Wire.Decode<SavedHost[]>(data) ?? throw new CryptographicException("Invalid viewer pairing data.");
            if (hosts.Length > 128 || hosts.Any(host => host?.Fingerprint?.Length != 32 || !MacCompatibility.ValidFeatures(host.SillMacFeatures)))
                throw new CryptographicException("Invalid viewer pairing data.");
            return hosts.ToDictionary(host => Key(host.Address, host.Port));
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private void SavePins()
    {
        lock (compatibilityGate)
        {
            if (pins.Count > 128) throw new IOException("Viewer storage has reached its paired host limit.");
            var data = Wire.Encode(pins.Values.ToArray());
            try { SecretFile.Write(pinsPath, data); }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
    }

    internal static bool IsRemoteRoute(EndPoint? remote, EndPoint? local)
        => remote is not IPEndPoint remoteIp || local is not IPEndPoint localIp ||
            !LanAddressPolicy.IsAllowed(remoteIp.Address, localIp.Address);

    private sealed class ViewerTls(TcpClient client, SslStream tls, byte[] fingerprint) : IDisposable
    {
        internal SslStream Tls { get; } = tls;
        internal byte[] Fingerprint { get; } = fingerprint;
        internal bool RemoteRoute => IsRemoteRoute(client.Client.RemoteEndPoint, client.Client.LocalEndPoint);
        public void Dispose() { Tls.Dispose(); client.Dispose(); }
    }
}
