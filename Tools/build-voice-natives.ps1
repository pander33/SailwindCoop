<#
.SYNOPSIS
  Builds self-contained x64 static-CRT (/MT) native libraries for SailwindCoop voice chat:
    - libs/native/sailwind_opus.dll (libopus v1.5.2)
    - libs/native/sailwind_rnnoise.dll (xiph rnnoise v0.2)
  and copies their upstream BSD-3-Clause licenses into Tools/ReleaseNotices/.
#>
param(
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$nativeDir = Join-Path $repo 'libs\native'
$noticesDir = Join-Path $PSScriptRoot 'ReleaseNotices'
$stage = Join-Path $env:TEMP 'sailwind-voice-natives'

if ($Clean -and (Test-Path $stage)) {
    Remove-Item $stage -Recurse -Force
}
New-Item -ItemType Directory -Force $stage, $nativeDir, $noticesDir | Out-Null

function Resolve-VcToolsRoot {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $path = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($path)) {
            $trim = $path.Trim()
            if (Test-Path (Join-Path $trim 'VC\Auxiliary\Build\vcvars64.bat')) { return $trim }
        }
    }
    $fallback = 'C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools'
    if (Test-Path (Join-Path $fallback 'VC\Auxiliary\Build\vcvars64.bat')) { return $fallback }
    throw 'Visual Studio C++ x64 Build Tools (vcvars64.bat) not found'
}

$vsRoot = Resolve-VcToolsRoot
$vcvars = Join-Path $vsRoot 'VC\Auxiliary\Build\vcvars64.bat'
$cmake = Get-ChildItem $vsRoot -Recurse -Filter 'cmake.exe' -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
if (-not $cmake) {
    $cmdCmake = Get-Command 'cmake.exe' -ErrorAction SilentlyContinue
    if ($cmdCmake) { $cmake = $cmdCmake.Source }
}
if (-not $cmake) { throw 'cmake.exe not found under Visual Studio Build Tools or PATH' }

function Ensure-Tarball([string]$url, [string]$tarName, [string]$extractedDirName, [string]$expectedSha256) {
    $tarPath = Join-Path $stage $tarName
    if (Test-Path $tarPath) {
        $existingHash = (Get-FileHash $tarPath -Algorithm SHA256).Hash
        if ($existingHash -ine $expectedSha256) {
            Write-Warning "Cached $tarName SHA-256 mismatch ($existingHash != $expectedSha256); re-downloading."
            Remove-Item $tarPath -Force
        }
    }
    if (-not (Test-Path $tarPath)) {
        Write-Host "Downloading $url ..."
        & curl.exe -fsSL -L $url -o $tarPath
        if ($LASTEXITCODE -ne 0) { throw "Failed to download $url" }
        $downloadedHash = (Get-FileHash $tarPath -Algorithm SHA256).Hash
        if ($downloadedHash -ine $expectedSha256) {
            Remove-Item $tarPath -Force -ErrorAction SilentlyContinue
            throw "SHA-256 verification failed for $tarName (got $downloadedHash, expected $expectedSha256)"
        }
    }
    $outDir = Join-Path $stage $extractedDirName
    if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
    & tar.exe -xzf $tarPath -C $stage
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $outDir)) {
        throw "Failed to extract $tarPath into $outDir"
    }
    return $outDir
}

$opusSrc = Ensure-Tarball 'https://github.com/xiph/opus/releases/download/v1.5.2/opus-1.5.2.tar.gz' 'opus-1.5.2.tar.gz' 'opus-1.5.2' '65C1D2F78B9F2FB20082C38CBE47C951AD5839345876E46941612EE87F9A7CE1'
$rnnoiseSrc = Ensure-Tarball 'https://github.com/xiph/rnnoise/releases/download/v0.2/rnnoise-0.2.tar.gz' 'rnnoise-0.2.tar.gz' 'rnnoise-0.2' '90FCE4B00B9FF24C08DBFE31B82FFD43BAE383D85C5535676D28B0A2B11C0D37'

$opusBuild = Join-Path $stage 'opus-build'
if (Test-Path $opusBuild) { Remove-Item $opusBuild -Recurse -Force }
New-Item -ItemType Directory -Force $opusBuild | Out-Null

$rnnoiseBuild = Join-Path $stage 'rnnoise-build'
if (Test-Path $rnnoiseBuild) { Remove-Item $rnnoiseBuild -Recurse -Force }
New-Item -ItemType Directory -Force $rnnoiseBuild | Out-Null

$opusOut = Join-Path $nativeDir 'sailwind_opus.dll'
$rnnoiseOut = Join-Path $nativeDir 'sailwind_rnnoise.dll'

$defPath = Join-Path $rnnoiseBuild 'sailwind_rnnoise.def'
$defText = @(
    'LIBRARY sailwind_rnnoise'
    'EXPORTS'
    '    rnnoise_get_size'
    '    rnnoise_get_frame_size'
    '    rnnoise_init'
    '    rnnoise_create'
    '    rnnoise_destroy'
    '    rnnoise_process_frame'
) -join "`r`n"
[System.IO.File]::WriteAllText($defPath, $defText + "`r`n", [System.Text.UTF8Encoding]::new($false))

$rnnoiseSources = @(
    'src\denoise.c'
    'src\rnn.c'
    'src\pitch.c'
    'src\kiss_fft.c'
    'src\celt_lpc.c'
    'src\nnet.c'
    'src\nnet_default.c'
    'src\parse_lpcnet_weights.c'
    'src\rnnoise_data.c'
    'src\rnnoise_tables.c'
)
foreach ($rel in $rnnoiseSources) {
    $full = Join-Path $rnnoiseSrc $rel
    if (-not (Test-Path $full)) { throw "Expected RNNoise source missing: $full" }
}

$opusVerifyOut = Join-Path $stage 'opus-verify.txt'
$rnnoiseVerifyOut = Join-Path $stage 'rnnoise-verify.txt'

$buildBat = Join-Path $stage 'build-natives.cmd'
$rnSourceArgs = ($rnnoiseSources | ForEach-Object { "`"$rnnoiseSrc\$_`"" }) -join ' '
$batContent = @"
@echo off
setlocal enabledelayedexpansion
call "$vcvars" || exit /b 1

cd /d "$opusBuild" || exit /b 1
"$cmake" -G "NMake Makefiles" -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON -DOPUS_STATIC_RUNTIME=ON -DOPUS_BUILD_TESTING=OFF -DOPUS_BUILD_PROGRAMS=OFF -DOPUS_INSTALL_PKG_CONFIG_MODULE=OFF -DOPUS_INSTALL_CMAKE_CONFIG_MODULE=OFF -DOPUS_X86_MAY_HAVE_SSE=ON -DOPUS_X86_MAY_HAVE_SSE2=ON -DOPUS_X86_MAY_HAVE_SSE4_1=ON -DOPUS_X86_MAY_HAVE_AVX2=ON "$opusSrc" || exit /b 1
nmake /NOLOGO || exit /b 1
copy /Y "$opusBuild\opus.dll" "$opusOut" || exit /b 1

cd /d "$rnnoiseBuild" || exit /b 1
cl.exe /nologo /O2 /MT /fp:precise /LD /I "$rnnoiseSrc\include" /I "$rnnoiseSrc\src" /D__SSE2__ /DRNNOISE_BUILD /DDLL_EXPORT $rnSourceArgs /Fe:"$rnnoiseOut" /link /DEF:"$defPath" /IMPLIB:"$rnnoiseBuild\sailwind_rnnoise.lib" || exit /b 1

dumpbin.exe /NOLOGO /DEPENDENTS /EXPORTS "$opusOut" > "$opusVerifyOut" || exit /b 1
dumpbin.exe /NOLOGO /DEPENDENTS /EXPORTS "$rnnoiseOut" > "$rnnoiseVerifyOut" || exit /b 1
"@
[System.IO.File]::WriteAllText($buildBat, ($batContent -replace "`r?`n", "`r`n"), [System.Text.UTF8Encoding]::new($false))

Write-Host 'Building sailwind_opus.dll and sailwind_rnnoise.dll via MSVC x64 (/MT)...'
& cmd.exe /c "`"$buildBat`""
if ($LASTEXITCODE -ne 0) { throw "Native build failed with exit code $LASTEXITCODE" }

function Assert-NativeDll([string]$dllPath, [string]$dumpPath, [string[]]$expectedExports) {
    if (-not (Test-Path $dllPath)) { throw "Missing built DLL: $dllPath" }
    $dump = [System.IO.File]::ReadAllText($dumpPath)
    $deps = [regex]::Matches($dump, '(?im)^\s+([A-Za-z0-9_.-]+\.dll)\s*$') | ForEach-Object { $_.Groups[1].Value }
    if ($deps.Count -eq 0) { throw "Could not parse dependents from $dumpPath" }
    $nonKernel = @($deps | Where-Object { $_ -ine 'KERNEL32.dll' })
    if ($nonKernel.Count -gt 0) {
        throw "$dllPath depends on non-KERNEL32 DLLs: $($nonKernel -join ', ')"
    }
    foreach ($exp in $expectedExports) {
        if ($dump -notmatch "(?m)\b$([regex]::Escape($exp))\b") {
            throw "$dllPath is missing required export '$exp'"
        }
    }
    $sizeKb = [math]::Round((Get-Item $dllPath).Length / 1KB, 1)
    Write-Host "OK $(Split-Path -Leaf $dllPath) (${sizeKb} KB): deps=$($deps -join ', '), $($expectedExports.Count) exports verified"
}

Assert-NativeDll $opusOut $opusVerifyOut @(
    'opus_encoder_create',
    'opus_encoder_ctl',
    'opus_encode_float',
    'opus_encoder_destroy',
    'opus_decoder_create',
    'opus_decoder_ctl',
    'opus_decode_float',
    'opus_decoder_destroy'
)

Assert-NativeDll $rnnoiseOut $rnnoiseVerifyOut @(
    'rnnoise_get_size',
    'rnnoise_get_frame_size',
    'rnnoise_init',
    'rnnoise_create',
    'rnnoise_destroy',
    'rnnoise_process_frame'
)

function Write-LfLicense([string]$src, [string]$dst) {
    if (-not (Test-Path $src)) { throw "License file not found: $src" }
    $text = [System.IO.File]::ReadAllText($src, [System.Text.UTF8Encoding]::new($false))
    $lfText = ($text -replace "`r`n", "`n").TrimEnd("`n") + "`n"
    [System.IO.File]::WriteAllText($dst, $lfText, [System.Text.UTF8Encoding]::new($false))
}

Write-LfLicense (Join-Path $opusSrc 'COPYING') (Join-Path $noticesDir 'Opus-LICENSE.txt')
Write-LfLicense (Join-Path $rnnoiseSrc 'COPYING') (Join-Path $noticesDir 'RNNoise-LICENSE.txt')
Write-Host 'Updated Tools/ReleaseNotices/Opus-LICENSE.txt and RNNoise-LICENSE.txt (LF)'
