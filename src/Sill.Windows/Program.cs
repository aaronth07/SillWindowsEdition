using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Sill.Windows.Networking;
using Sill.Windows.Video;

namespace Sill.Windows;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--internal-menu-worker"])
            return Desktop.AccessibleMenuWorker.Run();
        if (args.Length > 0 && args[0] == "--internal-capture-worker")
            return GdiCaptureWorker.RunAsync(args[1..]).GetAwaiter().GetResult();
        if (args is ["--probe-viewer"])
        {
            try
            {
                WindowsDesktopRuntime.InitializeWindowsAppSdk();
                return RunApplication(HostOptions.Parse(["--viewer"]), null, "", new(), probeViewer: true);
            }
            catch (Exception error) when (IsStartupError(error)) { Console.Error.WriteLine(error); return 1; }
        }
        if (args is ["--probe-runtime"])
        {
            try
            {
                if (!WindowsDesktopRuntime.HasLibraries(Environment.SystemDirectory))
                {
                    Console.Error.WriteLine("The required Microsoft Visual C++ runtime is missing or outdated.");
                    return 1;
                }
                WindowsDesktopRuntime.InitializeWindowsAppSdk();
                Console.WriteLine("The Microsoft Visual C++ runtime and bundled Windows App SDK are available.");
                return 0;
            }
            catch (Exception exception) when (IsStartupError(exception))
            {
                Console.Error.WriteLine("The bundled Windows App SDK failed to load.");
                return 1;
            }
        }
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine("Sill for Windows\n\nUsage: Sill.Windows [--ffmpeg PATH] [--port PORT] [--name NAME]\n" +
                "                    [--state-dir PATH] [--no-discovery] [--synthetic] [--probe]\n" +
                "                    [--viewer | --pair-device | --host-settings | --startup]\n\n" +
                "Sill opens the viewer and keeps sharing from the notification area. Use its icon for host settings, pairing, or Quit.\n" +
                "--viewer opens only the viewer. --synthetic opens a generated-picture host on this computer only.\n" +
                "--pair-device opens device pairing. --host-settings opens sharing settings.\n" +
                "--startup starts Sill in the notification area.\n" +
                "--probe-runtime checks the Windows runtimes without installing anything.\n" +
                "--probe-viewer checks viewer construction without showing a window.");
            return 0;
        }

        bool probeOnly = args.Contains("--probe", StringComparer.Ordinal);
        try
        {
            var options = HostOptions.Parse(args);
            using var instance = !options.Probe && !options.Synthetic ? AppInstance.TryAcquire(options.StateDirectory) : null;
            if (!options.Probe && !options.Synthetic && instance is null)
            {
                var response = AppInstance.RequestActivationDetailsAsync(options.StateDirectory,
                    options.LaunchKind, allowForeground: options.LaunchKind != AppLaunchKind.Startup).GetAwaiter().GetResult();
                if (response.Result == AppActivationResult.Activated || options.LaunchKind == AppLaunchKind.Startup) return 0;
                string detail = response.Result == AppActivationResult.DifferentVersion
                    ? AppInstance.DescribeVersionConflict(response.ActiveVersion)
                    : "The open Sill instance could not be reached. Quit it from its notification icon, then reopen Sill.";
                if (!WindowsDesktopRuntime.HasLibraries(Environment.SystemDirectory)) throw new ArgumentException(detail);
                WindowsDesktopRuntime.InitializeWindowsAppSdk();
                return RunApplication(options, null, "", new(), detail);
            }
            var activation = new AppActivationRouter();
            instance?.Start(activation.Dispatch);
            var (ffmpeg, diagnostic) = MediaTools.FindWorking(options.Ffmpeg, options.StateDirectory);
            if (options.Probe)
            {
                Console.WriteLine(diagnostic);
                return ffmpeg is null ? 1 : 0;
            }

            WindowsDesktopRuntime.EnsureInstalled();
            WindowsDesktopRuntime.InitializeWindowsAppSdk();
            return RunApplication(options, ffmpeg, diagnostic, activation);
        }
        catch (Exception exception) when (IsStartupError(exception))
        {
            string message = DescribeStartupError(exception);
            if (!probeOnly)
                ShowStartupError(message);
            else
                Console.Error.WriteLine(message);
            return 1;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int RunApplication(HostOptions options, string? ffmpeg, string diagnostic, AppActivationRouter activation, string? launchError = null, bool probeViewer = false)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        SillApplication? application = null;
        try
        {
            Application.Start(_ =>
            {
                var dispatcher = DispatcherQueue.GetForCurrentThread();
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(dispatcher));
                application = new SillApplication(options, ffmpeg, diagnostic, launchError, probeViewer);
                var currentApplication = application;
                activation.Attach(kind => dispatcher.TryEnqueue(() => currentApplication.ActivateExisting(kind)));
            });
            return application?.ExitCode ?? 1;
        }
        finally
        {
            application?.Dispose();
        }
    }

    internal static bool IsStartupError(Exception exception) => exception is ArgumentException or IOException or Win32Exception or
        UnauthorizedAccessException or CryptographicException or COMException or System.Net.Sockets.SocketException or
        FormatException or System.Text.Json.JsonException or DllNotFoundException or EntryPointNotFoundException;

    internal static string DescribeStartupError(Exception exception) => exception switch
    {
        ArgumentException => exception.Message,
        IOException when (exception.HResult & 0xffff) is 32 or 33 => "Another Sill version is using these settings. Quit it from its notification icon or close the older version, then reopen this build.",
        IOException when exception.Message.StartsWith("The open Sill instance", StringComparison.Ordinal) => exception.Message,
        COMException error => $"Windows could not open the Sill window (0x{error.HResult:X8}).",
        _ => "Sill could not start. Check whether it is already open and whether Windows allows access to its settings."
    };

    internal static void ShowStartupError(string message)
    {
        Console.Error.WriteLine(message);
        MessageBox(0, message, "Sill for Windows", 0x10);
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint owner, string message, string title, uint style);

    internal static FileStream OpenStateLease(string directory)
    {
        Directory.CreateDirectory(directory);
        return new(Path.Combine(directory, "host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
}

internal sealed record HostOptions(string? Ffmpeg, int Port, string Name, string StateDirectory,
    bool Synthetic, bool NoDiscovery, bool Probe, bool Viewer, AppLaunchKind LaunchKind = AppLaunchKind.Normal)
{
    internal static HostOptions Parse(string[] arguments)
    {
        string? ffmpeg = null;
        int port = 7455;
        string name = "Sill for Windows";
        string state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sill.Windows");
        bool synthetic = false, noDiscovery = false, probe = false, viewer = false;
        AppLaunchKind launchKind = AppLaunchKind.Normal;
        void SetLaunchKind(AppLaunchKind kind)
        {
            if (launchKind != AppLaunchKind.Normal && launchKind != kind)
                throw new ArgumentException("Choose only one launch mode: --viewer, --pair-device, --host-settings, or --startup.");
            launchKind = kind;
        }
        for (int i = 0; i < arguments.Length; i++)
        {
            string nameOfOption = arguments[i];
            string Value()
            {
                if (++i >= arguments.Length || string.IsNullOrWhiteSpace(arguments[i]))
                    throw new ArgumentException($"{nameOfOption} requires a value.");
                return arguments[i];
            }
            switch (nameOfOption)
            {
                case "--ffmpeg": ffmpeg = Path.GetFullPath(Value()); break;
                case "--port":
                    if (!int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 0 or > 65535)
                        throw new ArgumentException("Use a port from 1 to 65535, or 0 to choose a free port.");
                    break;
                case "--name": name = PairingManager.CleanLabel(Value(), "Sill for Windows"); break;
                case "--state-dir": state = Path.GetFullPath(Value()); break;
                case "--synthetic": synthetic = true; break;
                case "--no-discovery": noDiscovery = true; break;
                case "--probe": probe = true; break;
                case "--viewer": viewer = true; SetLaunchKind(AppLaunchKind.Viewer); break;
                case "--pair-device": SetLaunchKind(AppLaunchKind.PairDevice); break;
                case "--host-settings": SetLaunchKind(AppLaunchKind.HostSettings); break;
                case "--startup": SetLaunchKind(AppLaunchKind.Startup); break;
                default: throw new ArgumentException("Unknown option. Run with --help for usage.");
            }
        }
        if (launchKind != AppLaunchKind.Normal && synthetic)
            throw new ArgumentException("Choose a launch action or the synthetic host mode.");
        return new(ffmpeg, port, name, state, synthetic, noDiscovery, probe, viewer, launchKind);
    }

}
