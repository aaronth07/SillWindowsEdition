# Sill for Windows 1.1.0

Sill lets you use a remote app or desktop on Windows 11. The **host** shares a window or display. The **viewer** shows it and sends your input. One PC can do both.

[Installation](#installation) · [Connect](#connect) · [Seamless app](#seamless-app) · [Settings](#settings) · [Files](#file-transfers) · [Recording](#recording) · [Compatibility](#compatibility)

## Installation

Extract the entire Windows x64 ZIP. Keep `Sill.Windows.exe`, `fdk-aac.dll` and the other files together. Open **Sill.Windows.exe**. The portable build is unsigned. It includes .NET and the Windows App SDK.

For a release ZIP, run `Get-FileHash` on the downloaded file in PowerShell and compare its SHA-256 value with the checksum provided with that release.

If needed, Sill downloads and verifies the [Microsoft Visual C++ x64 runtime](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist) and [FFmpeg Essentials](https://www.gyan.dev/ffmpeg/builds/). Windows may ask you to approve the Microsoft installer. If the download fails, select **Retry download** or **Use an existing copy of FFmpeg**.

For offline setup, install the Microsoft runtime in advance and place `ffmpeg.exe` in `ffmpeg\bin` beside the Sill executable. Sill also checks PATH. Use a numbered FFmpeg release, version 7.1 or later, with libx265, lavfi, HEVC decoding and BGRA output. A development build without a version number can fail the version check.

To update, choose **Quit Sill** from the tray and extract the new release to a separate folder. Sill keeps preferences and pairings in the current user's local application data. In **App settings**, use **Launch at sign-in** for this copy. If another copy is registered, choose **Use this copy** to replace it. Windows startup settings or policy can block registration.

## Connect

### View a Mac or another PC

1. Connect both computers to the same network. On the Mac, choose **Pair iPhone or iPad** from the Sill menu. On a Windows host, choose **Pair a device**.
2. In the Windows viewer, select the host under **Your computers**. If it is missing, choose **Connect manually** and enter the host address. Use **Connection options** for a custom port.
3. Enter the host's code and select **Connect**. Next time, select the paired computer to reconnect.
4. Choose a window from the list or its preview. **Open an app** searches installed apps. **Show desktop** switches to the host display. Use the display button again to cycle through monitors. On Windows hosts, right-click it to choose a display.

Use the list or card control under **Your computers** to change the layout. Cards can show a recent paired session. Previews are encrypted on this PC and expire after 24 hours. Right-click a paired computer to connect or forget its pairing and preview.

In the viewer, the button to the left of the window list shows or hides previews. Choose **Host menus** next to Disconnect to browse the remote app’s menus. The three dots beside the selected source open **Window actions** or **Desktop actions**. **Stop viewing** leaves the host connected. **Close window on host** closes the remote window.

If the host locks or switches users, the viewer clears the picture and pauses input. Return to the sharing account and unlock the host to resume. If the connection ends, use **Reconnect** or **Connect**.

### Share this PC with an iPhone or iPad

1. Under **Share this PC**, choose **Pair a device**. You can also use **Pair device** in the tray or open `Pair a device.cmd`. Sill displays a temporary QR code and a 12-digit code.
2. On the iPhone or iPad, tap **Add a Mac** and scan the QR code. For manual entry, tap **Enter Code Instead** and type the address and code. If the PC already appears nearby, select it and enter the code.
3. Close the code window to resume sharing. Choose a window or desktop on the Apple device.

**Host settings > Sharing** lets you pause sharing. Closing the viewer keeps Sill in the tray by default. **Quit Sill** stops both hosting and viewing. To start only the viewer, run `Sill.Windows.exe --viewer`.

### Access and pairing

Keep **Host settings > Devices > Require pairing** on. Turning it off lets other people on the supported local network view and control this PC without a code. They can leave the code blank and choose **Connect**. The Windows viewer requires a saved pairing for file transfers and automatic clipboard sharing. Turning pairing back on disconnects unpaired viewers.

Use **Host settings > Devices > Forget device** to revoke a device and end its session. **Forget pairing** in the viewer removes its saved identity for that host address and port. If a computer's identity changes unexpectedly, confirm that you are connecting to the right computer before pairing again.

Sill uses TCP port 7455 and local discovery on UDP port 5353. If the host is missing from the list, check the address and the private network firewall rules. Remote access for paired devices is optional under **Host settings > Sharing** and requires a reachable host, for example over a VPN.

## Seamless app

Select a window, then choose **Seamless app** on the bottom bar or press **Ctrl+Shift+F**. Move the pointer to the upper left to reveal the controls. On a touchscreen, lift your finger to reveal them briefly.

| Action | How |
| --- | --- |
| Return to the regular viewer | Press **Ctrl+F6** or choose **Return to viewer**. |
| Switch windows | Open the three-dot menu or Sill icon. Under **Seamless window**, choose another window. The list appears when several windows are available. |
| Move the viewer | Drag the menu button or the Windows title strip. Sill also estimates empty Mac title bar areas for dragging. A compatible Mac integration can provide more precise hit information. Text fields and controls may still be misclassified. |
| Change the title bar | Set **Window controls** to **Floating**, **Match app**, **Glass** or **Acrylic**. **Show Sill icon** keeps the menu visible. |
| Resize a Mac app | On the Mac, enable **Displays > Stream from a virtual display**, then drag an edge of the Windows viewer. The Mac app may enforce a minimum size. |
| Change text size | Use **Aa** on the status bar or **Text size** in the seamless menu. The viewer requests a new window size from the host. |
| Toggle full screen | Press **F11**. |

With virtual display streaming off on the Mac, Sill fits the viewer to the app when you select a window. Windows keeps control of snapped and maximized windows. When you return to the regular viewer, Sill restores its previous size unless you resized it yourself.

Seamless mode keeps the upper left corner in view. A different window shape can crop the right or bottom edge. **Viewer settings > Picture > Fit** shows the entire picture in the regular viewer. When capture pauses and the app is still listed, the seamless window waits for it to return. **Return to viewer** lets you pick another app.

## Settings

| Location | What it changes |
| --- | --- |
| **Viewer settings** on Home or the sliders at the bottom right of the viewer | Picture size, scaling filter, window controls, input, sound and recording. Use **Input and sound > Send keys** for remote shortcuts. Turn off **Control host** to watch without sending input. |
| **Client settings** on Home or the gear in the viewer | Requests for quality, resolution, frame rate and HDR. Host limits appear below the requests. **Shared stream** changes can affect everyone watching. Codec and audio format changes apply on the next connection. |
| **Host settings > Streaming** on the sharing PC | Encoder preferences and limits. **Current stream** identifies the active encoder and format. |
| **App settings** on Home or under **Client settings** | Startup, close to tray, appearance and this PC's playback hardware. |

Automatic frame rate follows the viewer display up to 120 fps. Remote routes and Windows energy saver limit the automatic request to 60 fps. The host sets the final rate. Check **Viewer settings > Picture > Current playback** for the decoder, frame rates and round-trip time. A still window can produce few frames. If video stalls on one GPU, turn off hardware decoding under **App settings > Playback**, then reconnect.

**Appearance** controls the background, tint opacity, banner, cards, menus, accent buttons and text. Choose an installed font or enter its family name. The default font is Segoe UI Variable Small. Windows can replace Mica and acrylic with a solid background when the window loses focus or transparency is disabled.

### Input and clipboard

Click inside the picture to send keyboard input. The viewer displays the host cursor when available. Use the menu button next to **Disconnect** for host menus, window commands and gestures. Touch supports one-finger taps and drags, two-finger scrolling and supported three- or four-finger gestures. Windows can reserve system gestures. **Viewer settings > Input and sound > Pen pressure and tilt** is optional for each paired host. Without pen support, the viewer sends ordinary pointer input.

For Mac hosts, **Viewer settings > Input and sound** has independent **Ctrl sends Command** and **Ctrl+Backspace deletes a word** settings. Both are on by default. The latter sends Option+Backspace regardless of the Ctrl setting. Alt sends Option. These options apply to Mac hosts.

On a Windows host, **Host settings > Sharing > Input mode** selects mouse input or single touch for taps and drags. Right clicks and scrolling still use mouse input. In mouse mode, **Pointer speed** controls continuous remote movement. At 1.0× it follows the viewer directly.

For automatic copy and paste, enable clipboard sharing on the host and **Clipboard > Share clipboard automatically** in the viewer. With the picture focused and the default Mac shortcut setting, **Ctrl+C** and **Ctrl+V** use the Mac copy and paste shortcuts. Text copied elsewhere in Windows can transfer when you return to Sill. Enable **Include images** on both devices for pictures. Use file transfer for files.

### Sound

Enable audio on the host. A shared Windows app sends stereo sound from its process tree. A shared desktop can send system playback or a selected output. Apple peers use stereo AAC-ELD. Windows peers can also use PCM, including 5.1 or 7.1 when both desktop audio endpoints support that layout.

Under **App settings > Playback**, **Windows default** follows changes to the default output. If you select a specific output and disconnect it, sound pauses until the device returns. Video continues.

## File transfers

Drop files from Explorer onto the picture or choose **Files**. The host saves them to its receiving folder, usually **Downloads/Sill**. On a Windows host, enable **Host settings > Sharing > Share files with paired devices**. You can transfer up to 500 regular files at once. Sill verifies each file's size and SHA-256 digest and preserves existing files with the same name.

**Get files from host** opens a picker on supported hosts. The person at the host selects what to send. Incoming offers can require confirmation. On Windows, received files stay in **Downloads/Sill**.

The optional [Finder integration](integrations/macos/FILE-DRAG.md) lets you drop files into a shared Finder folder. To bring a selected Finder file into Windows, drag it across the viewer edge. Hold **Alt** to start the Windows drag immediately.

## Recording

Open **Viewer settings > Recording**, choose a folder and select **Record video**. Recording starts after three seconds. The stop button appears beside the elapsed time. Disconnecting also saves the recording. The default location is **Videos/Sill**.

Sill saves the incoming video to MP4. A format change starts a numbered file. **Include sound** adds a stereo AAC track if the host sends sound. Muting playback does not mute the recording. Recording requires 1.5 GB of free space and stops below 1 GB. An abrupt shutdown can leave only the completed fragments. Hosts that support recording notices show the recorder in Host settings and the tray.

## Compatibility

Sill for Windows uses Sill protocol 1. The [upstream review](integrations/macos/UPSTREAM-REVIEW.md) covers stable 0.7.0, nightly build 2363 and accepted changes through PR 642. Standard pairing, HEVC streaming, input, clipboard and ordinary file transfers work without Mac patches. Features depend on the host's permissions and advertised capabilities.

The Windows host uses Windows Graphics Capture, with GDI fallback for SDR. Windows may show a capture indicator. Protected content, secure desktops, custom menus and elevated apps can restrict capture or control. Windows does not implement Apple's Direct Wireless or USB discovery, a privacy curtain or an automatic app updater.

### Video and HDR

Windows streams and displays up to 4096 pixels on the long edge. A larger source can appear at a lower resolution in the viewer.

The Windows host tries compatible hardware encoders, including NVIDIA NVENC, Intel Quick Sync and AMD AMF, then falls back to software HEVC. Windows peers can negotiate 10-bit SDR, 4:4:4 or experimental AV1. Stock Sill uses HEVC.

For HDR, enable **Use HDR** on the Windows display, move the viewer to it and turn on **Client settings > Request HDR** before connecting. Use an HDR source and one viewer. Check the received format under **Request HDR**. A second viewer or an unsupported source can result in SDR.

Sill HDR Test 0.7.1 can receive an HLG request on the first connection. Leave **App settings > General > Detect Mac compatibility features automatically** on. Under **Client settings > Mac compatibility**, select a paired computer to override detection or use standard Sill. See the [Mac handoff](integrations/macos/HANDOFF.md) for Finder, title bar and additional window support.

Moving an HLG stream to an SDR display enables tone mapping. Repeated HDR decoding failures trigger one reconnect in SDR. Reconnecting ends active recordings and file transfers. If Sill cannot identify the same window or display, select it again.

### Windows virtual displays (experimental)

You can share existing apps and screens without a driver. To add a temporary screen, end active sharing and open **Host settings > Displays**.

1. Choose **Set up virtual display**. Sill downloads and verifies the signed [VirtualDrivers package](https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/tag/26.12.3). Windows asks for administrator approval to install the driver and Sill display service.
2. Enable **Offer a virtual desktop** to list the screen in the viewer. Enable **Move the shared app to a virtual display** to resize an app away from the main screen.
3. Connect the viewer. The temporary screen stays connected across app switches and resizing. Sill restores the shared window and removes the screen after the last viewer leaves.

If you already use [SudoVDA](https://github.com/SudoMaker/SudoVDA) 0.2.1, Sill can use it directly. **Set up Sill display service** switches to the managed driver while leaving SudoVDA installed. To remove the Sill service and its own driver package, end sharing and choose **Remove display support**. Windows can require a restart if another program is using the driver.

Sill keeps the existing primary screen and places the temporary screen to the right when space allows. Windows can animate attachment and removal. The pointer can cross a shared edge. **Require a gap between displays** cancels the virtual display if Windows joins the screens. Leave this off on systems that require adjacent displays.

The default is up to 1080p at 60 Hz. **Allow high resolution and up to 120 Hz** applies to the next session. The display keeps its mode while the shared app resizes. If a screen is unavailable, check the message in **Host settings > Displays** and select an existing screen.

### Verification limits

Windows checks covered encrypted local sessions, keyboard mapping, file transfers, video decoding, HDR transitions and recovery. On Windows 11, the managed driver installed and removed successfully. A generated app changed size on a temporary 1080p display. Both window and desktop capture showed new frames. The original display kept its position and resolution.

The tested layout required a shared edge. Headless startup, live Apple playback and input, physical HDR brightness and network performance outside the local test environment remain unverified.

See [LICENSE](LICENSE) and [NOTICE](NOTICE) for licensing and attribution.

