# Sill for Windows 1.0.0 compatibility

Reviewed 2026-12-24 against the [pinned sources](upstream-pins.json). Stock Sill needs no Mac patch for protocol 1 pairing, streaming, input, clipboard or ordinary file transfers. Each feature still depends on the capabilities and permissions of both endpoints.

| Upstream source | Shared message IDs | Optional Mac patch checks |
| --- | ---: | --- |
| [Stable 0.7.0](https://github.com/Saffsanity/sill/tree/d17af0b82240f018cabec4a3536a43c0bec71d8b) | 37 | Full stack |
| [Nightly 0.7.1 build 2363](https://github.com/Saffsanity/sill/tree/0c776bc5ebfeff93aef9ab7c629a204ae211cda4) | 37 | Full stack |
| [Main after PR 642](https://github.com/Saffsanity/sill/tree/c325b0cff8ad798e5ebb32aa6a33a22bb31a3e02) | 37 | Stock only. The optional patches conflict with this unreleased source. |
| [Older SillHDR base](https://github.com/Saffsanity/sill/tree/16a7d44230e5c13eaa79fd170a83b90825669885) | 33 | Backport and minimal host identification |

The [nightly changes](https://github.com/Saffsanity/sill/compare/43765e50327f68912a616ec71b6e3f77deef77fc...0c776bc5ebfeff93aef9ab7c629a204ae211cda4) include a new window capture snapshot and optional Bonjour version field. The catalog patch preserves the snapshot. Discovery metadata is for display only. All four pins have identical pairing, identity, remote message and TLS sources. The session and pairing protocols remain `sill/1` and `sill-pair/1` over TLS 1.3.

## Stock Apple clients and hosts

On main, [MacTrust](https://github.com/Saffsanity/sill/blob/c325b0cff8ad798e5ebb32aa6a33a22bb31a3e02/iOSClient/MacTrust.swift) checks the TLS key against the device's saved, unrevoked pairings. The host's `sessionPaired` flag alone cannot enable files or clipboard subscriptions on iOS. An unverified session can still carry input and an explicit paste if the host permits it. Windows restricts file sharing to paired sessions.

The [file protocol](https://github.com/Saffsanity/sill/blob/c325b0cff8ad798e5ebb32aa6a33a22bb31a3e02/Sources/StreamProtocol/FilePolicy.swift) distinguishes directions. A host listing `files: 1` can receive files. Level 2 also permits asking the host to choose files to send back. The viewer announces `files: 1` to receive offers. The new `picking` progress notice is optional. Windows omits folder sync and rejects `sync: true` offers. Finder drag and drop still requires the [optional integration](FILE-DRAG.md).

The [host settings](https://github.com/Saffsanity/sill/blob/c325b0cff8ad798e5ebb32aa6a33a22bb31a3e02/Sources/StreamProtocol/HostSettings.swift) on main can offer 30 fps through `frameRates`. Omission retains 60 and 120 fps. The optional screen refresh rate is separate from the requested viewport rate. The Mac limits the fastest request to its configured maximum. Stock media uses HEVC and, when negotiated, AAC-ELD. Windows video extensions and experimental HDR require separate peer support.

[Main's message definitions](https://github.com/Saffsanity/sill/blob/c325b0cff8ad798e5ebb32aa6a33a22bb31a3e02/Sources/StreamProtocol/StreamMessage.swift) add 11 optional kinds. Windows skips camera, microphone, password entry, Bring Windows, gamepad, dictated line break correction, Mac statistics, Connection Test, app dates, text focus and device media demand. These IDs appear only in the compatibility checks and tests. Unsupported messages remain subject to the session payload limits.

## Verification

Both PowerShell scripts ran in an isolated copy with fresh public fetches. `scripts/check-upstream.ps1` checks protocol generation, header layout, message IDs, shared payload limits, identity source consistency and supported catalog patches. A new or renumbered upstream message requires review. `scripts/check-macos-files.ps1` checks the [patch stacks](HANDOFF.md), helper contents, permission gates, successful pairing markers and conditional HLG overlay.

Windows protocol and file receiver tests covered unknown message framing, timestamp limits, viewport bounds, optional hello fields and sync offer rejection. Swift parsing and compiled Swift fixtures were skipped because the compiler was unavailable. Mac builds, live Apple pairing and playback, Finder, Accessibility and experimental HDR were not verified. The HDR pin covers only the public source base.
