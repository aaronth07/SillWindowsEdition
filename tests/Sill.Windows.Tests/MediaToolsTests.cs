using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class MediaToolsTests
{
    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("sill-encoder-test-");
        try
        {
            string app = Path.Combine(root.FullName, "application");
            string state = Path.Combine(root.FullName, "state");
            string path = Path.Combine(root.FullName, "path");
            string extra = Path.Combine(root.FullName, "selected", "ffmpeg.exe");
            string packaged = Path.Combine(app, "ffmpeg", "bin", "ffmpeg.exe");
            string installed = Path.Combine(state, "tools", "ffmpeg", "bin", "ffmpeg.exe");
            string pathCandidate = Path.Combine(path, "ffmpeg.exe");
            var explicitPath = Path.Combine(root.FullName, "override", "ffmpeg.exe");
            foreach (var candidate in new[] { extra, packaged, installed, pathCandidate })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(candidate)!);
                File.WriteAllBytes(candidate, []);
            }

            Check(MediaTools.Candidates(explicitPath, app, state, path).SequenceEqual(new[] { explicitPath }),
                "explicit path does not silently fall back");
            Check(MediaTools.Candidates(null, app, state, $"relative;{path};\"{path}\"").SequenceEqual(new[] { packaged, installed, pathCandidate }),
                "FFmpeg is located next to the program, in settings, then on absolute PATH entries");
            MediaTools.Save(state, extra);
            Check(MediaTools.Candidates(null, app, state, path).First() == extra, "a verified choice takes priority");
            File.Delete(extra);
            Check(MediaTools.Candidates(null, app, state, path).First() == packaged, "a stale choice falls back");
            Check(!MediaTools.Candidates(null, root.FullName, root.FullName, "untrusted-relative-folder").Any(),
                "missing FFmpeg can trigger visible setup");
        }
        finally { root.Delete(recursive: true); }
    }

    internal static async Task RunAcquisitionAsync(bool live)
    {
        var root = Directory.CreateTempSubdirectory("sill-dependency-test-");
        try
        {
            Check(!WindowsDesktopRuntime.HasLibraries(root.FullName), "missing Windows C++ libraries are detected");
            using var client = new HttpClient(new CorruptDownload());
            try
            {
                await MediaDownload.InstallAsync(root.FullName, client, new Uri("https://example.invalid/ffmpeg.zip"), default);
                throw new InvalidOperationException("An invalid dependency download was accepted.");
            }
            catch (InvalidDataException) { }
            Check(!Directory.EnumerateFiles(root.FullName, "*", SearchOption.AllDirectories).Any(),
                "a rejected download leaves no dependency or temporary file");
            if (!live) return;
            string executable = await MediaDownload.InstallAsync(root.FullName, default);
            Check(File.Exists(executable) && MediaTools.FindWorking(null, root.FullName).Executable == executable,
                "fresh settings download a verified encoder and discover it on next launch");
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class CorruptDownload : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
    }
}
