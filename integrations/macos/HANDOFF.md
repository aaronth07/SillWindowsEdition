# Mac host integration handoff

These patches add optional Mac features to Sill protocol 1. They are prepared for review and local builds. The Windows client reads the exact `sillMacFeatures` field from a successful pairing reply after its proof verifies, and refreshes it from a window catalog received over the pinned TLS session. Host names and Bonjour records do not establish these capabilities.

## Review scope

| Review candidate | Files and purpose |
| --- | --- |
| Window catalog and pointer metadata | `all-spaces.patch`: optional windows from other Spaces, focused-window reporting and bounded titlebar hit testing. |
| Finder file integration | `file-drag.patch`: selected Finder file requests and verified copies into eligible Finder folders, with saved-file fallback. See [file behavior and limitations](FILE-DRAG.md). |
| Mac feature identification | `host-features.patch`: optional string arrays in successful pairing replies and window catalogs. The patch changes identification only; existing permissions and runtime gates continue to control operations. |

These are PR candidates, with no upstream submission included. Their current stack combines several concerns and can be split further during upstream review. The `-hdr-base.patch` variants backport the same integration to an older source base. The HLG advertisement overlay belongs only on the experimental HDR branch and should remain separate from stock-host PRs. It supplies an identification token for that branch's existing HLG implementation.

## Patch order

Copy the required patch files into an `integration-patches` folder in the intended Mac source checkout. From that checkout, apply each patch only after its check succeeds:

```sh
git apply --check integration-patches/all-spaces.patch
git apply integration-patches/all-spaces.patch
git apply --check integration-patches/file-drag.patch
git apply integration-patches/file-drag.patch
git apply --check integration-patches/host-features.patch
git apply integration-patches/host-features.patch
git diff --check
./Scripts/make-app.sh
```

| Source | Complete stack, in order |
| --- | --- |
| Sill 0.7.0, `d17af0b82240f018cabec4a3536a43c0bec71d8b` | `all-spaces.patch`, `file-drag.patch`, `host-features.patch` |
| Nightly 2363, `0c776bc5ebfeff93aef9ab7c629a204ae211cda4` | Same stock stack |
| Older SillHDR base, `16a7d44230e5c13eaa79fd170a83b90825669885` | `all-spaces-hdr-base.patch`, `file-drag-hdr-base.patch`, `host-features-hdr-base.patch` |

Each patch includes its complete new sources. Existing experimental changes may overlap. If a check fails, review and merge that change into the actual branch before continuing. Keep the experimental capture, encoder and receiver implementation with its own branch.

For an HDR-only host that does not need the catalog or Finder changes, apply `host-identification-hdr-only.patch` directly to the older base instead of the full stack. It advertises an empty feature array, which identifies the marker-capable Mac host without claiming the other features. The full-stack marker patches and this minimal patch are alternatives.

## Wire contract and HDR branch

The full stack sends:

```json
{"sillMacFeatures":["titlebarHitTest","focusedWindow","finderDrag"]}
```

This field accompanies the existing pairing or catalog payload. Pairing refusals omit it. An older host omits it. An empty array identifies the minimal patched host. Unknown tokens can be ignored. Feature tokens describe implemented code and remain available with Accessibility permission absent, file sharing disabled or the host locked. The live `files`, `filesDrag`, lock state and pointer metadata still decide whether an operation is available. The marker contains no window contents or device identifiers.

**Sill HDR Test 0.7.1** accepts the standard first Hello with `videoHDR: hevc-main10-hlg`. A host without `sillMacFeatures` can use this path directly. Leave automatic detection enabled and request HDR from the current HDR output. The Windows viewer checks for BT.2020 HLG in the HEVC stream. A host that explicitly lists compatibility features must include `hlg` to opt in.

For a compatibility build that advertises its HLG implementation, apply `host-features-hlg.patch` after either marker variant. HLG advertisement requires both `SILL_EXPERIMENTAL_HDR` and `SILL_MAC_HLG_FEATURE` compilation conditions, and `HDRVideo.experimentalBuild` must report true. The overlay references that branch's real `HDRVideo` implementation. A stock checkout cannot successfully build with both conditions unless it also contains that implementation. Default builds omit `hlg`.

To compile the intended experimental executable explicitly:

```sh
swift build -c release --product SillMenuBar \
  -Xswiftc -DSILL_EXPERIMENTAL_HDR -Xswiftc -DSILL_MAC_HLG_FEATURE
```

Carry both conditions into the experimental branch's app packaging build as well. An ordinary packaging rebuild without those conditions returns to the default advertisement. The actual experimental packaging script and implementation are outside this patch set. This command builds the executable; the branch's normal bundle, signing and release checks still apply.

`hlg` identifies the implemented experimental host path. Actual HDR remains conditional on that branch's hardware, OS, source, route, connected viewers and encoder checks. Windows must inspect the received HEVC color metadata. The opening `videoHDR: hevc-main10-hlg` offer still controls viewer eligibility. This marker does not add live media renegotiation.

## Verification

From the Windows integration project, run:

```powershell
pwsh ./scripts/check-macos-files.ps1 -SkipSwiftParse
```

The checker reads [upstream-pins.json](upstream-pins.json) and fetches those public commits into an isolated temporary repository. See the [upstream review](UPSTREAM-REVIEW.md) for the stable, nightly and main comparison. `-UpstreamPath` selects an existing local repository containing all three commits. It verifies clean application of all full stacks, the minimal HDR-only variant and the optional HLG overlay. It also checks optional field types, successful-only pairing markers, unconditional catalog identification, lock retention, and separate file-drag runtime gates.

With Swift available, omit `-SkipSwiftParse`. The checker parses changed Swift sources and compiles JSON fixtures using the actual patched `PairResult`, `WindowList` and feature-helper declarations. Those fixtures cover legacy payloads, successful pairing, refusal omission, empty markers, independent runtime fields, and conditional HLG advertisement. The enabled HLG fixture uses a small generic `HDRVideo` stand-in to test the compilation conditions; it does not validate an HDR implementation. On macOS, add `-BuildMac` to build each clean public-pin variant without experimental HLG enabled.

Clean patch application and source contract checks passed on all three pins and the minimal variant. Swift parsing, Swift JSON fixtures and Mac builds were skipped on the Windows validation machine because Swift and macOS were unavailable. A live Mac check remains required for pairing and existing-pair catalog identification, Accessibility and file-sharing changes, lock/unlock, Finder views and transfer fallback. The intended experimental branch additionally needs an HLG-enabled build, actual HEVC metadata and physical HDR playback validation. Use generic files and generated content for those checks.
