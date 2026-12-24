using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;
using static Sill.Display.DisplayContract;

namespace Sill.Windows.Host;

internal enum DisplayAction { Install, Start, Remove }

// This entry point is local to the Windows settings window. Receiving a viewer's
// virtual-display preference must never start setup or request elevation.
internal static class DisplaySetup
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45), MaxResponseContentBufferSize = PackageSize };

    internal static bool Installed()
    {
        try
        {
            using var user = WindowsIdentity.GetCurrent();
            string? command = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\" + ServiceName,
                "ImagePath", null) as string;
            return user.User != null && string.Equals(command, $"\"{ServicePath}\" --service {user.User.Value}",
                StringComparison.OrdinalIgnoreCase) && File.Exists(ServicePath);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        { return false; }
    }

    internal static async Task RunAsync(DisplayAction action, CancellationToken ct)
    {
        using var user = WindowsIdentity.GetCurrent();
        string sid = user.User?.Value ?? throw new IOException("Sign in to Windows to set up virtual displays.");
        var staging = Directory.CreateTempSubdirectory("sill-display-");
        try
        {
            if (action == DisplayAction.Install)
            {
                byte[] zip = await Http.GetByteArrayAsync(PackageUrl, ct).ConfigureAwait(false);
                Unpack(zip, staging.FullName);
            }
            string file = Path.Combine(staging.FullName, FileName);
            using var helper = typeof(DisplaySetup).Assembly.GetManifestResourceStream(FileName)
                ?? throw new IOException("The display setup tool is missing. Extract a new copy of Sill.");
            using var config = PinFile(file + ".config", new MemoryStream("<configuration/>"u8.ToArray()));
            using var pin = PinFile(file, helper);
            ct.ThrowIfCancellationRequested();
            // The elevated helper validates the pinned files again, then asks
            // Windows to verify and stage the signed catalog in the Driver Store.
            using var process = Process.Start(new ProcessStartInfo(file)
            {
                // Windows may need to show its driver publisher prompt during setup.
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Normal,
                WorkingDirectory = Environment.SystemDirectory,
                ArgumentList = { action switch { DisplayAction.Install => "--install", DisplayAction.Start => "--start",
                    DisplayAction.Remove => "--remove", _ => throw new ArgumentOutOfRangeException(nameof(action)) }, sid }
            }) ?? throw new IOException("Windows could not open display setup.");
            // Once started, let the local transaction finish even if the settings window closes.
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException(process.ExitCode switch
            {
                2 => "Windows needs administrator approval to change display support.",
                3 => "The driver files failed verification. Download them again.",
                4 => "Windows could not stage the signed display driver. Check your driver installation policy.",
                5 => "Display support is already installed or belongs to another Windows account.",
                6 => "Windows could not update the Sill display service.",
                7 => "Windows is still using the display driver. The service is stopped. Close other display tools and retry removal.",
                8 => "Windows needs a restart before it can finish removing the display. Retry removal after restarting.",
                _ => "Windows could not finish display setup."
            });
            if (Installed() != (action != DisplayAction.Remove)) throw new IOException("Windows did not confirm the display setup change.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        { throw new OperationCanceledException("Display setup was canceled.", error); }
        finally
        {
            try
            {
                foreach (var entry in DriverFiles) File.Delete(Path.Combine(staging.FullName, entry.Name));
                File.Delete(Path.Combine(staging.FullName, FileName));
                File.Delete(Path.Combine(staging.FullName, FileName + ".config"));
                staging.Delete(recursive: false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    // The shell needs a closed writer to start a program. Verify the reopened
    // file against the bundled bytes and keep both files read-only until exit.
    internal static FileStream PinFile(string file, Stream content)
    {
        content.Position = 0;
        var expected = SHA256.HashData(content);
        content.Position = 0;
        using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            content.CopyTo(output);
        var pin = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (pin.Length != content.Length || !SHA256.HashData(pin).AsSpan().SequenceEqual(expected))
                throw new InvalidDataException("The display setup files changed during preparation.");
            return pin;
        }
        catch { pin.Dispose(); throw; }
    }

    internal static void Unpack(byte[] zip, string directory)
    {
        if (zip.Length != PackageSize || !Matches(zip, PackageHash))
            throw new InvalidDataException("The display driver download failed verification.");
        using var archive = new ZipArchive(new MemoryStream(zip, writable: false));
        foreach (var item in DriverFiles)
        {
            var entry = archive.GetEntry(item.Name);
            if (entry?.Length != item.Size) throw new InvalidDataException("The display driver package is incomplete.");
            using var input = entry.Open();
            byte[] bytes = new byte[item.Size];
            input.ReadExactly(bytes);
            if (!Matches(bytes, item.Hash)) throw new InvalidDataException("The display driver files failed verification.");
            using var output = new FileStream(Path.Combine(directory, item.Name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            output.Write(bytes);
        }
    }
}
