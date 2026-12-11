param(
    [string]$OutputDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\cdn-bundle'),
    [switch]$SkipExistingDownloads
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$repoRoot = Split-Path -Parent $PSScriptRoot
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

function Get-FileSha256Lower([string]$Path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $fs = [System.IO.File]::OpenRead($Path)
    try {
        return ([System.BitConverter]::ToString($sha.ComputeHash($fs)) -replace '-', '').ToLowerInvariant()
    } finally {
        $fs.Dispose()
        $sha.Dispose()
    }
}

function Assert-ValidAuthenticode([string]$Path, [string]$RequiredPublisherFragment) {
    $sig = Get-AuthenticodeSignature -LiteralPath $Path
    if ($sig.Status -ne 'Valid') {
        throw "Authenticode check failed for $(Split-Path -Leaf $Path): $($sig.Status) ($($sig.StatusMessage))"
    }
    if ($RequiredPublisherFragment -and ($sig.SignerCertificate.Subject -notlike "*$RequiredPublisherFragment*")) {
        throw "Unexpected publisher for $(Split-Path -Leaf $Path): $($sig.SignerCertificate.Subject)"
    }
    return $sig.SignerCertificate.Subject
}

# 1. .NET 8 Desktop Runtime (x64)
$dotnetExisting = Get-ChildItem -LiteralPath $OutputDir -Filter 'windowsdesktop-runtime-8.*-win-x64.exe' -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -First 1
if (-not ($SkipExistingDownloads -and $dotnetExisting)) {
    Write-Host 'Resolving latest .NET 8 Desktop Runtime (win-x64)...'
    $req = [System.Net.HttpWebRequest]::Create('https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe')
    $req.Method = 'HEAD'
    $req.AllowAutoRedirect = $true
    $resp = $req.GetResponse()
    $dotnetUrl = $resp.ResponseUri.AbsoluteUri
    $dotnetFileName = [System.IO.Path]::GetFileName($resp.ResponseUri.AbsolutePath)
    $resp.Close()
    $dotnetPath = Join-Path $OutputDir $dotnetFileName
    if (-not (Test-Path -LiteralPath $dotnetPath -PathType Leaf)) {
        Write-Host "Downloading $dotnetUrl ..."
        Invoke-WebRequest -Uri $dotnetUrl -OutFile $dotnetPath
    }
} else {
    $dotnetPath = $dotnetExisting.FullName
}
$dotnetSigner = Assert-ValidAuthenticode $dotnetPath 'Microsoft Corporation'
$dotnetVer = if ([System.IO.Path]::GetFileName($dotnetPath) -match 'windowsdesktop-runtime-(8\.\d+\.\d+)-win-x64\.exe') { $Matches[1] } else { '8.0' }

# 2. vadimgrn/usbip-win2 x64
$usbipExisting = Get-ChildItem -LiteralPath $OutputDir -Filter 'USBip-*-x64.exe' -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -First 1
if (-not ($SkipExistingDownloads -and $usbipExisting)) {
    Write-Host 'Resolving latest vadimgrn/usbip-win2 release...'
    $release = Invoke-RestMethod 'https://api.github.com/repos/vadimgrn/usbip-win2/releases/latest' -Headers @{ Accept = 'application/vnd.github+json'; 'User-Agent' = 'EmbedDesk-Bundle/1.0' }
    $asset = $release.assets | Where-Object { $_.name -match '^USBip-.*-x64\.exe$' } | Select-Object -First 1
    if (-not $asset) { throw 'Could not locate x64 asset in usbip-win2 release.' }
    $usbipPath = Join-Path $OutputDir $asset.name
    if (-not (Test-Path -LiteralPath $usbipPath -PathType Leaf)) {
        Write-Host "Downloading $($asset.browser_download_url) ..."
        Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $usbipPath
    }
} else {
    $usbipPath = $usbipExisting.FullName
}
$usbipSigner = Assert-ValidAuthenticode $usbipPath $null
$usbipVer = if ([System.IO.Path]::GetFileName($usbipPath) -match 'USBip-([0-9.]+)-x64\.exe') { $Matches[1] } else { 'latest' }

# 3. Microsoft Edge WebView2 Evergreen Standalone x64
$wv2Path = Join-Path $OutputDir 'MicrosoftEdgeWebView2RuntimeInstallerX64.exe'
$wv2Ready = Test-Path -LiteralPath $wv2Path -PathType Leaf
if (-not $wv2Ready -and -not $SkipExistingDownloads) {
    try {
        Write-Host 'Downloading Microsoft Edge WebView2 Evergreen Standalone x64...'
        Invoke-WebRequest -Uri 'https://go.microsoft.com/fwlink/?linkid=2124701' -OutFile $wv2Path -TimeoutSec 20
        $wv2Ready = Test-Path -LiteralPath $wv2Path -PathType Leaf
    } catch {
        if (Test-Path -LiteralPath $wv2Path) { Remove-Item -LiteralPath $wv2Path -Force }
        Write-Warning "Could not download MicrosoftEdgeWebView2RuntimeInstallerX64.exe on this network ($($_.Exception.Message))."
    }
}

$wv2Entry = if ($wv2Ready) {
    $wv2Signer = Assert-ValidAuthenticode $wv2Path 'Microsoft Corporation'
    $wv2Info = Get-Item -LiteralPath $wv2Path
    [ordered]@{
        version  = $wv2Info.VersionInfo.FileVersion
        fileName = $wv2Info.Name
        size     = $wv2Info.Length
        sha256   = Get-FileSha256Lower $wv2Path
        signer   = $wv2Signer
        url      = $wv2Info.Name
    }
} else {
    [ordered]@{
        fileName = 'MicrosoftEdgeWebView2RuntimeInstallerX64.exe'
        status   = 'pending-upload'
    }
}

# Include BSD-2-Clause notice alongside usbip-win2 installer
$licenseSrc = Join-Path $repoRoot 'docs\third-party\usbip-win2-BSD-2-Clause.txt'
if (Test-Path -LiteralPath $licenseSrc -PathType Leaf) {
    Copy-Item -LiteralPath $licenseSrc -Destination (Join-Path $OutputDir 'usbip-win2-BSD-2-Clause.txt') -Force
}

$dotnetInfo = Get-Item -LiteralPath $dotnetPath
$usbipInfo = Get-Item -LiteralPath $usbipPath

$manifest = [ordered]@{
    schemaVersion  = 1
    generatedAtUtc = (Get-Date).ToUniversalTime().ToString('o')
    dotnet8        = [ordered]@{
        version  = $dotnetVer
        fileName = $dotnetInfo.Name
        size     = $dotnetInfo.Length
        sha256   = Get-FileSha256Lower $dotnetPath
        signer   = $dotnetSigner
        url      = $dotnetInfo.Name
    }
    usbipWin2      = [ordered]@{
        version  = $usbipVer
        fileName = $usbipInfo.Name
        size     = $usbipInfo.Length
        sha256   = Get-FileSha256Lower $usbipPath
        signer   = $usbipSigner
        license  = 'BSD-2-Clause'
        source   = 'https://github.com/vadimgrn/usbip-win2/releases'
        url      = $usbipInfo.Name
    }
    webview2       = $wv2Entry
}

$manifestPath = Join-Path $OutputDir 'manifest.json'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 4), $utf8NoBom)

Write-Host "`nCDN bundle (relative-path manifest) ready in: $OutputDir"
Get-ChildItem -LiteralPath $OutputDir -File | Format-Table Name, Length
