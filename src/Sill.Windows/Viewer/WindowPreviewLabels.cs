using Sill.Windows.Networking;

namespace Sill.Windows.Viewer;

internal sealed record WindowPreviewLabels(string AppName, string WindowTitle)
{
    internal string SelectorText => $"{AppName}: {WindowTitle}";

    internal static WindowPreviewLabels From(RemoteWindow window) => new(
        PairingManager.CleanLabel(window.AppName, "App"),
        PairingManager.CleanLabel(window.Title, "Window"));
}
