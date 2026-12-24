using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class AppPreferencesTests
{
    internal static void Run()
    {
        var directory = Directory.CreateTempSubdirectory("sill-appearance-test-");
        try
        {
            var store = new AppPreferencesStore(directory.FullName);
            Check(store.Current is { Material: WindowMaterial.Mica, Font: InterfaceFont.Small, TextSize: 100, CloseToTray: true },
                "existing profiles start with Mica, Segoe UI Variable Small and tray close");
            int changes = 0;
            store.Changed += () => changes++;
            var customized = new AppPreferences(WindowMaterial.MicaAlt, ForegroundOpacity.Strong,
                new(SurfaceBlend.LuminousAcrylic, 70), new(SurfaceBlend.Backdrop, 40), new(SurfaceBlend.ColorOverlay, 55),
                AcrylicTint: 0x344156, Font: InterfaceFont.Display, TextSize: 145, CloseToTray: false);
            Check(customized.MenuStyle.Blend == SurfaceBlend.Original,
                "older card preferences keep the default acrylic menu material");
            store.Update(customized);
            store.Update(customized);
            Check(changes == 1 && new AppPreferencesStore(directory.FullName).Current == customized,
                "appearance and window behavior persist, identical changes do not rewrite");
            Check(store.Current.InstalledFont is null, "preset fonts need no installed family name");
            store.Update(customized with { InstalledFont = "  游ゴシック  " });
            Check(new AppPreferencesStore(directory.FullName).Current.InstalledFont == "游ゴシック",
                "localized font family names persist without surrounding whitespace");
            foreach (string invalid in new[] { " ", "file:font", "folder/font", @"folder\font", "#Font",
                "First,Second", "Face\0Name", new string('x', 256) })
                Check((customized with { InstalledFont = invalid }).Validated() == customized,
                    "invalid font sources preserve the preset");
            var validated = (customized with { Material = (WindowMaterial)300, Font = (InterfaceFont)300, TextSize = 1000,
                Banner = new((SurfaceBlend)300, -42), AcrylicTint = uint.MaxValue }).Validated();
            Check(validated is { Material: WindowMaterial.Mica, Font: InterfaceFont.Small, TextSize: 150, AcrylicTint: 0xFFFFFF } &&
                validated.Banner == new SurfaceAppearance(SurfaceBlend.Original, 0), "invalid values fall back or clamp");
            File.WriteAllText(Path.Combine(directory.FullName, "app-preferences.dpapi"), "invalid");
            store = new(directory.FullName);
            Check(store.Error is not null && store.Current == new AppPreferences(), "corrupt appearance data keeps the app usable");
            store.Update(customized);
            Check(store.Error is null && new AppPreferencesStore(directory.FullName).Current == customized, "saving repairs invalid data");
        }
        finally { directory.Delete(true); }
    }
}
