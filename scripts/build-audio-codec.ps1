param([string]$Generator = 'Visual Studio 17 2022')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$sourceFile = Join-Path $root 'third-party/fdk-aac-2.0.3.tar.gz'
$expected = '12CB77475F279845A80F3D479AC357E79157030C9755C497086DB77B2BB8FCCC'
if ((Get-FileHash $sourceFile).Hash -ne $expected) { throw 'Audio codec source checksum mismatch.' }
$stage = Join-Path ([IO.Path]::GetTempPath()) ('sill-codec-' + [guid]::NewGuid())
New-Item -ItemType Directory -Path $stage | Out-Null
& tar -xf $sourceFile -C $stage
if ($LASTEXITCODE) { throw 'Could not extract the audio codec source.' }
$source = Join-Path $stage 'fdk-aac-cac04476081a23c870fed05c36228cd02c5e7c3d'
$build = Join-Path $stage 'build'
$options = @('-DCMAKE_BUILD_TYPE=Release', '-DBUILD_SHARED_LIBS=ON', '-DBUILD_PROGRAMS=OFF')
if ($Generator.StartsWith('Visual Studio')) { $options += @('-A', 'x64') }
& cmake -S $source -B $build -G $Generator @options
if ($LASTEXITCODE) { throw 'Audio codec configuration failed.' }
& cmake --build $build --config Release --parallel 6
if ($LASTEXITCODE) { throw 'Audio codec build failed.' }
$library = @(Get-ChildItem $build -Recurse -Filter '*fdk-aac*.dll')
if ($library.Count -ne 1) { throw 'Expected one audio codec DLL.' }
$output = Join-Path $root 'src/Sill.Windows/native/win-x64'
New-Item -ItemType Directory -Force -Path $output | Out-Null
Copy-Item -LiteralPath $library[0].FullName -Destination (Join-Path $output 'fdk-aac.dll')
