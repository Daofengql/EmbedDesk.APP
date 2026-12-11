param(
    [Parameter(Mandatory = $true)][string]$RepoRoot,
    [Parameter(Mandatory = $true)][string]$PayloadExe,
    [Parameter(Mandatory = $true)][string]$IntermediateDir,
    [Parameter(Mandatory = $true)][string]$IconPath,
    [Parameter(Mandatory = $true)][string]$AppDisplayName,
    [Parameter(Mandatory = $true)][string]$AppExeName,
    [Parameter(Mandatory = $true)][string]$VersionPrefix,
    [string]$PrereqManifestUrl = '',
    [string]$Required = 'false'
)

$ErrorActionPreference = 'Stop'

function Find-VsInstallPath {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path -LiteralPath $vswhere) {
        $found = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($found -and (Test-Path -LiteralPath (Join-Path $found 'VC\Auxiliary\Build\vcvars64.bat'))) {
            return $found.Trim()
        }
    }

    foreach ($pf in @($env:ProgramFiles, ${env:ProgramFiles(x86)})) {
        if (-not $pf) { continue }
        foreach ($year in @('2022', '2026', '2019')) {
            foreach ($sku in @('Enterprise', 'Professional', 'Community', 'BuildTools')) {
                $candidate = Join-Path $pf "Microsoft Visual Studio\$year\$sku"
                if (Test-Path -LiteralPath (Join-Path $candidate 'VC\Auxiliary\Build\vcvars64.bat')) {
                    return $candidate
                }
            }
        }
    }
    return $null
}

if (-not (Test-Path -LiteralPath $PayloadExe -PathType Leaf)) {
    throw "NativeBootstrapper: Payload executable not found: $PayloadExe"
}

# Guard against double-wrapping if an incremental publish did not overwrite the target file
$probeMarker = [System.Text.Encoding]::Unicode.GetBytes('--bootstrap-verify')
$existingBytes = [System.IO.File]::ReadAllBytes($PayloadExe)
$alreadyWrapped = $false
if ($existingBytes.Length -ge $probeMarker.Length) {
    $scanLimit = [Math]::Min($existingBytes.Length - $probeMarker.Length, 1024 * 1024)
    for ($i = 0; $i -le $scanLimit; $i++) {
        if ($existingBytes[$i] -eq $probeMarker[0]) {
            $match = $true
            for ($j = 1; $j -lt $probeMarker.Length; $j++) {
                if ($existingBytes[$i + $j] -ne $probeMarker[$j]) { $match = $false; break }
            }
            if ($match) { $alreadyWrapped = $true; break }
        }
    }
}
if ($alreadyWrapped) {
    Write-Host "NativeBootstrapper: $PayloadExe is already wrapped; skipping duplicate wrap."
    exit 0
}

$isRequired = ($Required -eq 'true' -or $Required -eq '1' -or $Required -eq '$true')

$vsPath = Find-VsInstallPath
if (-not $vsPath) {
    $msg = "NativeBootstrapper: Visual Studio C++ (VC.Tools.x86.x64) was not found; skipping native .NET 8 bootstrapper wrap."
    if ($isRequired) { throw $msg }
    Write-Warning $msg
    exit 0
}

$vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
$bootDir = Join-Path $RepoRoot 'src\EmbedDesk.Bootstrapper'
$workDir = Join-Path $IntermediateDir 'native-bootstrapper'
New-Item -ItemType Directory -Path $workDir -Force | Out-Null

# Compute payload SHA-256 ASCII file
$shaObj = [System.Security.Cryptography.SHA256]::Create()
$fs = [System.IO.File]::OpenRead($PayloadExe)
try {
    $hashBytes = $shaObj.ComputeHash($fs)
} finally {
    $fs.Dispose()
    $shaObj.Dispose()
}
$shaHex = ([System.BitConverter]::ToString($hashBytes) -replace '-', '').ToLowerInvariant()
$shaFile = Join-Path $workDir 'payload.sha256'
[System.IO.File]::WriteAllText($shaFile, $shaHex, [System.Text.Encoding]::ASCII)

# Parse 4-part version for Win32 VERSIONINFO
$parts = @($VersionPrefix -split '[^\d]' | Where-Object { $_ -ne '' } | ForEach-Object { [int]$_ })
while ($parts.Count -lt 4) { $parts += 0 }
$verComma = ($parts[0..3]) -join ','
$verStr = $VersionPrefix

function Convert-CString([string]$s) {
    return ($s -replace '\\', '/' -replace '"', '\"')
}

$rcPath = Join-Path $bootDir 'EmbedDesk.Bootstrapper.rc'
$cppPath = Join-Path $bootDir 'main.cpp'
$manifestPath = Join-Path $bootDir 'bootstrapper.manifest'
$configHeaderPath = Join-Path $workDir 'GeneratedConfig.h'
$resOut = Join-Path $workDir 'EmbedDesk.Bootstrapper.res'
$objOut = Join-Path $workDir 'main.obj'
$wrappedOut = Join-Path $workDir 'EmbedDesk.Wrapped.exe'

$safeDisplay = ($AppDisplayName -replace '"', '')
$safeExe = ($AppExeName -replace '"', '')
$safeManifestUrl = if ($PrereqManifestUrl -ieq 'none' -or $PrereqManifestUrl -ieq 'disabled') { '' } else { ($PrereqManifestUrl -replace '"', '') }

$generatedHeader = @"
#pragma once
#define APP_VERSION_COMMA $verComma
#define APP_VERSION_STR "$(Convert-CString $verStr)"
#define APP_PRODUCT_NAME "$(Convert-CString $safeDisplay)"
#define APP_DESCRIPTION "$(Convert-CString $safeDisplay)"
#define APP_ORIG_FILENAME "$(Convert-CString $safeExe)"
#define MANIFEST_PATH "$(Convert-CString $manifestPath)"
#define ICON_PATH "$(Convert-CString $IconPath)"
#define PAYLOAD_EXE_PATH "$(Convert-CString $PayloadExe)"
#define PAYLOAD_SHA_PATH "$(Convert-CString $shaFile)"
#ifndef RC_INVOKED
#define APP_DISPLAY_NAME_W L"$(Convert-CString $safeDisplay)"
#define APP_EXE_NAME_W L"$(Convert-CString $safeExe)"
#define PREREQ_MANIFEST_URL_W L"$(Convert-CString $safeManifestUrl)"
#endif

"@
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($configHeaderPath, ($generatedHeader + "`r`n"), $utf8NoBom)

# Build via cmd with vcvars64 active
$rcCmd = @(
    'rc.exe', '/nologo', '/c65001',
    '/DHAVE_GENERATED_CONFIG=1',
    "/I`"$workDir`"",
    "/I`"$bootDir`"",
    "/fo`"$resOut`"",
    "`"$rcPath`""
) -join ' '

$clCmd = @(
    'cl.exe', '/nologo', '/std:c++17', '/O2', '/MT', '/EHsc', '/W4', '/utf-8',
    '/DUNICODE', '/D_UNICODE', '/DHAVE_GENERATED_CONFIG=1',
    "/I`"$workDir`"",
    "/I`"$bootDir`"",
    '/c', "`"$cppPath`"",
    "/Fo`"$objOut`""
) -join ' '

$linkCmd = @(
    'link.exe', '/nologo', '/SUBSYSTEM:WINDOWS', '/OPT:REF', '/OPT:ICF',
    "`"$objOut`"", "`"$resOut`"",
    "/OUT:`"$wrappedOut`"",
    'kernel32.lib', 'user32.lib', 'gdi32.lib', 'comctl32.lib', 'comdlg32.lib', 'advapi32.lib',
    'shell32.lib', 'winhttp.lib', 'wintrust.lib', 'crypt32.lib', 'bcrypt.lib',
    'dwmapi.lib', 'ole32.lib'
) -join ' '

$batchPath = Join-Path $workDir 'build-bootstrapper.cmd'
$batchContent = @"
@echo off
call "$vcvars" >nul
if errorlevel 1 exit /b %errorlevel%
$rcCmd
if errorlevel 1 exit /b %errorlevel%
$clCmd
if errorlevel 1 exit /b %errorlevel%
$linkCmd
exit /b %errorlevel%
"@
[System.IO.File]::WriteAllText($batchPath, $batchContent, [System.Text.Encoding]::Default)

$output = & cmd.exe /d /c "`"$batchPath`"" 2>&1
if ($LASTEXITCODE -ne 0) {
    $output | Out-String | Write-Error
    throw "NativeBootstrapper build failed with exit code $LASTEXITCODE."
}

# Verify embedded resource integrity right after linking
& $wrappedOut --bootstrap-verify
if ($LASTEXITCODE -ne 0) {
    throw "NativeBootstrapper self-verification (--bootstrap-verify) failed with exit code $LASTEXITCODE."
}

# Replace published payload cleanly
$backupTmp = "$PayloadExe.wrap.tmp"
Copy-Item -LiteralPath $wrappedOut -Destination $backupTmp -Force
Move-Item -LiteralPath $backupTmp -Destination $PayloadExe -Force
$sizeMb = [Math]::Round((Get-Item -LiteralPath $PayloadExe).Length / 1MB, 2)
Write-Host "NativeBootstrapper: wrapped $PayloadExe ($sizeMb MB, payload sha256=$($shaHex.Substring(0, 16))...)"
