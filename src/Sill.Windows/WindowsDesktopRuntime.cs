using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Sill.Windows;

internal static class WindowsDesktopRuntime
{
    private static readonly Version MinimumVersion = new(14, 51, 36247, 0);
    private const string InstallerHash = "9C02C9ED120F671B900E6B9471D890E3B2414117A7E53F4AE2E855466FA2B7C9";
    private static readonly Uri InstallerUri = new("https://download.visualstudio.microsoft.com/download/pr/78d061c5-9ef3-42ab-98ed-3309d1095dc4/" +
        InstallerHash + "/VC_redist.x64.exe");
    private const int InstallerLength = 18_863_624;

    internal static bool HasLibraries(string directory) =>
        new[] { "msvcp140.dll", "msvcp140_1.dll", "msvcp140_2.dll", "msvcp140_atomic_wait.dll",
            "vcruntime140.dll", "vcruntime140_1.dll" }.All(name =>
        {
            string path = Path.Combine(directory, name);
            if (!File.Exists(path)) return false;
            var version = FileVersionInfo.GetVersionInfo(path);
            return new Version(version.FileMajorPart, version.FileMinorPart, version.FileBuildPart, version.FilePrivatePart) >= MinimumVersion;
        });

    internal static void EnsureInstalled()
    {
        if (HasLibraries(Environment.SystemDirectory)) return;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var temporary = Directory.CreateTempSubdirectory("sill-runtime-");
            try
            {
                string installer = Path.Combine(temporary.FullName, "VC_redist.x64.exe");
                DownloadAsync(installer, deadline.Token).GetAwaiter().GetResult();
                if (HasLibraries(Environment.SystemDirectory)) return;
                using var setup = Process.Start(new ProcessStartInfo(installer, "/install /passive /norestart")
                {
                    UseShellExecute = true,
                    WorkingDirectory = temporary.FullName
                }) ?? throw new IOException("Windows could not start the Microsoft runtime installer.");
                setup.WaitForExit();
                if (HasLibraries(Environment.SystemDirectory)) return;
                if (setup.ExitCode is 3010 or 1641)
                    throw new ArgumentException("Restart Windows to finish Microsoft runtime setup, then reopen Sill.");
                throw new ArgumentException($"Microsoft runtime setup returned code {setup.ExitCode}. Reopen Sill to retry.");
            }
            finally { temporary.Delete(recursive: true); }
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new ArgumentException("Microsoft runtime setup was canceled. Reopen Sill and approve the Windows installer to continue.", error);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or OperationCanceledException or CryptographicException or UnauthorizedAccessException)
        {
            throw new ArgumentException("Sill could not download or verify the Microsoft runtime. Check your connection and reopen Sill.", error);
        }
    }

    private static async Task DownloadAsync(string target, CancellationToken ct)
    {
        using var client = new HttpClient();
        using var response = await client.GetAsync(InstallerUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var file = File.Create(target);
        byte[] bytes = new byte[128 * 1024];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int total = 0;
        for (int read; (read = await source.ReadAsync(bytes, ct).ConfigureAwait(false)) != 0;)
        {
            total += read;
            if (total > InstallerLength) throw new InvalidDataException("The Microsoft runtime download exceeds the expected size.");
            hash.AppendData(bytes, 0, read);
            await file.WriteAsync(bytes.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        if (total != InstallerLength || !hash.GetHashAndReset().AsSpan().SequenceEqual(Convert.FromHexString(InstallerHash)))
            throw new InvalidDataException("The Microsoft runtime download did not match the expected checksum.");
    }

    // Delay loading the WinUI runtime until the C++ runtime is available.
    internal static void InitializeWindowsAppSdk()
    {
        Environment.SetEnvironmentVariable("MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY", AppContext.BaseDirectory);
        Environment.SetEnvironmentVariable("MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY_PID",
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        Marshal.ThrowExceptionForHR(WindowsAppRuntime_EnsureIsLoaded());
    }

    [DllImport("Microsoft.WindowsAppRuntime.dll", ExactSpelling = true)]
    private static extern int WindowsAppRuntime_EnsureIsLoaded();
}
