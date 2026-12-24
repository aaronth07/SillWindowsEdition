[CmdletBinding()]
param(
    [string]$UpstreamPath,
    [string]$SwiftCompiler = 'swiftc',
    [switch]$SkipSwiftParse,
    [switch]$BuildMac
)
$ErrorActionPreference = 'Stop'
$project = Split-Path $PSScriptRoot
$pins = Get-Content -Raw -LiteralPath (Join-Path $project 'integrations/macos/upstream-pins.json') | ConvertFrom-Json
foreach ($revision in @($pins.stable, $pins.nightly, $pins.hdrBase)) {
    if ($revision -notmatch '^[0-9a-fA-F]{40}$') { throw 'Use an exact upstream commit ID.' }
}
function Invoke-Git([string[]]$Arguments) {
    $result = & git @Arguments
    if ($LASTEXITCODE) { throw "Git failed while checking Mac file integration ($LASTEXITCODE)." }
    return $result
}
function Assert-HostFeatures([string]$Checkout, [bool]$FullIntegration) {
    $features = Get-Content -Raw -LiteralPath (Join-Path $Checkout 'Sources/StreamProtocol/SillMacFeatures.swift')
    $expected = if ($FullIntegration) { '["titlebarHitTest", "focusedWindow", "finderDrag"]' } else { '[]' }
    if (!$features.Contains("public static let implemented: [String] = $expected") -or $features.Contains('"hlg"')) {
        throw 'Mac build features differ from the installed integration or advertise HLG by default.'
    }
    foreach ($name in @('Remote.swift','Switcher.swift')) {
        $source = Get-Content -Raw -LiteralPath (Join-Path $Checkout "Sources/StreamProtocol/$name")
        if (!$source.Contains('public var sillMacFeatures: [String]?')) { throw "$name lacks the optional string-array marker." }
    }
    $door = Get-Content -Raw -LiteralPath (Join-Path $Checkout 'Sources/SillHost/Door.swift')
    if (!$features.Contains('response.sillMacFeatures = result.ok ? advertised : nil') -or
        !$door.Contains('payload: Wire.encode(SillMacFeatures.pairingResponse(result))).serialized()')) {
        throw 'The pairing marker is not restricted to successful replies.'
    }
    $coordinator = Get-Content -Raw -LiteralPath (Join-Path $Checkout 'Sources/SillHost/StreamCoordinator.swift')
    if ($coordinator -notmatch 'list\.keyRepeat = KeyRepeat\.generation\s+list\.sillMacFeatures = SillMacFeatures\.advertised') {
        throw 'The catalog marker must remain independent of Accessibility and file sharing.'
    }
    $lock = Get-Content -Raw -LiteralPath (Join-Path $Checkout 'Sources/SillHost/LockPolicy.swift')
    if ($lock -match '(?m)^\s*\w+\.sillMacFeatures\s*=') { throw 'Lock policy must retain build identification.' }
    if ($FullIntegration -and $coordinator -notmatch '(?:target\.shareFiles|LegacyFileSettings\.enabled)\s*&&\s*lockAllowed\.pointer\s*\{ list\.filesDrag = 1 \}') {
        throw 'The file-drag runtime permission gate changed.'
    }
}
function Test-FeatureEncoding([string]$Checkout, [string]$Compiler, [string]$Expected, [string[]]$Defines = @(), [switch]$HdrFixture) {
    # Compile the actual Codable declarations without importing the host's platform frameworks.
    $testRoot = [IO.Directory]::CreateDirectory((Join-Path $Checkout 'feature-fixture')).FullName
    $declarations = "import Foundation`n"
    foreach ($entry in @(@('Remote.swift','public struct PairResult:'), @('Switcher.swift','public enum StreamSource:'),
        @('Switcher.swift','public struct WindowInfo:'), @('Switcher.swift','public struct WindowList:'))) {
        $source = Get-Content -Raw -LiteralPath (Join-Path $Checkout "Sources/StreamProtocol/$($entry[0])")
        $start = $source.IndexOf($entry[1], [StringComparison]::Ordinal)
        if ($start -lt 0) { throw "Missing declaration $($entry[1])." }
        $tail = $source.Substring($start)
        $end = [regex]::Match($tail, '(?m)^\}')
        if (!$end.Success) { throw "Incomplete declaration $($entry[1])." }
        $declarations += $tail.Substring(0, $end.Index + 1) + "`n"
    }
    $protocol = Join-Path $testRoot 'Protocol.swift'
    [IO.File]::WriteAllText($protocol, $declarations)
    $main = Join-Path $testRoot 'main.swift'
    Copy-Item -LiteralPath (Join-Path $project 'integrations/macos/fixtures/host-features/main.swift') -Destination $main -Force
    $inputs = @($protocol, (Join-Path $Checkout 'Sources/StreamProtocol/SafeText.swift'),
        (Join-Path $Checkout 'Sources/StreamProtocol/SillMacFeatures.swift'), $main)
    if ($HdrFixture) {
        $stub = Join-Path $testRoot 'HdrFixture.swift'
        [IO.File]::WriteAllText($stub, 'public enum HDRVideo { public static let experimentalBuild = true }')
        $inputs += $stub
    }
    $arguments = @()
    foreach ($define in $Defines) { $arguments += @('-D', $define) }
    $executable = Join-Path $testRoot $(if ($IsWindows) { 'features.exe' } else { 'features' })
    & $Compiler @arguments @inputs -o $executable
    if ($LASTEXITCODE) { throw 'Mac feature JSON fixture failed Swift compilation.' }
    & $executable $(if ($Expected.Length) { $Expected } else { '-' })
    if ($LASTEXITCODE) { throw 'Mac feature JSON fixture failed.' }
}
$scratch = [IO.Directory]::CreateTempSubdirectory('sill-files-check-')
try {
    if ($UpstreamPath) { $repository = (Resolve-Path -LiteralPath $UpstreamPath).Path }
    else {
        $repository = Join-Path $scratch.FullName 'repo'
        Invoke-Git @('init','--quiet','--bare',$repository)
    }
    $swift = if (!$SkipSwiftParse) { Get-Command $SwiftCompiler -ErrorAction SilentlyContinue } else { $null }
    if (!$swift) { Write-Output 'Skipped Swift parsing and feature JSON fixtures: no compiler selected or available. Mac compilation and Finder behavior remain unverified.' }
    if ($BuildMac -and !$IsMacOS) { throw 'BuildMac requires macOS with Xcode command-line tools.' }
    foreach ($build in @(
        @('stable',$pins.stable),
        @('nightly',$pins.nightly),
        @('hdr',$pins.hdrBase),
        @('hdr-only',$pins.hdrBase)
    )) {
        $channel, $revision = $build
        if (!$UpstreamPath) { Invoke-Git @('-C',$repository,'fetch','--quiet','--depth=1','https://github.com/Saffsanity/sill.git',$revision) }
        $checkout = [IO.Directory]::CreateDirectory((Join-Path $scratch.FullName $channel)).FullName
        $archive = Join-Path $scratch.FullName "$channel.tar"
        Invoke-Git @('-C',$repository,'archive','-o',$archive,$revision)
        & tar -xf $archive -C $checkout
        if ($LASTEXITCODE) { throw "Could not extract $channel sources." }
        # Keep git apply rooted at this extraction even when TEMP is inside another checkout.
        Invoke-Git @('-C',$checkout,'init','--quiet')
        $fullIntegration = $channel -ne 'hdr-only'
        $catalogPatch = if ($channel -eq 'hdr') { 'all-spaces-hdr-base.patch' } else { 'all-spaces.patch' }
        $filesPatch = if ($channel -eq 'hdr') { 'file-drag-hdr-base.patch' } else { 'file-drag.patch' }
        $featurePatch = if ($channel -eq 'hdr') { 'host-features-hdr-base.patch' } else { 'host-features.patch' }
        $patches = if ($fullIntegration) { @($catalogPatch, $filesPatch, $featurePatch) } else { @('host-identification-hdr-only.patch') }
        foreach ($name in $patches) {
            $patch = Join-Path $project "integrations/macos/$name"
            Invoke-Git @('-C',$checkout,'apply','--check','--whitespace=error-all',$patch)
            Invoke-Git @('-C',$checkout,'apply',$patch)
        }
        if ($fullIntegration) {
            $helper = Join-Path $checkout 'Sources/SillHost/FinderFileDrag.swift'
            $expected = (Get-Content -Raw -LiteralPath (Join-Path $project 'integrations/macos/FinderFileDrag.swift')).Replace("`r`n", "`n")
            if ((Get-Content -Raw -LiteralPath $helper).Replace("`r`n", "`n") -cne $expected) { throw "$channel Finder helper differs from its reviewed source." }
        }
        Assert-HostFeatures $checkout $fullIntegration
        $patchText = ($patches | ForEach-Object { Get-Content -Raw -LiteralPath (Join-Path $project "integrations/macos/$_") }) -join "`n"
        $changed = @([regex]::Matches($patchText, '(?m)^\+\+\+ b/(.+\.swift)\r?$') | ForEach-Object { Join-Path $checkout $_.Groups[1].Value.Trim() })
        $changed = @($changed | Sort-Object -Unique)
        if (!$changed.Count) { throw "$channel patch stack did not name any Swift source files." }
        if ($swift) {
            & $swift.Source -frontend -parse @changed
            if ($LASTEXITCODE) { throw "$channel patched sources failed Swift compiler parsing." }
            Write-Output "$channel changed sources passed Swift compiler parsing."
            $expectedFeatures = if ($fullIntegration) { 'titlebarHitTest,focusedWindow,finderDrag' } else { '' }
            Test-FeatureEncoding $checkout $swift.Source $expectedFeatures
        }
        if ($BuildMac) {
            Push-Location -LiteralPath $checkout
            try {
                & swift build -c release --product SillMenuBar
                if ($LASTEXITCODE) { throw "$channel Mac build failed." }
            } finally { Pop-Location }
        }
        Write-Output "${channel}: clean pin patch stack, optional marker fields, successful pairing reply, lock retention and independent runtime gates passed."

        # The HLG overlay must apply to either marker variant. No HLG implementation is present in public pins.
        $hlgPatch = Join-Path $project 'integrations/macos/host-features-hlg.patch'
        Invoke-Git @('-C',$checkout,'apply','--check','--whitespace=error-all',$hlgPatch)
        Invoke-Git @('-C',$checkout,'apply',$hlgPatch)
        $featureSource = Join-Path $checkout 'Sources/StreamProtocol/SillMacFeatures.swift'
        $hlg = Get-Content -Raw -LiteralPath $featureSource
        if ($hlg -notmatch '#if SILL_EXPERIMENTAL_HDR && SILL_MAC_HLG_FEATURE\s+if HDRVideo\.experimentalBuild \{ return implemented \+ \["hlg"\] \}') {
            throw "$channel HLG overlay must require both build defines and the actual HDRVideo implementation."
        }
        if ($swift) {
            & $swift.Source -frontend -parse $featureSource
            if ($LASTEXITCODE) { throw "$channel default HLG overlay failed Swift parsing." }
            & $swift.Source -frontend -parse -D SILL_EXPERIMENTAL_HDR -D SILL_MAC_HLG_FEATURE $featureSource
            if ($LASTEXITCODE) { throw "$channel enabled HLG overlay failed Swift parsing." }
            Test-FeatureEncoding $checkout $swift.Source $expectedFeatures
            Test-FeatureEncoding $checkout $swift.Source $expectedFeatures @('SILL_MAC_HLG_FEATURE')
            $expectedHdrFeatures = if ($fullIntegration) { "$expectedFeatures,hlg" } else { 'hlg' }
            Test-FeatureEncoding $checkout $swift.Source $expectedHdrFeatures @('SILL_EXPERIMENTAL_HDR','SILL_MAC_HLG_FEATURE') -HdrFixture
        }
        Write-Output "${channel}: HLG overlay applies and remains conditional on the experimental implementation and explicit build flags."
    }
} finally {
    $temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    if ($scratch.Parent.FullName -eq $temporaryRoot -and $scratch.Name.StartsWith('sill-files-check-')) {
        Remove-Item -LiteralPath $scratch.FullName -Recurse -Force
    }
}

