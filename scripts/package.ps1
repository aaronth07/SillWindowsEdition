[CmdletBinding()]
param(
    [string]$DotNet = 'dotnet',
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../artifacts')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'src/Sill.Windows/Sill.Windows.csproj'
$displayProject = Join-Path $root 'src/Sill.Display/Sill.Display.csproj'
[xml]$projectXml = Get-Content -LiteralPath $project -Raw
$version = @($projectXml.Project.PropertyGroup.Version | Where-Object { $_ })[0]
if ($version -notmatch '^\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?$') { throw 'The project version is missing or invalid.' }
$name = "Sill-Windows-$version-win-x64"
$output = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $output -Force | Out-Null
$stage = Join-Path ([IO.Path]::GetTempPath()) ("sill-package-" + [guid]::NewGuid().ToString('N'))
$bundle = Join-Path $stage $name
New-Item -ItemType Directory -Path $bundle -Force | Out-Null
try {
    Push-Location $root
    try {
        # The helper builds without single-file properties and needs its own restore assets.
        & $DotNet restore $displayProject
        if ($LASTEXITCODE -ne 0) { throw "Display service restore failed with exit code $LASTEXITCODE." }
        & $DotNet publish $project -c Release -r win-x64 --self-contained true -o $bundle -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }
    } finally { Pop-Location }
    # Keep the codec available beside the executable for native loading and its license terms.
    Copy-Item -LiteralPath (Join-Path $root 'src/Sill.Windows/native/win-x64/fdk-aac.dll') -Destination $bundle
    foreach ($file in @('Sill.Windows.exe', 'fdk-aac.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $bundle $file) -PathType Leaf)) { throw "Publish output is missing $file." }
    }
    # The portable guide uses paths inside the archive. The GitHub README uses repository assets.
    Copy-Item -LiteralPath (Join-Path $root 'USER-GUIDE.md') -Destination (Join-Path $bundle 'README.md')
    foreach ($file in @('LICENSE', 'NOTICE')) { Copy-Item -LiteralPath (Join-Path $root $file) -Destination $bundle }
    Copy-Item -LiteralPath (Join-Path $root 'integrations') -Destination (Join-Path $bundle 'integrations') -Recurse
    Set-Content -LiteralPath (Join-Path $bundle 'Pair a device.cmd') -Value '@start "" "%~dp0Sill.Windows.exe" --pair-device' -Encoding ascii
    $licenseDir = Join-Path $bundle 'licenses'
    Copy-Item -LiteralPath (Join-Path $root 'licenses') -Destination $licenseDir -Recurse
    $sourceDir = Join-Path $bundle 'third-party'
    New-Item -ItemType Directory -Path $sourceDir | Out-Null
    Copy-Item -LiteralPath (Join-Path $root 'third-party/fdk-aac-2.0.3.tar.gz') -Destination $sourceDir

    $assetsPath = Join-Path $root 'src/Sill.Windows/obj/singlefile/project.assets.json'
    $assets = Get-Content -LiteralPath $assetsPath -Raw | ConvertFrom-Json
    $packageRoots = @($assets.packageFolders.PSObject.Properties.Name)
    $target = @($assets.targets.PSObject.Properties | Where-Object Name -like '*/win-x64')
    if ($target.Count -ne 1) { throw 'Expected one win-x64 restore target.' }
    $packages = @($target[0].Value.PSObject.Properties.Name)
    $downloads = @($assets.project.frameworks.PSObject.Properties | ForEach-Object { $_.Value.downloadDependencies } | Where-Object { $_.name -match '^Microsoft\.(NETCore|WindowsDesktop)\.App\.Runtime\.win-x64$' })
    foreach ($download in $downloads) {
        if ($download.version -notmatch '^\[([^,]+),\s*\1\]$') { throw "Unexpected runtime version range: $($download.version)" }
        $packages += "$($download.name)/$($Matches[1])"
    }
    foreach ($runtime in @('Microsoft.NETCore.App.Runtime.win-x64/', 'Microsoft.WindowsDesktop.App.Runtime.win-x64/')) {
        if (-not @($packages | Where-Object { $_.StartsWith($runtime, [StringComparison]::OrdinalIgnoreCase) }).Count) { throw "Restore did not resolve $runtime." }
    }
    foreach ($package in ($packages | Sort-Object -Unique)) {
        $parts = $package.Split('/')
        $packagePath = $null
        foreach ($packageRoot in $packageRoots) {
            $candidate = Join-Path $packageRoot ($package.ToLowerInvariant())
            if (Test-Path -LiteralPath $candidate -PathType Container) { $packagePath = $candidate; break }
        }
        if (-not $packagePath) { throw "Restored package $package was not found." }
        $notices = @(Get-ChildItem -LiteralPath $packagePath -File | Where-Object { $_.Name -match '^(license|licence|notice|third[- ]?party[- ]?notices)(\..*)?$' })
        foreach ($notice in $notices) { Copy-Item -LiteralPath $notice.FullName -Destination (Join-Path $licenseDir "$($parts[0])-$($parts[1])-$($notice.Name)") }
        if ($notices.Count -eq 0) {
            $fallback = switch -Regex ($parts[0]) {
                '^Microsoft\.Graphics\.Win2D$' { 'Win2D-MIT.txt'; break }
                '^NAudio\.' { 'NAudio-MIT.txt'; break }
                '^QRCoder$' { 'QRCoder-MIT.txt'; break }
                '^SharpGen\.' { 'SharpGenTools-MIT.txt'; break }
                '^Vortice\.Mathematics$' { 'Vortice.Mathematics-MIT.txt'; break }
                '^Vortice\.' { 'Vortice.Windows-MIT.txt'; break }
                '^Microsoft\.Windows\.SDK\.BuildTools$' { 'build-only'; break }
                default { $null }
            }
            if (-not $fallback) { throw "No license or notice found for $package. Review its license before packaging." }
            if ($fallback -ne 'build-only' -and -not (Test-Path -LiteralPath (Join-Path $licenseDir $fallback) -PathType Leaf)) { throw "Missing license $fallback for $package." }
        }
    }
    $zip = Join-Path $stage "$name.zip"
    Compress-Archive -LiteralPath $bundle -DestinationPath $zip -CompressionLevel Optimal
    $digest = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath "$zip.sha256" -Value "$digest  $name.zip" -Encoding ascii
    $archive = Join-Path $output "$name.zip"
    Move-Item -LiteralPath $zip -Destination $archive -Force
    Move-Item -LiteralPath "$zip.sha256" -Destination "$archive.sha256" -Force
    Write-Host "Created $archive and $archive.sha256"
} finally {
    if (Test-Path -LiteralPath $stage) {
        $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
        $resolved = (Resolve-Path -LiteralPath $stage).ProviderPath
        if ((Split-Path $resolved -Parent) -ne $tempRoot -or (Split-Path $resolved -Leaf) -notmatch '^sill-package-[0-9a-f]{32}$') {
            throw 'Unexpected temporary package directory.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}

