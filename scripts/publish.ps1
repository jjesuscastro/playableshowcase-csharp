param([switch]$CreateArchive, [switch]$CreateSingleExe)

$ErrorActionPreference = 'Stop'

$projectRoot = Split-Path -Parent $PSScriptRoot
$packageRoot = Join-Path $projectRoot 'dist\PlayableShowcase'
$appFolder = Join-Path $packageRoot 'app'
$archivePath = Join-Path $projectRoot 'dist\PlayableShowcase-win-x64.zip'

New-Item -ItemType Directory -Path $appFolder -Force | Out-Null
dotnet publish (Join-Path $projectRoot 'PlayableRecorder.csproj') `
    -c Release -r win-x64 --self-contained true -p:SatelliteResourceLanguages=en-US -o $appFolder
if ($LASTEXITCODE -ne 0) {
    throw 'dotnet publish failed.'
}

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

Copy-Item (Join-Path $PSScriptRoot 'Create Shortcut.bat') -Destination $packageRoot -Force

# Older package folders may contain a README from prior builds; keep it out of release archives.
$packageReadme = Join-Path $packageRoot 'README.md'
if (Test-Path -LiteralPath $packageReadme) {
    Remove-Item -LiteralPath $packageReadme -Force
}

. (Join-Path $PSScriptRoot 'New-PortableShortcut.ps1')
New-PortableShortcut -PackageRoot $packageRoot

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
}

if ($CreateArchive) {
    Compress-Archive -Path (Join-Path $packageRoot '*') `
        -DestinationPath $archivePath -CompressionLevel Fastest -Force
}
