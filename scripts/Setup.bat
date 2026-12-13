@echo off
setlocal
set "APP_EXE=%~dp0app\PlayableShowcase.exe"
set "APP_FOLDER=%~dp0app"
set "SHORTCUT=%~dp0Start Playable Showcase.lnk"

if not exist "%APP_EXE%" (
    echo Playable Showcase was not found.
    echo Extract the ZIP first, then run Setup.bat from the extracted folder.
    pause
    exit /b 1
)

powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; $shell=New-Object -ComObject WScript.Shell; $shortcut=$shell.CreateShortcut($env:SHORTCUT); $shortcut.TargetPath=$env:APP_EXE; $shortcut.WorkingDirectory=$env:APP_FOLDER; $shortcut.Description='Start Playable Showcase'; $shortcut.IconLocation=$env:APP_EXE+',0'; $shortcut.Save(); Write-Host 'Shortcut created successfully.' -ForegroundColor Green"
if errorlevel 1 (
    echo.
    echo Could not create the shortcut. Playable Showcase was not started.
    pause
    exit /b 1
)

start "" /D "%APP_FOLDER%" "%APP_EXE%"
