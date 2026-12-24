using System.Security.Cryptography;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

internal sealed record ViewerPreferences(int PictureSize = 0, int FrameRate = 0, int TextSize = 0,
    bool ReverseScroll = false, bool ControlHost = true, bool RequestHdr = true,
    int SeamlessHeader = 0, bool ShowStreamingIcon = false, int ScalingFilter = 0, bool UseAppIconsInWindowSwitcher = false,
    bool MuteAudio = false, ViewerMediaPreferences? Media = null, bool IncludeRecordingSound = true, string? RecordingFolder = null,
    bool CtrlSendsCommand = true, bool CtrlBackspaceDeletesWord = true)
{
    internal ViewerPreferences Validate() => this with
    {
        PictureSize = PictureSize is >= 0 and <= 2 ? PictureSize : 0,
        FrameRate = FrameRate is >= 0 and <= 3 ? FrameRate : 0,
        TextSize = TextSize is >= 0 and <= 5 ? TextSize : 0,
        SeamlessHeader = SeamlessHeader is >= 0 and <= 3 ? SeamlessHeader : 0,
        ScalingFilter = ScalingFilter is >= 0 and <= 6 ? ScalingFilter : 0,
        Media = Media?.Validated(),
        RecordingFolder = RecordingFolder is { Length: > 0 and <= 4096 } folder && Path.IsPathFullyQualified(folder) ? folder : null
    };

    internal static ViewerPreferences Load(string path)
    {
        if (!File.Exists(path)) return new();
        if (new FileInfo(path).Length > 16_384) throw new InvalidDataException("Viewer preferences exceed the size limit.");
        return (Wire.Decode<ViewerPreferences>(SecretFile.Read(path)) ??
            throw new InvalidDataException("Viewer preferences could not be read.")).Validate();
    }

    internal void Save(string path) => SecretFile.Write(path, Wire.Encode(Validate()));
}

internal sealed partial class ViewerWindow
{
    private void ConfigureViewerPreferences(string? stateDirectory)
    {
        ConfigurePenPreference();
        ConfigureHdrPreferences();
        frameRate.SelectedIndex = 0;
        scalingFilter.SelectedIndex = 0;
        SettingsControls.OnChoiceChanged(scalingFilter, ScalingFilterChanged);
        useAppIcons.Toggled += (_, _) => SetUseAppIconsInWindowSwitcher(useAppIcons.IsOn);
        useAppIcons.IsOn = new ViewerPreferences().UseAppIconsInWindowSwitcher;
        SettingsControls.OnChoiceChanged(seamlessHeaderStyle, ChangeSeamlessHeader);
        showStreamingIcon.Toggled += (_, _) => ApplySeamlessAppearance();
        ctrlCommand.Toggled += (_, _) => keyboard.Release(SendKey);
        ctrlWordDelete.Toggled += (_, _) => keyboard.Release(SendKey);
        if (stateDirectory == null) return;
        string path = Path.Combine(stateDirectory, "preferences.dpapi");
        try
        {
            var preferences = ViewerPreferences.Load(path);
            displayMode.SelectedIndex = preferences.PictureSize;
            frameRate.SelectedIndex = preferences.FrameRate;
            textScale.Value = preferences.TextSize;
            reverseScroll.IsOn = preferences.ReverseScroll;
            ctrlCommand.IsOn = preferences.CtrlSendsCommand;
            ctrlWordDelete.IsOn = preferences.CtrlBackspaceDeletesWord;
            controlHost.IsOn = preferences.ControlHost;
            requestHdr.IsOn = preferences.RequestHdr;
            seamlessHeaderStyle.SelectedIndex = preferences.SeamlessHeader;
            showStreamingIcon.IsOn = preferences.ShowStreamingIcon;
            scalingFilter.SelectedIndex = preferences.ScalingFilter;
            useAppIcons.IsOn = preferences.UseAppIconsInWindowSwitcher;
            muteAudio.IsOn = preferences.MuteAudio;
            mediaPreferences = preferences.Media ?? new();
            recordingSound.IsOn = preferences.IncludeRecordingSound;
            SetRecordingFolder(preferences.RecordingFolder);
            ScalingFilterChanged();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or CryptographicException or UnauthorizedAccessException)
        {
            status.Text = "Saved viewer preferences could not be read. Default settings are active.";
        }

        SettingsControls.OnChoiceChanged(displayMode, Save);
        SettingsControls.OnChoiceChanged(frameRate, Save);
        textScale.ValueChanged += (_, _) => Save();
        reverseScroll.Toggled += (_, _) => Save();
        ctrlCommand.Toggled += (_, _) => Save();
        ctrlWordDelete.Toggled += (_, _) => Save();
        controlHost.Toggled += (_, _) => Save();
        requestHdr.Toggled += (_, _) => Save();
        SettingsControls.OnChoiceChanged(seamlessHeaderStyle, Save);
        showStreamingIcon.Toggled += (_, _) => Save();
        SettingsControls.OnChoiceChanged(scalingFilter, Save);
        useAppIcons.Toggled += (_, _) => Save();
        muteAudio.Toggled += (_, _) => Save();
        mediaPreferencesChanged += Save;
        recordingSound.Toggled += (_, _) => Save();
        recordingPreferencesChanged += Save;

        void Save()
        {
            try
            {
                new ViewerPreferences(displayMode.SelectedIndex, frameRate.SelectedIndex, (int)textScale.Value,
                    reverseScroll.IsOn, controlHost.IsOn, requestHdr.IsOn, seamlessHeaderStyle.SelectedIndex,
                    showStreamingIcon.IsOn, scalingFilter.SelectedIndex, useAppIcons.IsOn, muteAudio.IsOn, mediaPreferences,
                    recordingSound.IsOn, recordingCustomFolder, ctrlCommand.IsOn, ctrlWordDelete.IsOn).Save(path);
            }
            catch (Exception error) when (error is IOException or CryptographicException or UnauthorizedAccessException)
            {
                status.Text = "Viewer preferences apply until this window closes. Check access to the settings folder.";
            }
        }
    }
}
