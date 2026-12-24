using System.Collections.Concurrent;
using Sill.Windows.Protocol;
using Sill.Windows.Networking;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerClient
{
    private sealed record CompatibilityCache(SavedHost? Pin, RemoteCatalog? Raw, CompatibilitySession? Session, MacCompatibilityState State);
    private readonly ConcurrentDictionary<(string Address, int Port, bool AutoDetect), CompatibilityCache> compatibilityCache = new();
    private readonly object compatibilityGate = new();
    private readonly ConcurrentDictionary<string, RemoteCatalog> rawCatalogs = new();
    private readonly ConcurrentDictionary<(string Address, int Port), CompatibilitySession> activeCompatibility = new();

    private sealed record CompatibilitySession((string Address, int Port) Key, Func<bool> AutoDetect,
        Action<RemoteCatalog> Catalog, ViewerFileSession? Files, bool HandshakeHlg, bool HdrAvailable, SavedHost Host,
        bool Pinned)
    {
        internal volatile bool AllowsInput;
    }

    // A peer's sessionPaired flag cannot establish its identity. Keep the certificate verified
    // by TLS and the local pairing fixed for the entire session, including the first Hello.
    private CompatibilityLifetime RegisterSession(CompatibilitySession session)
    {
        lock (compatibilityGate)
        {
            var current = pins.GetValueOrDefault(session.Key);
            if (current?.FingerprintKey != (session.Pinned ? session.Host.FingerprintKey : null))
                throw new System.Security.Authentication.AuthenticationException("The pairing changed. Connect again.");
            if (!activeCompatibility.TryAdd(session.Key, session))
                throw new ArgumentException("This computer is already connected.");
            return new(this, session);
        }
    }

    private sealed class CompatibilityLifetime(ViewerClient client, CompatibilitySession session) : IDisposable
    {
        public void Dispose()
        {
            client.activeCompatibility.TryRemove(new KeyValuePair<(string Address, int Port), CompatibilitySession>(session.Key, session));
            if (!client.pins.Values.Any(pin => pin.FingerprintKey == session.Host.FingerprintKey) &&
                !client.activeCompatibility.Values.Any(active => active.Host.FingerprintKey == session.Host.FingerprintKey))
                client.rawCatalogs.TryRemove(session.Host.FingerprintKey, out _);
            client.compatibilityCache.TryRemove((session.Key.Address, session.Key.Port, false), out _);
            client.compatibilityCache.TryRemove((session.Key.Address, session.Key.Port, true), out _);
        }
    }

    internal MacCompatibilityState CompatibilityFor(string address, int port, bool autoDetect)
        => CompatibilityForKey(Key(address, port), autoDetect);

    private MacCompatibilityState CompatibilityForKey((string Address, int Port) key, bool autoDetect)
    {
        pins.TryGetValue(key, out var pin);
        activeCompatibility.TryGetValue(key, out var session);
        pin ??= session?.Host;
        var raw = pin is null ? null : rawCatalogs.GetValueOrDefault(pin.FingerprintKey);
        var cacheKey = (key.Address, key.Port, autoDetect);
        if (compatibilityCache.TryGetValue(cacheKey, out var cached) && ReferenceEquals(cached.Pin, pin) &&
            ReferenceEquals(cached.Raw, raw) && ReferenceEquals(cached.Session, session)) return cached.State;
        var state = MacCompatibility.Evaluate(pin, raw, autoDetect, session?.HandshakeHlg == true, session is not null, session?.HdrAvailable == true);
        compatibilityCache[cacheKey] = new(pin, raw, session, state);
        return state;
    }

    internal RemoteCatalog? RawCatalogFor(string address, int port)
    {
        var key = Key(address, port);
        var host = pins.GetValueOrDefault(key) ?? activeCompatibility.GetValueOrDefault(key)?.Host;
        return host is null ? null : rawCatalogs.GetValueOrDefault(host.FingerprintKey);
    }

    internal WireMessage BuildViewport(string address, int port, ViewerViewport viewport, bool autoDetect)
        => ViewerCommands.Viewport(CompatibilityFor(address, port, autoDetect).TitlebarHitTest
            ? viewport : viewport with { TitlebarHitTest = null });

    internal void SetMacCompatibility(string address, int port, bool? enabled)
    {
        var key = Key(address, port);
        lock (compatibilityGate)
        {
            if (!pins.TryGetValue(key, out var pin)) throw new ArgumentException("Pair with this host before saving Mac compatibility.");
            UpdatePeerPins(pin.Fingerprint, host => host with { MacCompatibilityOverride = enabled });
        }
        RefreshMacCompatibility(address, port);
    }

    internal void RefreshMacCompatibility(string address, int port)
    {
        var key = Key(address, port);
        var pin = pins.GetValueOrDefault(key) ?? activeCompatibility.GetValueOrDefault(key)?.Host;
        if (pin is null) return;
        string fingerprint = pin.FingerprintKey;
        if (!rawCatalogs.TryGetValue(fingerprint, out var raw)) return;
        foreach (var session in activeCompatibility.Values)
        {
            var activePin = pins.GetValueOrDefault(session.Key) ?? session.Host;
            if (activePin.FingerprintKey != fingerprint) continue;
            var projected = MacCompatibility.Project(raw, CompatibilityFor(session.Key.Address, session.Key.Port, session.AutoDetect()));
            // Catalog updates are serialized with receive-loop file state changes by ViewerFileSession.
            if (session.Files is { } files) _ = files.UpdateCatalogAsync(projected);
            session.Catalog(projected);
        }
    }

    private async Task ApplyCatalogAsync(CompatibilitySession session, RemoteCatalog raw)
    {
        session.AllowsInput = raw.AllowsInput;
        if (!session.Pinned)
            raw = raw with { OpenConnection = true, Files = null, FilesDrag = null };
        lock (compatibilityGate)
        {
            var pin = pins.GetValueOrDefault(session.Key) ?? session.Host;
            rawCatalogs[pin.FingerprintKey] = raw;
            // Replace the complete advertisement, including absence, after each authenticated catalog.
            // This prevents an old branch marker surviving a stock-host downgrade.
            try
            {
                if (session.Pinned) UpdatePeerPins(pin.Fingerprint, host => host with
                {
                    HostPlatform = raw.HostPlatform,
                    SillMacFeatures = raw.SillMacFeatures?.ToArray()
                });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                // The live authenticated advertisement remains usable when storage is unavailable.
            }
        }
        var projected = MacCompatibility.Project(raw, CompatibilityFor(session.Key.Address, session.Key.Port, session.AutoDetect()));
        if (!raw.AllowsInput) session.Catalog(projected);
        if (session.Files is { } files) await files.UpdateCatalogAsync(projected).ConfigureAwait(false);
        if (raw.AllowsInput) session.Catalog(projected);
    }

    private void UpdatePeerPins(byte[] fingerprint, Func<SavedHost, SavedHost> update)
    {
        var previous = pins.Where(pair => pair.Value.Fingerprint.AsSpan().SequenceEqual(fingerprint)).ToArray();
        bool changed = false;
        foreach (var pair in previous)
        {
            var next = update(pair.Value);
            if (next.MacCompatibilityOverride == pair.Value.MacCompatibilityOverride && next.HostPlatform == pair.Value.HostPlatform &&
                next.PenPressure == pair.Value.PenPressure &&
                ((next.SillMacFeatures is null && pair.Value.SillMacFeatures is null) ||
                    next.SillMacFeatures is not null && pair.Value.SillMacFeatures is not null && next.SillMacFeatures.SequenceEqual(pair.Value.SillMacFeatures))) continue;
            pins[pair.Key] = next;
            changed = true;
        }
        if (!changed) return;
        try { SavePins(); }
        catch { foreach (var pair in previous) pins[pair.Key] = pair.Value; throw; }
    }

    private static ViewerCallbacks? FilterCallbacks(ViewerCallbacks? callbacks, Func<MacCompatibilityState> compatibility, bool pinned)
    {
        if (!pinned && callbacks is { } original)
            callbacks = original with
            {
                Clipboard = null,
                Settings = value => original.Settings?.Invoke(value.SessionPaired == true
                    ? value with { SessionPaired = false } : value)
            };
        if (callbacks?.Pointer is not { } pointer) return callbacks;
        return callbacks with { Pointer = value =>
        {
            var state = compatibility();
            pointer(value with { WindowID = state.TitlebarHitTest || state.FocusedWindow || state.FinderDrag ? value.WindowID : null,
                TitlebarHit = state.TitlebarHitTest ? value.TitlebarHit : null });
        } };
    }
}
