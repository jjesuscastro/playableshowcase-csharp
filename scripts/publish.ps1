param([switch]$CreateArchive, [switch]$CreateSingleExe)

$ErrorActionPreference = 'Stop'

$projectRoot = Split-Path -Parent $PSScriptRoot
$dotenvPath = Join-Path $projectRoot '.env'
if (-not (Test-Path -LiteralPath $dotenvPath)) {
    throw "Dropbox app key configuration is missing. Create $dotenvPath with DROPBOX_APP_KEY=<app key>."
}
$dropboxKeyLine = Get-Content -LiteralPath $dotenvPath | Where-Object { $_ -match '^\s*DROPBOX_APP_KEY\s*=' } | Select-Object -First 1
if (-not $dropboxKeyLine) { throw 'The project .env file must define DROPBOX_APP_KEY.' }
$dropboxAppKey = ($dropboxKeyLine -replace '^\s*DROPBOX_APP_KEY\s*=\s*', '').Trim().Trim('"', "'")
if ([string]::IsNullOrWhiteSpace($dropboxAppKey)) { throw 'DROPBOX_APP_KEY in .env is empty.' }
$packageRoot = Join-Path $projectRoot 'dist\PlayableShowcase'
$appFolder = Join-Path $packageRoot 'app'
$archivePath = Join-Path $projectRoot 'dist\PlayableShowcase-win-x64.zip'
$publishExecutables = @(
    (Join-Path $appFolder 'PlayableShowcase.exe'),
    (Join-Path $projectRoot 'dist\PlayableShowcase.exe')
)
$runningPublishedApps = Get-Process -Name 'PlayableShowcase' -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -and $publishExecutables -contains [System.IO.Path]::GetFullPath($_.Path)
}
if ($runningPublishedApps) {
    $processDetails = ($runningPublishedApps | ForEach-Object { "PID $($_.Id): $($_.Path)" }) -join [Environment]::NewLine
    throw "Close Playable Showcase before publishing; its executable or assemblies are in use.`n$processDetails"
}

New-Item -ItemType Directory -Path $appFolder -Force | Out-Null
dotnet publish (Join-Path $projectRoot 'PlayableRecorder.csproj') `
    -c Release -r win-x64 --self-contained true -p:SatelliteResourceLanguages=en-US -o $appFolder
if ($LASTEXITCODE -ne 0) {
    throw 'dotnet publish failed.'
}
Set-Content -LiteralPath (Join-Path $appFolder 'dropbox-app-key.txt') -Value $dropboxAppKey -NoNewline -Encoding ASCII
$packagedSyncRoots = Join-Path $appFolder 'dropbox-sync-roots.json'
if (Test-Path -LiteralPath $packagedSyncRoots) { Remove-Item -LiteralPath $packagedSyncRoots -Force }

# Keep the Chromium English (United States) language packs and remove other locales.
$localesFolder = Join-Path $appFolder 'locales'
if (Test-Path $localesFolder) {
    Get-ChildItem $localesFolder -File | Where-Object { $_.Name -notmatch '^en-US(?:_|\.pak$)' } |
        Remove-Item -Force
}

# Remove non-English .NET satellite assemblies from the portable folder.
Get-ChildItem $appFolder -Directory | ForEach-Object {
    try { $culture = [System.Globalization.CultureInfo]::GetCultureInfo($_.Name) }
    catch { return }
    if ($culture.TwoLetterISOLanguageName -ne 'en') {
        Remove-Item -LiteralPath $_.FullName -Recurse -Force
    }
}

Copy-Item (Join-Path $PSScriptRoot 'Setup.bat') -Destination $packageRoot -Force

# Older package folders may contain files removed from the release layout.
foreach ($obsoleteFile in @('README.md', 'Start Playable Showcase.lnk', 'Create Shortcut.bat')) {
    $obsoletePath = Join-Path $packageRoot $obsoleteFile
    if (Test-Path -LiteralPath $obsoletePath) {
        Remove-Item -LiteralPath $obsoletePath -Force
    }
}

if ($CreateSingleExe) {
    $singleFileStage = Join-Path $projectRoot 'build\single-file-publish'
    $singleFileExe = Join-Path $projectRoot 'dist\PlayableShowcase.exe'
    New-Item -ItemType Directory -Path $singleFileStage -Force | Out-Null

    dotnet publish (Join-Path $projectRoot 'PlayableRecorder.csproj') `
        -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true `
        -p:IncludeNativeLibrariesForSelfExtract=true -p:SatelliteResourceLanguages=en-US `
        -p:DebugType=None -o $singleFileStage
    if ($LASTEXITCODE -ne 0) {
        throw 'Single-file publish failed.'
    }

    Copy-Item (Join-Path $singleFileStage 'PlayableShowcase.exe') $singleFileExe -Force
    Set-Content -LiteralPath (Join-Path $projectRoot 'dist\dropbox-app-key.txt') -Value $dropboxAppKey -NoNewline -Encoding ASCII
    $singleFileSyncRoots = Join-Path $projectRoot 'dist\dropbox-sync-roots.json'
    if (Test-Path -LiteralPath $singleFileSyncRoots) { Remove-Item -LiteralPath $singleFileSyncRoots -Force }
}

if ($CreateArchive) {
    $archiveItems = @(
        (Join-Path $packageRoot 'app'),
        (Join-Path $packageRoot 'Setup.bat')
    )
    Compress-Archive -Path $archiveItems `
        -DestinationPath $archivePath -CompressionLevel Fastest -Force
}
