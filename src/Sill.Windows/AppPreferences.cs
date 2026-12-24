using System.Security.Cryptography;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;

namespace Sill.Windows;

internal enum WindowMaterial { Mica, MicaAlt, Acrylic, Solid, ThinAcrylic }
internal enum ForegroundOpacity { Clear, Light, Balanced, Strong, Opaque }
internal enum SurfaceBlend { Original, Backdrop, ColorOverlay, Acrylic, ThinAcrylic, LuminousAcrylic }
internal enum InterfaceFont { Small, Text, Display, Segoe, System }

internal sealed record SurfaceAppearance(SurfaceBlend Blend = SurfaceBlend.Original, int Amount = 50)
{
    internal SurfaceAppearance Validated() => new(Enum.IsDefined(Blend) ? Blend : SurfaceBlend.Original, Math.Clamp(Amount, 0, 100));
}

internal sealed record AppPreferences(WindowMaterial Material = WindowMaterial.Mica, ForegroundOpacity Foreground = ForegroundOpacity.Clear,
    SurfaceAppearance? Banner = null, SurfaceAppearance? Panels = null, SurfaceAppearance? Accent = null,
    uint AcrylicTint = 0x163C59, InterfaceFont Font = InterfaceFont.Small, int TextSize = 100, bool CloseToTray = true,
    int? WindowOpacity = null, SurfaceAppearance? Menus = null, bool AutoMacCompatibility = true,
    bool ComputerCards = false, string? InstalledFont = null)
{
    private static readonly SurfaceAppearance DefaultSurface = new();
    internal SurfaceAppearance BannerStyle => Banner ?? DefaultSurface;
    internal SurfaceAppearance PanelStyle => Panels ?? DefaultSurface;
    internal SurfaceAppearance MenuStyle => Menus ?? DefaultSurface;
    internal SurfaceAppearance AccentStyle => Accent ?? DefaultSurface;
    internal double ForegroundAlpha => WindowOpacity is { } opacity ? opacity / 100d : Foreground switch
    {
        ForegroundOpacity.Light => .25, ForegroundOpacity.Balanced => .5,
        ForegroundOpacity.Strong => .75, ForegroundOpacity.Opaque => 1, _ => 0
    };

    // WinUI interprets font sources as a family list or a URI with a face fragment.
    internal static string? FamilyName(string? value)
    {
        var name = value?.Trim();
        return name is { Length: > 0 and <= 255 } && !name.Any(char.IsControl) &&
            name.IndexOfAny([':', '/', '\\', '#', ',']) < 0 ? name : null;
    }

    internal AppPreferences Validated() => this with
    {
        Material = Enum.IsDefined(Material) ? Material : WindowMaterial.Mica,
        Foreground = Enum.IsDefined(Foreground) ? Foreground : ForegroundOpacity.Clear,
        Font = Enum.IsDefined(Font) ? Font : InterfaceFont.Small,
        InstalledFont = FamilyName(InstalledFont),
        TextSize = Math.Clamp(TextSize, 85, 150), AcrylicTint = AcrylicTint & 0xFFFFFF,
        WindowOpacity = WindowOpacity is { } opacity ? Math.Clamp(opacity, 0, 100) : null,
        Banner = Banner?.Validated(), Panels = Panels?.Validated(), Accent = Accent?.Validated(), Menus = Menus?.Validated()
    };
}

internal sealed class AppPreferencesStore
{
    private readonly string? path;
    internal AppPreferences Current { get; private set; } = new();
    internal string? Error { get; private set; }
    internal event Action? Changed;

    internal AppPreferencesStore(string? directory = null)
    {
        if (directory is null) return;
        path = Path.Combine(directory, "app-preferences.dpapi");
        if (!File.Exists(path)) return;
        try { Current = (Wire.Decode<AppPreferences>(SecretFile.Read(path)) ?? throw new InvalidDataException()).Validated(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        { Error = "Sill could not read your app settings. Defaults are in use."; }
    }

    internal void Update(AppPreferences next)
    {
        next = next.Validated();
        if (next == Current && Error is null) return;
        if (path is not null)
        {
            try { SecretFile.Write(path, Wire.Encode(next)); Error = null; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
            { Error = "Sill could not save your app settings. Changes apply for this session."; }
        }
        Current = next;
        Changed?.Invoke();
    }
}
