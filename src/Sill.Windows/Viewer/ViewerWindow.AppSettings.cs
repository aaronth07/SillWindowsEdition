using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private readonly AppPreferencesStore appPreferences;
    private AppSettingsPage? appSettingsPage;
    private Button? appSettingsButton;

    private void ShowAppSettings()
    {
        RestoreRegularView();
        if (appSettingsPage is null)
        {
            appSettingsPage = new AppSettingsPage(appPreferences, CloseAppSettings, BuildLocalPlaybackSettings);
            Grid.SetRow(appSettingsPage, 5);
            interfaceRoot.Children.Add(appSettingsPage);
        }
        hostPicker.StopSearch();
        connectionPanel.Visibility = Visibility.Collapsed;
        appSettingsPage.Visibility = Visibility.Visible;
        appSettingsPage.Refresh();
        ShowPreviewStrip();
        UpdateSessionControls();
    }

    private void CloseAppSettings()
    {
        if (appSettingsPage is null || appSettingsPage.Visibility != Visibility.Visible) return;
        appSettingsPage.Visibility = Visibility.Collapsed;
        connectionPanel.Visibility = session is null ? Visibility.Visible : Visibility.Collapsed;
        if (session is null && hostPicker.Visibility == Visibility.Visible) hostPicker.StartDiscovery();
        ShowPreviewStrip();
        UpdateSessionControls();
        if (viewingToolbar.Visibility == Visibility.Visible)
        {
            settingsButton.Focus(FocusState.Programmatic);
            ScheduleViewport();
        }
        else appSettingsButton?.Focus(FocusState.Programmatic);
    }

    internal void RefreshAppAppearance()
    {
        var preferences = appPreferences.Current;
        if (!isSeamless) RestoreAppBackdrop();
        if (landingBanner is null) return;
        landingBannerHeading.Foreground = landingBannerDetail.Foreground =
            AppAppearance.ApplyBanner(landingBannerMaterial, landingBanner.Background, preferences);
        UpdateLandingSettingsButton();
        if (pairThisPc is not null) AppAppearance.ApplyPanelButton(pairThisPc, preferences);
        hostPicker.ApplyAppearance();
        foreach (var tile in previewTiles.Values) AppAppearance.ApplyPanelButton(tile.Button, preferences);
        AppAppearance.ApplyAccent(connect, preferences);
        AppAppearance.ApplyAccent(seamlessButton, preferences);
        AppAppearance.ApplyAccent(returnFromPause, preferences);
        AppAppearance.ApplyTypography(interfaceRoot, preferences);
    }

    private void UpdateLandingSettingsButton()
    {
        if (appSettingsButton is null) return;
        if (landingBannerMaterial.Visibility == Visibility.Visible)
        {
            appSettingsButton.Margin = new Thickness(0, 12, 12, 0);
            appSettingsButton.Foreground = landingBannerHeading.Foreground;
        }
        else
        {
            appSettingsButton.Margin = new Thickness(0);
            appSettingsButton.ClearValue(Control.ForegroundProperty);
        }
    }

    private void RestoreAppBackdrop()
    {
        if (isSeamless)
        {
            interfaceRoot.Background = null;
            if (AppAppearance.HighContrast || !Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported())
                SystemBackdrop = null;
            else if (SystemBackdrop is not WindowMaterialBackdrop { Material: WindowMaterial.Mica })
                SystemBackdrop = new WindowMaterialBackdrop(this, WindowMaterial.Mica);
            return;
        }
        AppAppearance.ApplyBackdrop(this, interfaceRoot, appPreferences.Current);
    }

    private void ApplyFlyoutAppearance(FrameworkElement anchor)
    {
        if (anchor.XamlRoot is not { } root) return;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
        {
            if (popup.Child is not FlyoutPresenter and not MenuFlyoutPresenter || popup.Child is not Control presenter) continue;
            var settings = appPreferences.Current;
            var color = AppAppearance.Neutral(presenter.ActualTheme);
            var fill = AppAppearance.Surface(presenter, settings.MenuStyle, settings.AcrylicTint,
                AppAppearance.Mix(color, global::Windows.UI.Color.FromArgb(255, 83, 106, 136), .30), popup: true);
            if (fill is null) presenter.ClearValue(Control.BackgroundProperty);
            else presenter.Background = fill;
            AppAppearance.ApplyTypography(presenter, settings);
        }
    }

}
