using Microsoft.UI.Xaml.Controls;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    private static void CheckInstalledFont(ComboBox picker, AppSettingsPage page, AppPreferencesStore preferences)
    {
        int index = AppAppearance.FindFont("  cOnSoLaS  ");
        if (!picker.IsEditable || !picker.IsTextSearchEnabled || index <= (int)InterfaceFont.System ||
            !Equals(picker.Items[index], "Consolas"))
            throw new InvalidOperationException("The editable font picker did not match an installed Windows font.");
        if (AppAppearance.FontIndex(preferences.Current with { InstalledFont = "Sill Missing Test Family" }) !=
            (int)InterfaceFont.Small)
            throw new InvalidOperationException("A missing installed font did not restore the default family.");
        picker.SelectedIndex = index;
        var heading = Children<TextBlock>(page).Single(text => text.Text == "App settings");
        if (preferences.Current.InstalledFont != "Consolas" || heading.FontFamily.Source != "Consolas")
            throw new InvalidOperationException("Choosing an installed family did not update the live settings page.");
    }
}
