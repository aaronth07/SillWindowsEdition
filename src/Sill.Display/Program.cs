using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Linq;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using static Sill.Display.DisplayContract;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Sill.Display;

// The service never installs software. Only the local setup UI can request
// elevation for this separate executable. No viewer supplies a file or an ID.
internal static class Program
{
    private const string Receipt = SetupReceipt.Package;
    private const string CallbackFile = "Sill.Display.Native.dll";
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetDefaultDllDirectories(uint flags);

    private static int Main(string[] args)
    {
        try
        {
            // Setup runs elevated before the service has a protected installation
            // directory. All native dependencies are part of Windows.
            if (!SetDefaultDllDirectories(0x800)) return 1; // LOAD_LIBRARY_SEARCH_SYSTEM32
            if (args.Length != 2 || !Environment.Is64BitProcess) return 1;
            var owner = new SecurityIdentifier(args[1]);
            if (owner.Value != args[1] || !owner.IsAccountSid()) return 1;
            using var user = WindowsIdentity.GetCurrent();
            if (args[0] == "--service")
            {
                if (Environment.UserInteractive || !user.IsSystem) return 2;
                if (SoftwareMonitor.NativeCallback == IntPtr.Zero) return 3;
                ServiceBase.Run(new DisplayService(owner));
                return 0;
            }
            if (!Environment.UserInteractive || !new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                return 2;
            using var setup = new Mutex(false, @"Global\SillDisplay.Setup");
            try { if (!setup.WaitOne(0)) return 6; }
            catch (AbandonedMutexException) { } // The previous installer exited during setup.
            try
            {
                return args[0] switch
                {
                    "--install" => Install(owner),
                    "--remove" => Remove(owner),
                    "--start" => Start(owner),
                    _ => 1
                };
            }
            finally { setup.ReleaseMutex(); }
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or
            System.Security.SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception or
            System.ServiceProcess.TimeoutException) { return 1; }
    }

    private static string Image(SecurityIdentifier owner) => $"\"{ServicePath}\" --service {owner.Value}";
    private static string? RegisteredImage() => Registry.GetValue(
        @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\" + ServiceName, "ImagePath", null) as string;

    private static int Start(SecurityIdentifier owner)
    {
        if (!string.Equals(RegisteredImage(), Image(owner), StringComparison.OrdinalIgnoreCase)) return 5;
        using var controller = new ServiceController(ServiceName);
        if (controller.Status == ServiceControllerStatus.Stopped) controller.Start();
        controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
        return 0;
    }

    private static void Stop()
    {
        using var controller = new ServiceController(ServiceName);
        var timeout = TimeSpan.FromSeconds(15);
        if (controller.Status == ServiceControllerStatus.StartPending)
            controller.WaitForStatus(ServiceControllerStatus.Running, timeout);
        if (controller.Status == ServiceControllerStatus.Stopped) return;
        if (controller.Status != ServiceControllerStatus.StopPending) controller.Stop();
        controller.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
    }

    private static int Install(SecurityIdentifier owner)
    {
        if (RegisteredImage() != null) return 5;
        // No executable, DLL or config from a writable download directory may
        // accompany the service. Build a new protected directory, then publish it.
        string staging = DirectoryPath + "." + Guid.NewGuid().ToString("N");
        string? created = null;
        bool committed = false;
        IntPtr manager = IntPtr.Zero, service = IntPtr.Zero;
        try
        {
            Directory.CreateDirectory(staging, SetupReceipt.Access());
            created = staging;
            var self = typeof(Program).Assembly.Location;
            var source = Path.GetDirectoryName(self)!;
            foreach (var file in DriverFiles)
            {
                var path = Path.Combine(source, file.Name);
                if (new FileInfo(path).Length != file.Size) return 3;
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length != file.Size || !Matches(bytes, file.Hash)) return 3;
                File.WriteAllBytes(Path.Combine(staging, file.Name), bytes);
            }
            File.Copy(self, Path.Combine(staging, FileName));
            using (var callback = typeof(Program).Assembly.GetManifestResourceStream(CallbackFile))
            {
                if (callback == null) return 3;
                using var output = new FileStream(Path.Combine(staging, CallbackFile), FileMode.CreateNew, FileAccess.Write);
                callback.CopyTo(output);
            }
            File.WriteAllText(Path.Combine(staging, SetupReceipt.Owner), owner.Value);
            if (Directory.Exists(DirectoryPath))
            {
                var files = DriverFiles.Select(file => file.Name).Concat(new[] { FileName, CallbackFile });
                if (!SetupReceipt.Interrupted(DirectoryPath, owner.Value, files) || RegisteredImage() != null) return 5;
                if (!RemovePackage(DirectoryPath)) return 7;
                CleanFiles(DirectoryPath);
            }
            Directory.Move(staging, DirectoryPath);
            created = DirectoryPath;
            manager = OpenSCManagerW(null, null, 3); // CONNECT | CREATE_SERVICE
            if (manager == IntPtr.Zero) return 6;
            // Stage this package only. Do not force an upgrade, create a root
            // monitor, change trust stores, or claim an existing installation.
            var name = new StringBuilder(1024);
            bool added = SetupCopyOEMInfW(Path.Combine(DirectoryPath, Inf), null, 1, 8, name, name.Capacity, out _, IntPtr.Zero);
            if (!added && Marshal.GetLastWin32Error() != 80) return 4; // ERROR_FILE_EXISTS
            var publishedName = Path.GetFileName(name.ToString());
            if (!IsOurPackage(publishedName)) return 4;
            if (added)
            {
                string receipt = Path.Combine(DirectoryPath, Receipt);
                File.WriteAllText(receipt + ".writing", publishedName);
                File.Move(receipt + ".writing", receipt);
            }
            service = CreateServiceW(manager, ServiceName, ServiceTitle, 0x10014, 0x10, 2, 1,
                Image(owner), null, IntPtr.Zero, null, null, null);
            if (service == IntPtr.Zero) return 6;
            if (!StartServiceW(service, 0, IntPtr.Zero)) return 6;
            using var controller = new ServiceController(ServiceName);
            controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(12));
            committed = true;
            return 0;
        }
        finally
        {
            bool canClean = service == IntPtr.Zero;
            try
            {
                if (service != IntPtr.Zero && !committed)
                {
                    Stop();
                    canClean = DeleteService(service);
                }
            }
            finally
            {
                if (service != IntPtr.Zero) CloseServiceHandle(service);
                if (manager != IntPtr.Zero) CloseServiceHandle(manager);
                if (created != null)
                {
                    foreach (var file in DriverFiles) File.Delete(Path.Combine(created, file.Name));
                    if (!committed && canClean && RemovePackage(created)) CleanFiles(created);
                }
            }
        }
    }

    private static int Remove(SecurityIdentifier owner)
    {
        if (!string.Equals(RegisteredImage(), Image(owner), StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(DirectoryPath) || (File.GetAttributes(DirectoryPath) & FileAttributes.ReparsePoint) != 0)
            return 5;
        var manager = OpenSCManagerW(null, null, 1);
        if (manager == IntPtr.Zero) return 6;
        try
        {
            var service = OpenServiceW(manager, ServiceName, 0x10000);
            if (service == IntPtr.Zero) return 6;
            try
            {
                Stop();
                if (!DeviceRemoval.Uninstall(out bool reboot)) return reboot ? 8 : 7;
                if (!RemovePackage(DirectoryPath)) return 7;
                if (!DeleteService(service)) return 6;
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
        CleanFiles(DirectoryPath);
        return 0;
    }

    internal static bool IsOurPackage(string name)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"\Aoem[0-9]+\.inf\z",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            return false;
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", name);
        return File.Exists(path) && Matches(File.ReadAllBytes(path), InfHash);
    }

    private static bool RemovePackage(string directory)
    {
        string receipt = Path.Combine(directory, Receipt);
        if (File.Exists(receipt))
        {
            string name = File.ReadAllText(receipt);
            if (IsOurPackage(name) && !SetupUninstallOEMInfW(name, 0, IntPtr.Zero)) return false;
            File.Delete(receipt);
        }
        return true;
    }

    private static void CleanFiles(string directory)
    {
        for (int i = 0; ; i++)
        {
            try
            {
                File.Delete(Path.Combine(directory, FileName));
                File.Delete(Path.Combine(directory, CallbackFile));
                foreach (var file in DriverFiles) File.Delete(Path.Combine(directory, file.Name));
                File.Delete(Path.Combine(directory, Receipt + ".writing"));
                File.Delete(Path.Combine(directory, SetupReceipt.Owner));
                Directory.Delete(directory, recursive: false);
                return;
            }
            catch (Exception e) when (i < 20 && e is IOException or UnauthorizedAccessException)
            { Thread.Sleep(100); }
        }
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool SetupCopyOEMInfW(string source, string? media, uint mediaType, uint flags,
        StringBuilder destination, int size, out int required, IntPtr component);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetupUninstallOEMInfW(string name, uint flags, IntPtr reserved);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CreateServiceW(IntPtr manager, string name, string title, uint access, uint type,
        uint startup, uint onError, string image, string? group, IntPtr tag, string? dependencies, string? user, string? password);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern bool StartServiceW(IntPtr handle, int count, IntPtr args);
    [DllImport("advapi32.dll")] private static extern bool DeleteService(IntPtr handle);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(IntPtr handle);
}
