using System.Text.Json;
using System.Text.Json.Nodes;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

internal sealed record MacCompatibilityState(bool? Override, bool IsWindowsHost, bool TitlebarHitTest,
    bool FocusedWindow, bool FinderDrag, bool Hlg, bool HandshakeHlg, bool UiEnabled, string Status,
    bool SessionActive = false, bool HdrAvailable = false)
{
    // HDR Test reads the first Hello without advertising the Mac compatibility extensions.
    internal bool CanOfferHlg { get; init; } = Hlg;
    internal bool ReconnectRequired => SessionActive && HdrAvailable && CanOfferHlg != HandshakeHlg;
}

internal static class MacCompatibility
{
    internal static bool ValidFeatures(string[]? features) => features is null ||
        features.Length <= 32 && features.All(feature => feature is { Length: > 0 and <= 64 });

    // A codec is not a platform identifier. Unmarked peers can always use NextDisplay.
    internal static bool IsWindowsCatalog(RemoteCatalog raw) => raw.HostPlatform == "windows";

    internal static MacCompatibilityState Evaluate(SavedHost? pin, RemoteCatalog? raw, bool autoDetect,
        bool handshakeHlg = false, bool sessionActive = false, bool hdrAvailable = false)
    {
        if (pin is null) return new(null, false, false, false, false, false, false, false, "Pair with this host first.");
        bool windows = raw is null ? pin.HostPlatform == "windows" :
            IsWindowsCatalog(raw);
        string[]? features = raw is null ? pin.SillMacFeatures : raw.SillMacFeatures;
        bool manual = pin.MacCompatibilityOverride == true && features is null;
        bool enabled = windows || (pin.MacCompatibilityOverride ?? autoDetect);
        bool available = raw is not { Locked: true } and not { OffConsole: true };
        bool Has(string feature) => features?.Contains(feature, StringComparer.Ordinal) == true;
        bool titlebar = enabled && (windows || manual || Has("titlebarHitTest") || features is null && raw?.FilesDrag is > 0);
        bool focus = enabled && (windows || manual || Has("focusedWindow") || features is null && raw?.FocusedWindowID is > 0);
        bool finder = enabled && (windows || manual || Has("finderDrag") || features is null && raw?.FilesDrag is > 0);
        bool hlg = enabled && (windows || manual || Has("hlg"));
        string status = windows ? "Windows host extensions are available." :
            !enabled ? "Mac features are turned off." : manual ? "Mac features are manually enabled for this host." :
            titlebar || focus || finder || hlg ? "Compatible Mac features are available." :
            raw is null && features is null ? "Connect to this computer to check its compatibility features." :
            "This host uses standard Sill controls.";
        return new(pin.MacCompatibilityOverride, windows, titlebar && available, focus && available, finder && available,
            hlg, handshakeHlg, !windows, status, sessionActive, hdrAvailable)
        {
            // The first Hello precedes the new catalog. Never suppress a decoder capability
            // because an earlier build of the host omitted it. The stream determines actual HDR.
            CanOfferHlg = enabled
        };
    }

    internal static RemoteCatalog Project(RemoteCatalog raw, MacCompatibilityState state) => raw with
    {
        // The Windows Hello does not opt in to viewing another login session.
        Locked = raw.OffConsole == true ? true : raw.Locked,
        Windows = raw.AllowsInput ? raw.Windows : [],
        FocusedWindowID = state.FocusedWindow ? raw.FocusedWindowID : null,
        FilesDrag = state.FinderDrag ? raw.FilesDrag : null,
        EffectiveMacFeatures = state
    };

    // Filter again at transmission time so queued commands honor settings and lock changes.
    internal static WireMessage? FilterCommand(WireMessage message, MacCompatibilityState state)
    {
        if (message.Kind == MessageKind.Viewport && !state.TitlebarHitTest)
            return RemoveFields(message, "titlebarHitTest");
        if (message.Kind == MessageKind.FileTransfer && !state.FinderDrag)
        {
            if (Wire.Decode<JsonElement>(message.Payload) is { ValueKind: JsonValueKind.Object } json &&
                json.TryGetProperty("dragFrom", out _)) return null;
            return RemoveFields(message, "dropWindowID");
        }
        return message;
    }

    private static WireMessage RemoveFields(WireMessage message, params string[] fields)
    {
        // Keep unknown extension properties and the existing queue consent callback intact.
        if (JsonNode.Parse(message.Payload) is not JsonObject json) return message;
        bool changed = false;
        foreach (string field in fields) changed |= json.Remove(field);
        return changed ? message with { Payload = Wire.Encode(json) } : message;
    }
}
