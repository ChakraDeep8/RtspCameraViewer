<#
.SYNOPSIS
    Publishes RTSP Camera Viewer and compiles the one-click installer.

.DESCRIPTION
    Produces dist\RtspCameraViewer-Setup-v<version>.exe from a clean self-contained win-x64
    publish. Self-contained means the machine it installs on needs neither .NET nor VLC.

.PARAMETER Version
    Version stamped into the installer, its filename and Add/Remove Programs, e.g. 1.4.0.

.PARAMETER SkipPublish
    Reuse whatever is already in publish\ instead of rebuilding it. For iterating on the
    installer script itself, where re-publishing 300 MB each time is just waiting.

.EXAMPLE
    .\installer\build-installer.ps1 -Version 1.4.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,

    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'

$repoRoot   = Split-Path -Parent $PSScriptRoot
$project    = Join-Path $repoRoot 'RtspCameraViewer\RtspCameraViewer.csproj'
$publishDir = Join-Path $repoRoot 'publish'
$distDir    = Join-Path $repoRoot 'dist'
$issFile    = Join-Path $PSScriptRoot 'RtspCameraViewer.iss'

# Inno Setup installs per-user by default (winget), per-machine when installed by hand, so look
# in both rather than hard-coding one and failing on the other machine.
$isccCandidates = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    throw "Inno Setup 6 not found. Install it with:  winget install --id JRSoftware.InnoSetup"
}

if (-not $SkipPublish) {
    Write-Host "Publishing $Version (self-contained win-x64)..." -ForegroundColor Cyan

    # A stale publish folder is how a removed file survives into the next installer, so this is a
    # clean build rather than a copy over the top.
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

    & dotnet publish $project -c Release -r win-x64 --self-contained true `
        -p:Version=$Version -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

    # LibVLC ships both architectures; the 32-bit half is ~100 MB that an x64-only build can
    # never load.
    $x86 = Join-Path $publishDir 'libvlc\win-x86'
    if (Test-Path $x86) { Remove-Item $x86 -Recurse -Force }
}

# YouTube extraction needs both yt-dlp and a JavaScript runtime. Pin the official Windows
# releases and verify them before adding them to the self-contained installer.
$toolCache = Join-Path $PSScriptRoot 'tools-cache'
New-Item -ItemType Directory -Force -Path $toolCache | Out-Null

function Get-VerifiedAsset([string]$name, [string]$url, [string]$sha256) {
    $path = Join-Path $toolCache $name
    if (-not (Test-Path $path)) {
        Write-Host "Downloading $name..." -ForegroundColor Cyan
        Invoke-WebRequest -Uri $url -OutFile $path
    }
    $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    if ($actual -ne $sha256) { throw "SHA-256 mismatch for $name. Remove the cached file and rebuild." }
    return $path
}

$ytDlp = Get-VerifiedAsset 'yt-dlp.exe' `
    'https://github.com/yt-dlp/yt-dlp/releases/download/2026.11.23/yt-dlp.exe' `
    '622ED48023CAC1DAA52A3BF3A6AC38F03514DE214B5F0FA069389FD0F6D17E5C'
$denoZip = Get-VerifiedAsset 'deno-x86_64-pc-windows-msvc.zip' `
    'https://github.com/denoland/deno/releases/download/v2.9.8/deno-x86_64-pc-windows-msvc.zip' `
    'CBA84B26E0DF5AE7F74FC66B86A95B866872A86292EBD84FA1E959927EDD93BF'
$deno = Join-Path $toolCache 'deno.exe'
if (-not (Test-Path $deno)) { Expand-Archive -LiteralPath $denoZip -DestinationPath $toolCache }
if ((Get-FileHash -LiteralPath $deno -Algorithm SHA256).Hash -ne
    '924397800533D3EB0ED0C889B20AD70E18B970D93ACD8135BC043F425E528266') {
    throw 'SHA-256 mismatch for deno.exe. Remove the cached file and rebuild.'
}

$ytLicense = Get-VerifiedAsset 'yt-dlp-LICENSE' `
    'https://raw.githubusercontent.com/yt-dlp/yt-dlp/2026.11.23/LICENSE' `
    '7E12E5DF4BAE12CB21581BA157CED20E1986A0508DD10D0E8A4AB9A4CF94E85C'
$ytThirdParty = Get-VerifiedAsset 'yt-dlp-THIRD_PARTY_LICENSES.txt' `
    'https://raw.githubusercontent.com/yt-dlp/yt-dlp/2026.11.23/THIRD_PARTY_LICENSES.txt' `
    '510233B06AB5222B087D3384AC82EE3F369FDE9991FB71E08175D88B72383584'
$denoLicense = Get-VerifiedAsset 'deno-LICENSE.md' `
    'https://raw.githubusercontent.com/denoland/deno/v2.9.8/LICENSE.md' `
    'F62497FFFECC0852960C8D3E6934B9DB86D16396E9B604072E923892CAE3A588'

$toolsDir = Join-Path $publishDir 'tools'
New-Item -ItemType Directory -Force -Path $toolsDir | Out-Null
Copy-Item $ytDlp, $deno, $ytLicense, $ytThirdParty, $denoLicense -Destination $toolsDir -Force

# A local seed (cameras.seed.json beside this script) is copied into the payload so a private
# build installs with the camera list already in place. It is gitignored and never in the repo.
# Bundling it puts real RTSP URLs and credentials inside the setup.exe, so an installer built
# this way is for internal machines only - hence the warning rather than silence.
$seed = Join-Path $PSScriptRoot 'cameras.seed.json'
if (Test-Path $seed) {
    Copy-Item $seed (Join-Path $publishDir 'cameras.seed.json') -Force
    Write-Host ""
    Write-Host "  Bundling cameras.seed.json - this installer carries real camera URLs and" -ForegroundColor Yellow
    Write-Host "  credentials. Do not publish it. Build without the seed for anything shared." -ForegroundColor Yellow
    Write-Host ""
} else {
    Write-Host "No cameras.seed.json - building a clean installer (starts with an empty list)." -ForegroundColor DarkGray
}

$exe = Join-Path $publishDir 'RtspCameraViewer.exe'
if (-not (Test-Path $exe)) { throw "No published app at $exe - run without -SkipPublish." }

$plugins = Join-Path $publishDir 'libvlc\win-x64\plugins'
if (-not (Test-Path $plugins)) {
    # Worth failing loudly: without the plugin tree the app installs and starts, then fails on
    # every single camera, which looks like a broken build rather than a broken installer.
    throw "LibVLC plugins missing from $plugins - the installer would produce an app that cannot decode."
}

New-Item -ItemType Directory -Force -Path $distDir | Out-Null

Write-Host "Compiling installer..." -ForegroundColor Cyan
& $iscc "/DAppVersion=$Version" "/DPublishDir=$publishDir" $issFile
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

$setup = Join-Path $distDir "RtspCameraViewer-Setup-v$Version.exe"
$sizeMb = [math]::Round((Get-Item $setup).Length / 1MB, 1)
Write-Host ""
Write-Host "Installer ready: $setup ($sizeMb MB)" -ForegroundColor Green
