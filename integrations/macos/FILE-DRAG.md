# Optional Mac file integration

Apply the matching catalog patch first, then the file patch. Each patch contains its complete sources. The helper beside the patches is the reviewed copy for comparison.

| Host source | Apply in order |
| --- | --- |
| Sill 0.7.0 `d17af0b8` or nightly 2363 `0c776bc5` | `all-spaces.patch`, `file-drag.patch`, `host-features.patch` |
| Experimental SillHDR base `16a7d442` | `all-spaces-hdr-base.patch`, `file-drag-hdr-base.patch`, `host-features-hdr-base.patch` |

```sh
git apply --check ../all-spaces.patch && git apply ../all-spaces.patch
git apply --check ../file-drag.patch && git apply ../file-drag.patch
git apply --check ../host-features.patch && git apply ../host-features.patch
./Scripts/make-app.sh
```

For SillHDR, substitute the three `-hdr-base.patch` filenames. The file patch ports the pinned upstream file protocol, transfer ledger and file store into the older host, with isolated network, settings and coordinator changes. Capture and encoder sources stay outside this patch. Local experimental changes can require a merge; review the composed patch against the actual fork before building. The [Mac integration handoff](HANDOFF.md) describes feature identification, the minimal HDR-only alternative and the separately enabled HLG marker.

In the rebuilt Mac app, **Settings > General > Share files with devices** enables transfers. Its default is on. Existing preferences are respected. Files go to **Downloads/Sill**, or the stable host's chosen receiving folder. The legacy backport uses the same `shareFiles` and `filesFolder` preference keys and adds the General toggle. A paired connection and the usual Screen Recording and Accessibility permissions are required. Missing Accessibility permission retains ordinary saved-file transfer.

Dropping Windows files on a supported Finder window first transfers, verifies and quarantines them in the receiving folder. If the release point hits the blank folder content area of the exact selected, uncovered Finder window, its Accessibility document URL identifies the destination. The host copies verified files there using the same hash checks, quarantine and exclusive naming. Existing files remain intact. Originals stay in the receiving folder. The selected source, frame, pairing, sharing switch, lock and topmost target must remain valid. Source and lock changes are checked during each copy chunk; the Finder target is checked at least every 100 ms and immediately before committing each file. The optional folder copy has a two-second budget. A failure or timeout retains verified originals and reports that the copy could not complete; copies already committed remain in Finder.

Only Finder views exposing a blank content role and a file URL in `AXDocument` qualify. Titlebars, sidebars identified by Accessibility, item icons, selected folders, covered or moved windows, other Spaces, unknown views, Desktop streams, aliases and symbolic-link destinations use saved-file transfer. Test the actual Finder view on the Mac. This implementation does not synthesize a cross-process AppKit dragging session or report an app as having accepted one.

The upstream plan proposes an app-owned `NSView`/`NSPanel` and `beginDraggingSession(with:event:source:)`. A public source can start a native drag, and its completion callback can report the destination operation. However, `NSDraggingSession` exposes no public cancel method. Hiding its source panel cannot establish bounded cancellation when the selected window, lock or timeout changes. A synthetic cancellation key would be a global input action with uncertain tracking-state timing. This optional patch avoids initiating that tracking session.

A promise source can reject late writes after revocation, but its write callback runs after the drag completes and can arrive asynchronously. Revocation protects future file data; it does not release AppKit's mouse tracking or provide bounded session teardown. This remains a separate Mac implementation and validation task. See Apple's [NSDraggingSession API](https://developer.apple.com/documentation/appkit/nsdraggingsession), [source completion callback](https://developer.apple.com/documentation/appkit/nsdraggingsource/draggingsession(_:endedat:operation:)), and [promise write callback](https://developer.apple.com/documentation/appkit/nsfilepromiseproviderdelegate/filepromiseprovider(_:writepromiseto:completionhandler:)).

For Finder to Windows, the viewer sends an explicit drag request for the selected window and normalized press point. The host accepts one regular selected file only when the Finder item under that point exposes both `AXSelected` and a local-file `AXURL`, and its window matches the topmost selected source. It offers that file through the existing transfer protocol with the requested transfer ID and `asked:true`. Finder versions or view modes without these attributes refuse the request. The selected source is rechecked during transfer. No viewer-supplied path is read.

The existing pointer helper can report `titlebarHit:"file"` for this same verified selected Finder item. This adds no path or filename to pointer telemetry. Its existing utility queue, source correlation, bounded Accessibility walk and expiration still apply. The viewer must require the additional file capability before interpreting that value.

Wire additions are optional and ignored by older peers:

- Window catalog: `filesDrag:1`, only while file sharing and unlocked pointer access are available. Regular file transfer remains `files:1`; ordinary Open-panel requests still require `files:2`, which upstream normal hosts currently do not advertise.
- Incoming offer: existing `drop:{x,y}` plus `dropWindowID`. Both identify the selected source at offer arrival. Without a matching ID the host saves only.
- Explicit outgoing pick: `{ "op":"pick", "transfer":123, "dragFrom":{ "windowID":42, "x":0.5, "y":0.5 } }`. Pairing, rate limits, lock, sharing and transfer limits still apply.
- Completion: existing `droppedInto` is `Finder folder` only after every copy succeeds; otherwise `dropRefused` explains saved-file fallback. This field describes the verified Finder folder copy.

Run `pwsh ./scripts/check-macos-files.ps1 -UpstreamPath <upstream-checkout> -SkipSwiftParse` to verify clean pin application and helper contents. Omit `-UpstreamPath` to fetch all three public pins. On macOS with Swift available, omit `-SkipSwiftParse` and add `-BuildMac` for a release build of each clean patched host. Parsing and a build do not validate Finder Accessibility layouts, macOS folder permissions, copy behavior, real native Windows drag handling or HDR rendering. Those require live testing with generic files and the intended Mac build.

The HDR backport contains files from Sill's `d17af0b8` source under the repository's Apache-2.0 license. Keep the original upstream LICENSE and attribution when redistributing a rebuilt host.
