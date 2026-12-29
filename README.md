# Sill for Windows

Use a Mac app alongside your Windows apps. Snap it to the edge of the screen, resize it, and switch between Mac windows without leaving the session. You can also share a Windows app or desktop with Sill on an iPhone, iPad or another PC.

**[Download Sill for Windows 1.1.0](https://github.com/aaronth07/SillWindowsEdition/releases/download/v1.1.0/Sill-Windows-1.1.0-win-x64.zip)** · Windows 11 x64 · [Release notes and checksum](https://github.com/aaronth07/SillWindowsEdition/releases/tag/v1.1.0)

![Sill for Windows showing a sample San Francisco forecast in Weather beneath three window previews](docs/screenshots/viewer.png)

The Windows viewer shows a simulated Weather window. [Home](docs/screenshots/computers.png) · [Viewer](docs/screenshots/viewer.png) · [Seamless app](docs/screenshots/seamless.png)

_Disclaimer: this project is not affiliated with the official Sill repo in any way._

_Disclaimer 2: Yes, this was built using AI, however, a lot of time and effort has been spent testing, fixing, and polishing to avoid the standard AI "slop" feel, just like official Sill._

Version 1.1 adds a temporary Windows display for remote apps, shortcuts for paired computers and separate Mac keyboard controls. [What changed](docs/releases/1.1.0.md)

## Get started

Extract the entire ZIP, then open **Sill.Windows.exe**. The portable build is unsigned. It includes .NET and the Windows App SDK. If needed, Sill downloads and verifies FFmpeg and the Microsoft Visual C++ runtime on first launch. [Offline setup and troubleshooting](USER-GUIDE.md#installation)

### Open a Mac app

1. Connect both computers to the same network. On the Mac, open the [Sill](https://github.com/Saffsanity/sill) menu and choose **Pair iPhone or iPad**.
2. On the PC, select the Mac under **Your computers**, enter the code and choose **Connect**. If the Mac is missing, choose **Connect manually**.
3. Select a window or choose **Open an app**. Select **Seamless app** on the bottom bar. To resize the Mac window from Windows, enable **Displays > Stream from a virtual display** on the Mac.

Move the pointer to the upper left for the [seamless menu](docs/screenshots/seamless-menu.png). Drag a clear part of the title bar or hold and drag the three dots to move the viewer. Press **Ctrl+F6** to return to the regular viewer.

### Share this PC

On the [home screen](docs/screenshots/computers.png), choose **Share this PC > Pair a device**. In Sill on your iPhone or iPad, tap **Add a Mac** and scan the QR code. To pair manually, select **Enter Code Instead** and enter the address and 12-digit code.

Closing the viewer leaves the host running by default. To pause sharing, open **Host settings > Sharing**. To stop Sill, choose **Quit Sill** in the tray menu. Keep pairing enabled to limit access to devices you trust.

## Settings

| To change | Open |
| --- | --- |
| Quality, resolution, frame rate or HDR requests | [Client settings](docs/screenshots/client-settings.png), the gear in the viewer |
| Picture size, input, sound or recording | **Viewer settings**, the sliders at the bottom right |
| Access, sharing, streaming limits or displays on this PC | **Host settings** on Home or in the tray |
| Startup, appearance, local decoding or audio output | **App settings**, the gear on Home |

## Compatibility

Standard viewing, clipboard sharing and file transfers use the upstream Sill protocol. A compatible Mac build can add HDR, Finder drops and title bar hit testing. AV1 and Windows virtual displays are experimental.

To share an extra screen, open **Host settings > Displays** and choose **Set up virtual display**. Windows asks for administrator approval. Sill can also use an existing SudoVDA installation. The [temporary display](USER-GUIDE.md#windows-virtual-displays-experimental) joins your desktop when a viewer connects and disappears after the last viewer leaves.

The [compatibility notes](USER-GUIDE.md#compatibility) distinguish Windows playback tests from source checks against upstream Sill. [Mac integration](integrations/macos/HANDOFF.md) covers the optional patches.

[User guide](USER-GUIDE.md) · [Build and test](docs/BUILDING.md) · [Upstream review](integrations/macos/UPSTREAM-REVIEW.md)

Sill for Windows is an independent Windows implementation of Sill. See the [Apache 2.0 license](LICENSE) and [third-party notices](NOTICE).
