using System.Runtime.InteropServices;

namespace Sill.Windows.Files;

internal static class FileDestination
{
    internal static string Downloads()
    {
        var folder = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        nint value = 0;
        try
        {
            int result = SHGetKnownFolderPath(ref folder, 0x4000, 0, out value);
            if (result >= 0 && Marshal.PtrToStringUni(value) is { Length: > 0 } downloads)
                return Path.Combine(downloads, "Sill");
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Sill");
        }
        finally { Marshal.FreeCoTaskMem(value); }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, nint token, out nint path);
}
