namespace Sill.Windows.Viewer;

internal readonly record struct HdrDisplayInfo(bool Enabled, float PeakNits)
{
    internal static float ValidPeak(float value) => float.IsFinite(value) && value is >= 80 and <= 10000 ? value : 1000;
}
