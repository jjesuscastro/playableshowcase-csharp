@echo off
setlocal
set "APP_EXE=%~dp0app\PlayableShowcase.exe"
set "SHORTCUT=%~dp0Start Playable Showcase.lnk"
if not exist "%APP_EXE%" (
    echo Could not find PlayableShowcase.exe in the app folder.
    pause
    exit /b 1
)
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; $shell=New-Object -ComObject WScript.Shell; $shortcut=$shell.CreateShortcut($env:SHORTCUT); $shortcut.TargetPath=$env:APP_EXE; $shortcut.WorkingDirectory=Split-Path -Parent $env:APP_EXE; $shortcut.Description='Start Playable Showcase'; $shortcut.IconLocation=$env:APP_EXE+',0'; $shortcut.Save(); Write-Host 'Shortcut created successfully.' -ForegroundColor Green"
if errorlevel 1 (
    echo.
    echo Shortcut creation failed. See the error above.
    pause
    exit /b 1
)
echo.
pause
