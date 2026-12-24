[CmdletBinding()]
param(
    [string]$UpstreamPath,
    [string]$Stable,
    [string]$Nightly,
    [string]$HdrBase,
    [string]$Main,
    [string]$SwiftCompiler = 'swiftc',
    [switch]$SkipSwiftParse
)
$ErrorActionPreference = 'Stop'
$project = Split-Path $PSScriptRoot
$pins = Get-Content -Raw -LiteralPath (Join-Path $project 'integrations/macos/upstream-pins.json') | ConvertFrom-Json
if (!$PSBoundParameters.ContainsKey('Stable')) { $Stable = $pins.stable }
if (!$PSBoundParameters.ContainsKey('Nightly')) { $Nightly = $pins.nightly }
if (!$PSBoundParameters.ContainsKey('HdrBase')) { $HdrBase = $pins.hdrBase }
if (!$PSBoundParameters.ContainsKey('Main')) { $Main = $pins.main }
foreach ($revision in @($Stable, $Nightly, $Main, $HdrBase)) {
    if ($revision -notmatch '^[0-9a-fA-F]{40}$') { throw 'Use an exact upstream commit ID.' }
}
$wire = Get-Content -Raw -LiteralPath (Join-Path $project 'src/Sill.Windows/Protocol/Wire.cs')
$kinds = [regex]::Match($wire, 'enum MessageKind\s*:\s*byte\s*\{([^}]+)\}').Groups[1].Value
$windows = @{}
foreach ($match in [regex]::Matches($kinds, '(\w+)\s*=\s*(\d+)')) {
    $windows[$match.Groups[1].Value] = [int]$match.Groups[2].Value
}
if (!$windows.ContainsKey('Hello')) { throw 'Unable to read Windows protocol message kinds.' }

function Invoke-Git([string[]]$Arguments) {
    $result = & git @Arguments
    if ($LASTEXITCODE) { throw "Git failed while checking the upstream reference ($LASTEXITCODE)." }
    return $result
}

$scratch = [IO.Directory]::CreateTempSubdirectory('sill-compat-')
try {
    if ($UpstreamPath) {
        $repository = (Resolve-Path -LiteralPath $UpstreamPath).Path
    } else {
        $repository = Join-Path $scratch.FullName 'repo'
        Invoke-Git @('init','--quiet','--bare',$repository)
    }
    $swift = if (!$SkipSwiftParse) { Get-Command $SwiftCompiler -ErrorAction SilentlyContinue } else { $null }
    if (!$swift) {
        Write-Output 'Skipped Swift compiler parsing: no compiler was selected or available. Mac compilation and live behavior remain unverified.'
    }
    # New kinds may be skipped only after checking that the peer gates them on an absent capability.
    $optional = @{
        camera = 46; microphone = 48; unlockTyping = 51; bringToDesktop = 54; gamepad = 55
        dictatedBreak = 56; macStats = 58; connectionTest = 62; appDates = 63; textFocus = 64; deviceTakes = 65
    }
    $identityFiles = @('RemoteTLS.swift','RemoteIdentity.swift','Remote.swift','Pairing.swift')
    foreach ($build in @(@('stable',$Stable), @('nightly',$Nightly), @('main',$Main), @('hdr',$HdrBase))) {
        $channel, $rev = $build
        if (!$UpstreamPath) {
            Invoke-Git @('-C',$repository,'fetch','--quiet','--depth=1','https://github.com/Saffsanity/sill.git',$rev)
        }
        $identity = Invoke-Git (@('-C',$repository,'ls-tree',$rev) + @($identityFiles | ForEach-Object { "Sources/StreamProtocol/$_" }))
        if ($identity.Count -ne $identityFiles.Count) { throw "$channel missing pairing or identity source." }
        if ($channel -eq 'stable') { $stableIdentity = $identity }
        elseif (Compare-Object $stableIdentity $identity) { throw "$channel pairing or identity source changed since stable. Review required." }
        $compat = (Invoke-Git @('-C',$repository,'show',"${rev}:Sources/StreamProtocol/Compatibility.swift")) -join "`n"
        if ($compat -notmatch 'public enum SillProtocol\s*\{\s*public static let current = 1\s*\}') { throw "$channel protocol generation changed." }
        $protocol = (Invoke-Git @('-C',$repository,'show',"${rev}:Sources/StreamProtocol/StreamMessage.swift")) -join "`n"
        $header = [regex]::Match($protocol, 'static let headerLength\s*=\s*(\d+)')
        if (!$header.Success -or $wire -notmatch "const int HeaderLength = $($header.Groups[1].Value);") {
            throw "$channel protocol header size changed."
        }
        foreach ($field in @('StreamMessageKind(rawValue: data[data.startIndex]) ?? .unknown',
            'readBigEndian(UInt64.self, at: 1)', 'data[data.startIndex + 9] == 1', 'readBigEndian(UInt32.self, at: 10)')) {
            if (!$protocol.Contains($field)) { throw "$channel header layout or unknown message handling changed." }
        }
        $apple = @{}
        foreach ($match in [regex]::Matches($protocol, '(?m)^\s*case (\w+)\s*=\s*(\d+)')) {
            $apple[$match.Groups[1].Value] = [int]$match.Groups[2].Value
        }
        $absent = if ($channel -eq 'hdr') { @('FileChunk','FileTransfer','Pen','CursorKind') } else { @() }
        foreach ($name in $windows.Keys | Where-Object { $_ -notin $absent }) {
            if (!$apple.ContainsKey($name) -or $apple[$name] -ne $windows[$name]) {
                throw "$channel wire message mismatch for $name."
            }
        }
        $ignored = if ($channel -eq 'main') { $optional } else { @{} }
        foreach ($name in $ignored.Keys) {
            if ($apple[$name] -ne $ignored[$name] -or $windows.ContainsValue($ignored[$name])) {
                throw "$channel optional message $name changed or conflicts with Windows."
            }
        }
        $missing = @($apple.Keys | Where-Object { $_ -ne 'unknown' -and !$windows.ContainsKey($_) -and !$ignored.ContainsKey($_) } | Sort-Object)
        if ($missing.Count) { throw "$channel has unchecked upstream message kinds: $($missing -join ', ')." }
        foreach ($name in @('MaxClientPayload','MaxPairingPayload','MaxFramePayload','MaxOtherHostPayload','MaxClipboardPayload')) {
            $swiftName = [char]::ToLowerInvariant($name[0]) + $name.Substring(1)
            $appleLimit = [regex]::Match($protocol, "(?m)^\s*public static let $swiftName\s*=\s*([0-9]+(?:\s*<<\s*[0-9]+)?)\s*(?://[^\r\n]*)?$")
            $windowsLimit = [regex]::Match($wire, "const int $name\s*=\s*([0-9]+(?:\s*<<\s*[0-9]+)?);")
            # Older HDR bases predate clipboard images and their larger payload cap.
            if ($channel -eq 'hdr' -and !$appleLimit.Success -and $name -eq 'MaxClipboardPayload') { continue }
            if (!$appleLimit.Success -or !$windowsLimit.Success -or
                ($appleLimit.Groups[1].Value -replace '\s', '') -cne ($windowsLimit.Groups[1].Value -replace '\s', '')) {
                throw "$channel protocol payload limit changed: $name."
            }
        }
        $sourceTree = Invoke-Git @('-C',$repository,'rev-parse',"${rev}:Sources")
        $clientTree = Invoke-Git @('-C',$repository,'rev-parse',"${rev}:iOSClient")
        $shared = @($windows.Keys | Where-Object { $apple.ContainsKey($_) }).Count
        Write-Output "$channel $rev. $shared shared message IDs, $($header.Groups[1].Value)-byte headers and matching shared payload limits."
        Write-Output "Host source tree $sourceTree; Apple client tree $clientTree."
        if ($channel -eq 'main') {
            Write-Output "Stock main only. $($ignored.Count) additional optional message IDs reviewed and unsupported. Mac patches target the released pins and HDR base."
            continue
        }

        $files = @('Sources/SillHost/WindowCatalog.swift','Sources/SillMenuBar/SettingsPanes.swift',
            'Sources/SillHost/StreamCoordinator.swift','Sources/StreamProtocol/Switcher.swift',
            'Sources/SillHost/PointerWatch.swift','Sources/SillHost/StreamServer.swift',
            'Sources/StreamProtocol/Pointer.swift','Sources/StreamProtocol/Viewport.swift')
        $checkout = [IO.Directory]::CreateDirectory((Join-Path $scratch.FullName $channel)).FullName
        $archive = Join-Path $scratch.FullName "$channel.tar"
        Invoke-Git (@('-C',$repository,'archive','-o',$archive,$rev) + $files)
        & tar -xf $archive -C $checkout
        if ($LASTEXITCODE) { throw "Could not extract the $channel source for the patch check." }
        # Keep git apply rooted at this extraction even when TEMP is inside another checkout.
        Invoke-Git @('-C',$checkout,'init','--quiet')
        $patchName = if ($channel -eq 'hdr') { 'all-spaces-hdr-base.patch' } else { 'all-spaces.patch' }
        $patch = Join-Path $project "integrations/macos/$patchName"
        Invoke-Git @('-C',$checkout,'apply','--check','--whitespace=error-all',$patch)
        Invoke-Git @('-C',$checkout,'apply',$patch)
        $helper = Join-Path $checkout 'Sources/SillHost/TitlebarHitTest.swift'
        $installedHelper = (Get-Content -Raw -LiteralPath $helper).Replace("`r`n", "`n")
        $reviewedHelper = (Get-Content -Raw -LiteralPath (Join-Path $project 'integrations/macos/TitlebarHitTest.swift')).Replace("`r`n", "`n")
        if ($installedHelper -cne $reviewedHelper) {
            throw "$channel titlebar helper differs from the reviewed source."
        }
        if ($swift) {
            & $swift.Source -frontend -parse @($files | ForEach-Object { Join-Path $checkout $_ }) $helper
            if ($LASTEXITCODE) { throw "$channel patched Swift source failed compiler parsing." }
            Write-Output "$channel patched Swift source passed compiler parsing."
        }
        Write-Output "$channel optional Mac catalog and titlebar patch applies with its helper included."
    }
} finally {
    if ($scratch.Parent.FullName -eq [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) -and
        $scratch.Name.StartsWith('sill-compat-')) { Remove-Item -LiteralPath $scratch.FullName -Recurse -Force }
}
