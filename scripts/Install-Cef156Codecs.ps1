param([Parameter(Mandatory)][string]$PublishDirectory)

$ErrorActionPreference = 'Stop'

$projectRoot = Split-Path -Parent $PSScriptRoot
$buildCache = Join-Path $projectRoot 'build\cef156-codecs'
$extractDirectory = Join-Path $buildCache 'extract'
$releaseName = 'cef_binary_156.0.31+ge603d97+chromium-156.0.8078.152_windows64_minimal'
$archiveName = "$releaseName.tar.bz2"
$archiveUrl = 'https://github.com/magnetite-browser/magnetite-cef/releases/download/156.0.31-25/cef_binary_156.0.31%2Bge603d97%2Bchromium-156.0.8078.152_windows64_minimal.tar.bz2'
$archiveSha256 = 'D8D23DF7260677C2482CF477C9CB1AAA54335E04BB35565AD481EB4610D7CE50'
$releaseCommit = '7573bf5ad7cd09609bd697feaf143482486f8deb'
$archivePath = Join-Path $buildCache $archiveName
$cefRoot = Join-Path $extractDirectory $releaseName
$libcefPath = Join-Path $cefRoot 'Release\libcef.dll'

function Get-CefArchiveSha256([string]$Path) {
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        return [BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '')
    }
    finally {
        $stream.Dispose()
        $sha256.Dispose()
    }
}

New-Item -ItemType Directory -Path $buildCache -Force | Out-Null
if (-not (Test-Path -LiteralPath $archivePath) -or
    (Get-CefArchiveSha256 $archivePath) -ne $archiveSha256) {
    $downloadPath = "$archivePath.download"
    if (Test-Path -LiteralPath $downloadPath) { Remove-Item -LiteralPath $downloadPath -Force }
    & curl.exe -L --fail --retry 2 --connect-timeout 20 -o $downloadPath $archiveUrl
    if ($LASTEXITCODE -ne 0) { throw 'Unable to download the codec-enabled CEF 156 runtime.' }
    $downloadHash = Get-CefArchiveSha256 $downloadPath
    if ($downloadHash -ne $archiveSha256) {
        Remove-Item -LiteralPath $downloadPath -Force
        throw "CEF runtime checksum mismatch. Expected $archiveSha256, got $downloadHash."
    }
    Move-Item -LiteralPath $downloadPath -Destination $archivePath -Force
}

$runtimeIsReady = Test-Path -LiteralPath $libcefPath
if ($runtimeIsReady) {
    $runtimeVersion = (Get-Item -LiteralPath $libcefPath).VersionInfo.ProductVersion
    $runtimeIsReady = $runtimeVersion -eq '156.0.31+ge603d97+chromium-156.0.8078.152'
}
if (-not $runtimeIsReady) {
    New-Item -ItemType Directory -Path $extractDirectory -Force | Out-Null
    & tar.exe -xjf $archivePath -C $extractDirectory
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $libcefPath)) {
        throw 'Unable to extract the codec-enabled CEF 156 runtime.'
    }
}

$publishPath = (Resolve-Path -LiteralPath $PublishDirectory).Path
$releaseDirectory = Join-Path $cefRoot 'Release'
Get-ChildItem -LiteralPath $releaseDirectory -File |
    Where-Object { $_.Extension -in @('.dll', '.bin', '.json') } |
    Copy-Item -Destination $publishPath -Force
Get-ChildItem -LiteralPath (Join-Path $cefRoot 'Resources') -File |
    Copy-Item -Destination $publishPath -Force
$publishLocales = Join-Path $publishPath 'locales'
New-Item -ItemType Directory -Path $publishLocales -Force | Out-Null
Get-ChildItem -LiteralPath (Join-Path $cefRoot 'Resources\locales') -File |
    Copy-Item -Destination $publishLocales -Force

Copy-Item -LiteralPath (Join-Path $cefRoot 'LICENSE.txt') `
    -Destination (Join-Path $publishPath 'CEF-LICENSE.txt') -Force
$licenseUrl = "https://raw.githubusercontent.com/magnetite-browser/magnetite-cef/$releaseCommit/magnetite/LICENSE"
Invoke-WebRequest -Uri $licenseUrl -OutFile (Join-Path $publishPath 'LICENSE-Magnetite-CEF.txt')
@"
Codec-enabled CEF runtime for Playable Showcase
CEF: 156.0.31+ge603d97+chromium-156.0.8078.152
CEF source build: https://github.com/magnetite-browser/magnetite-cef/releases/tag/156.0.31-25
Source commit: $releaseCommit
Build flags: ffmpeg_branding="Chrome"; proprietary_codecs=true
Archive SHA-256: $archiveSha256
CEF license: CEF-LICENSE.txt
Magnetite CEF license and source: LICENSE-Magnetite-CEF.txt; https://github.com/magnetite-browser/magnetite-cef/tree/$releaseCommit
"@ | Set-Content -LiteralPath (Join-Path $publishPath 'CEF-CODEC-INFO.txt') -Encoding UTF8
