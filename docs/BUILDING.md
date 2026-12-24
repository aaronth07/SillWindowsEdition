# Build and test Sill for Windows

Use Windows 11 x64, [PowerShell 7](https://github.com/PowerShell/PowerShell/releases), Git and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). `global.json` selects SDK 10.0.100 or a newer .NET 10 feature band. NuGet restores Windows App SDK 2.6.5 and the dependencies listed in the projects. The managed display service targets .NET Framework 4.8 and uses its reference assemblies from NuGet. A separate checkout of Sill for Mac is optional.

Run these commands from the repository root.

```powershell
dotnet build Sill.Windows.slnx -c Release
dotnet run --project tests/Sill.Display.Tests -c Release --no-build
dotnet run --project tests/Sill.Windows.Tests -c Release --no-build
dotnet run --project tests/Sill.Windows.UiTests -c Release --no-build -- --render-ui artifacts\ui-review
pwsh ./scripts/package.ps1
```

The packaging script writes a ZIP and its SHA-256 checksum to `artifacts`. The ZIP contains the self-contained Windows app, portable guide, optional Mac integrations, licenses and FDK AAC source. The build uses the included x64 codec DLL. See [build-audio-codec.ps1](../scripts/build-audio-codec.ps1) to rebuild it. The executable and `fdk-aac.dll` must stay together. The display service is embedded in the app. Optional display setup downloads and verifies the signed VirtualDrivers package and requires Windows elevation. Existing compatible SudoVDA installations can be used as a fallback.

The included x64 display callback is built from [callback.c](../src/Sill.Display/native/callback.c). It gives Windows a native module for the device creation callback. Only the optional display service loads it. To reproduce it with [Zig 0.14.1](https://ziglang.org/download/), run the following commands. A normal build uses the included DLL.

```powershell
pwsh ./scripts/build-display-callback.ps1 -OutputDirectory ./artifacts/callback
Get-FileHash ./artifacts/callback/Sill.Display.Native.dll, ./src/Sill.Display/native/win-x64/Sill.Display.Native.dll
```

## Media and session tests

Supply a [compatible FFmpeg release](../USER-GUIDE.md#installation) for video tests. These examples use `ffmpeg\bin\ffmpeg.exe` under the repository root. Set `$ffmpeg` to another installed copy if needed. To exercise the first-run download separately, run the test project with `--download-ffmpeg`.

```powershell
$ffmpeg = (Resolve-Path .\ffmpeg\bin\ffmpeg.exe).Path
$tests = 'tests/Sill.Windows.Tests'
$ui = 'tests/Sill.Windows.UiTests'
dotnet run --project $tests -c Release --no-build -- --ffmpeg $ffmpeg
dotnet run --project $tests -c Release --no-build -- --ffmpeg $ffmpeg --hdr-loopback
dotnet run --project $tests -c Release --no-build -- --ffmpeg $ffmpeg --video-formats
dotnet run --project $tests -c Release --no-build -- --ffmpeg $ffmpeg --viewer-latency
dotnet run --project $ui -c Release --no-build -- --resize-loopback-harness artifacts\resize-review --ffmpeg $ffmpeg
dotnet run --project $ui -c Release --no-build -- --render-ui artifacts\ui-review --ffmpeg $ffmpeg
```

The default suite covers protocol limits, pairing and revocation, settings, media negotiation, synthetic input, audio and simulated virtual displays. The FFmpeg run adds encrypted loopback playback, source changes and decoder recovery. The viewer latency run measures control delivery during decoding, including a delayed callback. It does not measure physical input-to-display latency.

For individual tests, use these options after `dotnet run --project $tests -c Release --no-build --`.

| Coverage | Options |
| --- | --- |
| Pairing and extensions | `--open-host-fixtures`, `--viewer-pairing-fixtures`, `--mac-compatibility-fixtures` |
| Files | `--file-sender-fixtures`, `--file-receiver-fixtures`, `--file-host-fixtures`, `--ffmpeg $ffmpeg --file-viewer-fixtures` |
| Clipboard, audio, pen | `--clipboard-privacy`, `--clipboard-images`, `--audio-fixtures`, `--pen-fixtures` |
| Window placement and resize | `--resize-fixtures`, `--shared-window-placement-fixtures`, `--ffmpeg $ffmpeg --window-capture-bounds-fixtures` |
| Recording | `--recording-fixtures`, then `--ffmpeg $ffmpeg` with one of `--recording-formats`, `--recording-loopback`, `--recording-transitions` or `--recording-performance` |
| Decoder performance | `--ffmpeg $ffmpeg --video-performance` |

For independent packet timestamps and track durations, add `--ffprobe PATH` immediately before the final recording option. The window tests can briefly show their own generated windows.

## Visual review

Use these options with the UI test project. Each output directory is relative to the current working directory.

| Option | Scope |
| --- | --- |
| `--product-review artifacts\product` | Sample document, app list, client and viewer settings, seamless window styles, interrupted stream and recovery |
| `--focused-review artifacts\focused` | Briefly activates the generated viewer. Captures only that viewer. Some system effects appear transparent in window capture. |
| `--native-frame-harness` | Cloaked WinUI viewer, native resize borders, virtual display requests, title strip changes, app switching and size restoration |
| `--hdr-display-harness` and `--presentation-retry-fixtures` | Simulated display transitions and recovery from a busy presenter |
| `--presentation-performance --ffmpeg $ffmpeg` | Generated 4K60 playback in a nonactivating viewer |
| `--hdr-native-viewer --ffmpeg $ffmpeg` | Generated windows on an active HDR output, Windows Graphics Capture, encrypted streaming and scRGB readback with automatic and software codecs |
| `--resize-native-visual-review artifacts\resize-native --ffmpeg $ffmpeg` | Native viewer controls during a simulated host resize |

Compositor readback verifies pixel values before physical display output. It cannot verify panel luminance. Keep personal window titles, addresses, pairing codes and local paths out of published images.

## Upstream compatibility

```powershell
pwsh ./scripts/check-upstream.ps1 -SkipSwiftParse
pwsh ./scripts/check-macos-files.ps1 -SkipSwiftParse
```

The scripts fetch [pinned public revisions](../integrations/macos/upstream-pins.json) into temporary storage. Use `-UpstreamPath` with a local Git checkout containing those commits to avoid a fetch. Omit `-SkipSwiftParse` to use an installed Swift compiler. The [Mac handoff](../integrations/macos/HANDOFF.md) covers Apple builds and device checks.

## Optional laboratory checks

The core suite needs no physical virtual monitor or remote peer. The following options affect real devices or the local network. Use a dedicated test environment.

- `--ffmpeg $ffmpeg --native` enumerates monitors and captures desktop content. `--discovery` advertises and resolves a test service on the local network.
- With Sill closed, `--display-session adjacent` checks one temporary display, a generated window, changing capture pixels, fixed resolution and cleanup. `--display-session separate` requires Windows to preserve a physical gap and fails if it closes the gap. Both use the managed service if installed, otherwise SudoVDA. Windows may animate or move windows during a topology change.
- `--display-setup install` and `--display-setup remove` exercise the same elevated setup as Host settings. Installation changes the driver store and registers the Sill service. Use a dedicated test PC and remove the test installation afterward. `--display-readback` only queries the active configuration.
- `--virtual-display-fixture` exercises SudoVDA mode changes and can attach the display more than once.
- `Sill.Windows.exe --synthetic` starts a loopback-only host with a generated picture and temporary pairing. It disables desktop input and clipboard access.

## Clean checkout

Restore and build from an isolated checkout with the tools listed above and no sibling projects. The optional display driver is downloaded only when virtual display setup is requested. FFmpeg is required for the media checks above. Document any device or external tool checks that could not run.

## Release checks

Build from a clean checkout, run the applicable suites and document each skipped device check. Inspect the extracted ZIP, licenses, version, startup probes and bundled guide. Check the screenshots and Git metadata for private content. Compare the published archive with the local SHA-256 checksum.
