using Sill.Windows.Video;

namespace Sill.Windows;

internal static class MediaTools
{
    private const string ConfiguredPathFile = "ffmpeg-path.txt";
    private const string MissingDiagnostic = "FFmpeg 7.1 or later with libx265 is required to stream video.";

    internal static (string? Executable, string Diagnostic) FindWorking(string? explicitPath, string stateDirectory)
    {
        string diagnostic = MissingDiagnostic;
        string? executable = Environment.ProcessPath;
        string appDirectory = executable is not null && !Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(executable)!
            : AppContext.BaseDirectory;
        foreach (var candidate in Candidates(explicitPath, appDirectory, stateDirectory,
            Environment.GetEnvironmentVariable("PATH")))
        {
            var result = FfmpegVideoSource.ProbeAsync(candidate).GetAwaiter().GetResult();
            if (result.Available)
                return (candidate, result.Diagnostic);
            diagnostic = result.Diagnostic;
        }
        return (null, diagnostic);
    }

    internal static IEnumerable<string> Candidates(string? explicitPath, string appDirectory, string stateDirectory, string? path)
    {
        if (explicitPath is not null)
        {
            yield return explicitPath;
            yield break;
        }

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var configured = ReadConfiguredPath(stateDirectory);
        var local = new[]
        {
            configured,
            Path.Combine(appDirectory, "ffmpeg", "bin", "ffmpeg.exe"),
            Path.Combine(stateDirectory, "tools", "ffmpeg-9.1", "ffmpeg.exe"),
            Path.Combine(stateDirectory, "tools", "ffmpeg", "bin", "ffmpeg.exe")
        };
        foreach (var candidate in local)
            if (candidate is not null && File.Exists(candidate) && candidates.Add(candidate))
                yield return candidate;

        foreach (string entry in (path ?? "").Split(Path.PathSeparator))
        {
            string directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory))
                continue;
            string candidate = Path.Combine(directory, "ffmpeg.exe");
            if (File.Exists(candidate) && candidates.Add(candidate))
                yield return candidate;
        }
    }

    internal static void Save(string stateDirectory, string executable)
    {
        if (!Path.IsPathFullyQualified(executable))
            throw new ArgumentException("Choose the full path to FFmpeg.", nameof(executable));
        Directory.CreateDirectory(stateDirectory);
        string temp = Path.Combine(stateDirectory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, executable);
            File.Move(temp, Path.Combine(stateDirectory, ConfiguredPathFile), overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static string? ReadConfiguredPath(string stateDirectory)
    {
        try
        {
            var file = new FileInfo(Path.Combine(stateDirectory, ConfiguredPathFile));
            if (!file.Exists || file.Length is 0 or > 131072)
                return null;
            string path = File.ReadAllText(file.FullName).TrimEnd('\r', '\n');
            return Path.IsPathFullyQualified(path) ? path : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }
}
