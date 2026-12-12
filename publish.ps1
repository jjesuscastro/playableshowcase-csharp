param([switch]$CreateArchive)

$ErrorActionPreference = 'Stop'

$packageRoot = Join-Path $PSScriptRoot 'dist\PlayableRecorder-portable'
$appFolder = Join-Path $packageRoot 'app'
$archivePath = Join-Path $PSScriptRoot 'dist\PlayableRecorder-win-x64.zip'

New-Item -ItemType Directory -Path $appFolder -Force | Out-Null
dotnet publish (Join-Path $PSScriptRoot 'PlayableRecorder.csproj') `
    -c Release -r win-x64 --self-contained true -o $appFolder
if ($LASTEXITCODE -ne 0) {
    throw 'dotnet publish failed.'
}

$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut((Join-Path $packageRoot 'Start PlayableRecorder.lnk'))
$shortcut.TargetPath = Join-Path $appFolder 'PlayableRecorder.exe'
$shortcut.WorkingDirectory = $appFolder
$shortcut.Description = 'Launch Playable Recorder'
$shortcut.Save()
Copy-Item (Join-Path $PSScriptRoot 'README.md') -Destination $packageRoot -Force

if ($CreateArchive) {
    Compress-Archive -Path (Join-Path $packageRoot '*') `
        -DestinationPath $archivePath -CompressionLevel Fastest -Force
}
