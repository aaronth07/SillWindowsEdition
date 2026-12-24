# Mac host window catalog

For file transfer and Finder drag and drop, see the [optional Mac file integration](FILE-DRAG.md).

For the complete patch order, authenticated Mac feature identification and experimental HDR branch setup, see the [Mac integration handoff](HANDOFF.md).

Sill for Windows displays the windows a Mac advertises. The optional patches in this folder add **Settings > Displays > Include windows from other Spaces** to the Mac host. The default is off. When enabled, the host asks ScreenCaptureKit for eligible off-screen windows, including windows in other Spaces or Stage Manager sets. macOS and each app determine which windows remain available for capture.

The patched Mac reports its frontmost shareable window to paired viewers while unlocked. Sill for Windows can then move that window to the left of the window strip. Older clients ignore the additional catalog field. The host keeps tracking native tab changes from on-screen windows.

The same patches provide optional titlebar hit metadata. Sill for Windows requests it automatically with `"titlebarHitTest":true` in its existing viewport message. The host adds optional `windowID` and `titlebarHit` fields to the existing pointer message (kind 26), using its existing normalized `x`, `y` and input acknowledgement `seen`. `titlebarHit` is `text`, `control` or `background`. An omitted or unfamiliar value means the viewer sends the gesture to the remote app. The viewer must also match the selected window, point and input acknowledgement, and require a recent arrival before moving its local window. Ordinary clients retain their existing pointer behavior.

Accessibility permission must already exist. The helper neither requests permission nor activates an app. It reads roles, parent relationships, frames, action names and whether a window allows its position to be set, with no text, labels or values. It inspects the hit element and at most twelve parents on a utility queue, at most ten times per second. A result expires 150 ms after its request and is reused only for the exact same point and window frame. The selected window must be the frontmost window at that global desktop point. A movable standard window's own static title element, exposing no actions, is the only positive background classification. Staged windows retain their capture coordinates and selected window identity. Classification requires the live window frame to match that captured rectangle. Containers, custom titlebars, covered or off-screen windows, overhanging virtual display crops and unsupported accessibility data fall back to the remote app.

| Mac source | Patch |
| --- | --- |
| Sill 0.7.0, commit `d17af0b8`, or nightly build 2363, commit `0c776bc5` | [all-spaces.patch](all-spaces.patch) |
| Experimental SillHDR based on `16a7d442` | [all-spaces-hdr-base.patch](all-spaces-hdr-base.patch) |

From the Mac source checkout, point `patch` at the matching file. This example places it in the parent directory. Check the patch before applying it to a checkout with local changes.

```sh
patch=../all-spaces.patch
git apply --check "$patch" && git apply "$patch"
./Scripts/make-app.sh
```

Each patch includes `Sources/SillHost/TitlebarHitTest.swift`. The package's existing `SillHostCore` target includes that source directory automatically, so applying the patch supplies the complete host change.

Open the rebuilt Mac app with its usual Screen Recording and Accessibility permissions. The Windows viewer requires no change to pairing. Titlebar detection is requested automatically by the viewer. Enable **Settings > Displays > Include windows from other Spaces** only to include windows from other desktops or Stage Manager sets.

`scripts/check-upstream.ps1` checks patch applicability and the bundled helper against the pinned stable, nightly and SillHDR base sources. It also parses the patched sources when `swiftc` is available. Use `-SwiftCompiler` to select a compiler or `-SkipSwiftParse` to explicitly skip this optional check. A skipped parse leaves Mac compilation unverified. Local changes to an experimental fork can require a merge. Mac compilation, accessibility behavior and physical capture across Spaces and Stage Manager sets require macOS.

The generic [pointer fixtures](fixtures/titlebar-pointer.json) cover legacy and unknown metadata, text and controls, source and position mismatches, stale input, stale arrival and positive background. Their reference context is window 42, normalized point `(0.5, 0.02)`, four sent input messages and a fresh arrival unless `ageMs` is specified.
