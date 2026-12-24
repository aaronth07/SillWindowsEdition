[CmdletBinding()]
param(
    [string]$Zig = 'zig',
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../src/Sill.Display/native/win-x64')
)
$ErrorActionPreference = 'Stop'
# This DLL is included in the source tree. Rebuilding it is only needed when
# changing the callback or verifying the checked-in Windows x64 binary.
$compiler = (Get-Command $Zig -CommandType Application -ErrorAction Stop).Source
if ((& $compiler version) -ne '0.14.1') { throw 'Use Zig 0.14.1 for reproducible output.' }
$destination = [IO.Path]::GetFullPath($OutputDirectory)
$scratch = [IO.Directory]::CreateTempSubdirectory('sill-callback-')
try {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../src/Sill.Display/native/callback.c') -Destination $scratch.FullName
    Push-Location -LiteralPath $scratch.FullName
    try {
        & $compiler cc -target x86_64-windows-gnu -c -O2 -ffreestanding -fno-stack-protector -fno-ident -g0 -Wall -Werror -o callback.obj callback.c
        if ($LASTEXITCODE) { throw 'Failed to compile the display callback.' }
        & $compiler lld-link /dll /machine:x64 /noentry /nodefaultlib /dynamicbase /nxcompat /highentropyva /timestamp:0 /opt:ref /opt:icf /out:Sill.Display.Native.dll callback.obj
        if ($LASTEXITCODE) { throw 'Failed to link the display callback.' }
        New-Item -ItemType Directory -Path $destination -Force | Out-Null
        Copy-Item -LiteralPath 'Sill.Display.Native.dll' -Destination $destination -Force
    } finally { Pop-Location }
} finally {
    foreach ($name in @('callback.c', 'callback.obj', 'Sill.Display.Native.dll', 'Sill.Display.Native.lib')) {
        [IO.File]::Delete((Join-Path $scratch.FullName $name))
    }
    $scratch.Delete()
}
