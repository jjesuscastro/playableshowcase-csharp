param([Parameter(Mandatory = $true)][string]$JobPath)

$ErrorActionPreference = 'Stop'
$job = Get-Content -LiteralPath $JobPath -Raw | ConvertFrom-Json
$stageRoot = $null
$backupPath = $null
$newProcess = $null
$targetExecutable = $null
$installChanged = $false
$parentStopped = $false
$updateStep = 'Reading the update job'

try {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class UpdateWindowDrag
{
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

    public static void BeginDrag(IntPtr handle)
    {
        ReleaseCapture();
        SendMessage(handle, 0x00A1, new IntPtr(2), IntPtr.Zero);
    }
}
'@
    $script:updateForm = New-Object System.Windows.Forms.Form
    $script:updateForm.Text = 'Playable Showcase Update'
    $script:updateForm.StartPosition = 'CenterScreen'
    $script:updateForm.FormBorderStyle = 'None'
    $script:updateForm.ClientSize = New-Object System.Drawing.Size(480, 158)
    $script:updateForm.BackColor = [System.Drawing.Color]::FromArgb(23, 26, 35)
    $script:updateForm.ShowInTaskbar = $true
    $script:updateForm.TopMost = $false

    $script:updateHeader = New-Object System.Windows.Forms.Panel
    $script:updateHeader.Location = New-Object System.Drawing.Point(0, 0)
    $script:updateHeader.Size = New-Object System.Drawing.Size(480, 34)
    $script:updateHeader.BackColor = [System.Drawing.Color]::FromArgb(29, 32, 43)
    $script:updateForm.Controls.Add($script:updateHeader)

    $script:updateAccent = New-Object System.Windows.Forms.Panel
    $script:updateAccent.Location = New-Object System.Drawing.Point(0, 0)
    $script:updateAccent.Size = New-Object System.Drawing.Size(480, 3)
    $script:updateAccent.BackColor = [System.Drawing.Color]::FromArgb(139, 107, 255)
    $script:updateHeader.Controls.Add($script:updateAccent)

    $script:updateBrand = New-Object System.Windows.Forms.Label
    $script:updateBrand.Location = New-Object System.Drawing.Point(20, 9)
    $script:updateBrand.Size = New-Object System.Drawing.Size(330, 18)
    $script:updateBrand.Font = New-Object System.Drawing.Font('Segoe UI', 9, [System.Drawing.FontStyle]::Bold)
    $script:updateBrand.ForeColor = [System.Drawing.Color]::FromArgb(241, 242, 246)
    $script:updateBrand.Text = 'PLAYABLE SHOWCASE'
    $script:updateHeader.Controls.Add($script:updateBrand)

    $script:updateHeaderTag = New-Object System.Windows.Forms.Label
    $script:updateHeaderTag.Location = New-Object System.Drawing.Point(386, 10)
    $script:updateHeaderTag.Size = New-Object System.Drawing.Size(74, 16)
    $script:updateHeaderTag.Font = New-Object System.Drawing.Font('Segoe UI', 8, [System.Drawing.FontStyle]::Bold)
    $script:updateHeaderTag.ForeColor = [System.Drawing.Color]::FromArgb(183, 161, 255)
    $script:updateHeaderTag.TextAlign = 'MiddleRight'
    $script:updateHeaderTag.Text = 'UPDATER'
    $script:updateHeader.Controls.Add($script:updateHeaderTag)

    $script:updateDragHandler = {
        if ($_.Button -eq [System.Windows.Forms.MouseButtons]::Left) {
            [UpdateWindowDrag]::BeginDrag($script:updateForm.Handle)
        }
    }
    $script:updateHeader.Add_MouseDown($script:updateDragHandler)
    $script:updateBrand.Add_MouseDown($script:updateDragHandler)
    $script:updateHeaderTag.Add_MouseDown($script:updateDragHandler)

    $script:updateHeadline = New-Object System.Windows.Forms.Label
    $script:updateHeadline.Location = New-Object System.Drawing.Point(20, 38)
    $script:updateHeadline.Size = New-Object System.Drawing.Size(440, 25)
    $script:updateHeadline.Font = New-Object System.Drawing.Font('Segoe UI', 12, [System.Drawing.FontStyle]::Bold)
    $script:updateHeadline.ForeColor = [System.Drawing.Color]::FromArgb(241, 242, 246)
    $script:updateHeadline.Text = 'Preparing update...'
    $script:updateForm.Controls.Add($script:updateHeadline)

    $script:updateDetail = New-Object System.Windows.Forms.Label
    $script:updateDetail.Location = New-Object System.Drawing.Point(20, 72)
    $script:updateDetail.Size = New-Object System.Drawing.Size(370, 22)
    $script:updateDetail.Font = New-Object System.Drawing.Font('Segoe UI', 9)
    $script:updateDetail.ForeColor = [System.Drawing.Color]::FromArgb(166, 170, 183)
    $script:updateDetail.Text = 'Playable Showcase will restart when the update is ready.'
    $script:updateForm.Controls.Add($script:updateDetail)

    $script:updatePercent = New-Object System.Windows.Forms.Label
    $script:updatePercent.Location = New-Object System.Drawing.Point(400, 72)
    $script:updatePercent.Size = New-Object System.Drawing.Size(60, 22)
    $script:updatePercent.Font = New-Object System.Drawing.Font('Segoe UI', 9, [System.Drawing.FontStyle]::Bold)
    $script:updatePercent.ForeColor = [System.Drawing.Color]::FromArgb(183, 161, 255)
    $script:updatePercent.TextAlign = 'MiddleRight'
    $script:updatePercent.Text = '0%'
    $script:updateForm.Controls.Add($script:updatePercent)

    $script:updateProgressTrack = New-Object System.Windows.Forms.Panel
    $script:updateProgressTrack.Location = New-Object System.Drawing.Point(20, 110)
    $script:updateProgressTrack.Size = New-Object System.Drawing.Size(440, 12)
    $script:updateProgressTrack.BackColor = [System.Drawing.Color]::FromArgb(48, 54, 70)
    $script:updateForm.Controls.Add($script:updateProgressTrack)

    $script:updateProgressFill = New-Object System.Windows.Forms.Panel
    $script:updateProgressFill.Location = New-Object System.Drawing.Point(0, 0)
    $script:updateProgressFill.Size = New-Object System.Drawing.Size(0, 12)
    $script:updateProgressFill.BackColor = [System.Drawing.Color]::FromArgb(139, 107, 255)
    $script:updateProgressTrack.Controls.Add($script:updateProgressFill)
    $script:progressPercent = 0
    $script:updateForm.Show()
    [System.Windows.Forms.Application]::DoEvents()
} catch {
    $script:updateForm = $null
}

function Update-InstallerUi([string]$Headline, [string]$Detail) {
    if ($script:updateForm -and -not $script:updateForm.IsDisposed) {
        $script:updateHeadline.Text = $Headline
        $script:updateDetail.Text = $Detail
        $script:updateForm.Refresh()
    }
}

function Set-UpdateProgress([int]$Percent, [string]$Headline, [string]$Detail) {
    if ($script:updateForm -and -not $script:updateForm.IsDisposed) {
        $script:progressPercent = [Math]::Max(0, [Math]::Min(100, $Percent))
        $script:updateHeadline.Text = $Headline
        $script:updateDetail.Text = $Detail
        $script:updatePercent.Text = "$($script:progressPercent)%"
        $script:updateProgressFill.Width = [int]($script:updateProgressTrack.ClientSize.Width * $script:progressPercent / 100)
        $script:updateForm.Refresh()
        [System.Windows.Forms.Application]::DoEvents()
    }
}

function Wait-WithUi([int]$Milliseconds) {
    if ($script:updateForm -and -not $script:updateForm.IsDisposed) {
        [System.Windows.Forms.Application]::DoEvents()
    }
    Start-Sleep -Milliseconds $Milliseconds
    if ($script:updateForm -and -not $script:updateForm.IsDisposed) {
        [System.Windows.Forms.Application]::DoEvents()
    }
}

function Get-FileSha256WithProgress([string]$Path, [int]$StartPercent, [int]$EndPercent, [string]$Headline) {
    $file = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read,
        [System.IO.FileShare]::Read -bor [System.IO.FileShare]::Delete)
    $hash = [System.Security.Cryptography.IncrementalHash]::CreateHash([System.Security.Cryptography.HashAlgorithmName]::SHA256)
    try {
        $buffer = New-Object byte[] (1024 * 1024)
        $total = [long]$file.Length
        $received = [long]0
        $lastPercent = -1
        while (($count = $file.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $hash.AppendData($buffer, 0, $count)
            $received += $count
            $percent = if ($total -gt 0) {
                $StartPercent + [int][Math]::Floor(($received / [double]$total) * ($EndPercent - $StartPercent))
            } else { $EndPercent }
            if ($percent -ne $lastPercent) {
                Set-UpdateProgress $percent $Headline "Verifying file ($([Math]::Min(100, [int](100 * $received / [Math]::Max(1, $total))))%)..."
                $lastPercent = $percent
            }
        }
        Set-UpdateProgress $EndPercent $Headline 'Verification complete.'
        return [System.BitConverter]::ToString($hash.GetHashAndReset()).Replace('-', '')
    } finally {
        $hash.Dispose()
        $file.Dispose()
    }
}

function Copy-FileWithProgress([string]$Source, [string]$Destination, [int]$StartPercent, [int]$EndPercent) {
    $inputFile = [System.IO.File]::Open($Source, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
    $outputFile = $null
    try {
        $outputFile = [System.IO.File]::Open($Destination, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        $buffer = New-Object byte[] (1024 * 1024)
        $total = [long]$inputFile.Length
        $copied = [long]0
        $lastPercent = -1
        while (($count = $inputFile.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $outputFile.Write($buffer, 0, $count)
            $copied += $count
            $percent = if ($total -gt 0) {
                $StartPercent + [int][Math]::Floor(($copied / [double]$total) * ($EndPercent - $StartPercent))
            } else { $EndPercent }
            if ($percent -ne $lastPercent) {
                $readPercent = [Math]::Min(100, [int](100 * $copied / [Math]::Max(1, $total)))
                Set-UpdateProgress $percent 'Preparing update files' "Copying the new executable ($readPercent%)..."
                $lastPercent = $percent
            }
        }
        $outputFile.Flush()
        Set-UpdateProgress $EndPercent 'Preparing update files' 'Executable copy complete.'
    } finally {
        if ($outputFile) { $outputFile.Dispose() }
        $inputFile.Dispose()
    }
}

function Expand-ArchiveWithProgress([string]$ArchivePath, [string]$DestinationPath, [int]$StartPercent, [int]$EndPercent) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        $root = [System.IO.Path]::GetFullPath($DestinationPath).TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
        $entries = @($archive.Entries)
        $total = [long]0
        foreach ($entry in $entries) {
            if (-not [string]::IsNullOrEmpty($entry.Name)) { $total += [long]$entry.Length }
        }

        $extracted = [long]0
        $lastPercent = -1
        $buffer = New-Object byte[] (1024 * 1024)
        foreach ($entry in $entries) {
            $relativePath = $entry.FullName.Replace('/', [System.IO.Path]::DirectorySeparatorChar)
            if ([string]::IsNullOrWhiteSpace($relativePath)) { continue }
            $destination = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($DestinationPath, $relativePath))
            if (-not $destination.StartsWith($root, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw 'The update archive contains an unsafe file path.'
            }

            if ([string]::IsNullOrEmpty($entry.Name)) {
                New-Item -ItemType Directory -Path $destination -Force | Out-Null
                continue
            }

            $parentDirectory = [System.IO.Path]::GetDirectoryName($destination)
            New-Item -ItemType Directory -Path $parentDirectory -Force | Out-Null
            $entryStream = $entry.Open()
            $outputFile = $null
            try {
                $outputFile = [System.IO.File]::Open($destination, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
                while (($count = $entryStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                    $outputFile.Write($buffer, 0, $count)
                    $extracted += $count
                    $percent = if ($total -gt 0) {
                        $StartPercent + [int][Math]::Floor(($extracted / [double]$total) * ($EndPercent - $StartPercent))
                    } else { $EndPercent }
                    if ($percent -ne $lastPercent) {
                        $fileName = $entry.Name
                        if ($fileName.Length -gt 44) { $fileName = $fileName.Substring(0, 41) + '...' }
                        $readPercent = [Math]::Min(100, [int](100 * $extracted / [Math]::Max(1, $total)))
                        Set-UpdateProgress $percent 'Preparing update files' "Extracting $fileName ($readPercent%)..."
                        $lastPercent = $percent
                    }
                }
                $outputFile.Flush()
            } finally {
                if ($outputFile) { $outputFile.Dispose() }
                $entryStream.Dispose()
            }
        }
        Set-UpdateProgress $EndPercent 'Preparing update files' 'Extraction complete.'
    } finally {
        $archive.Dispose()
    }
}

function Write-UpdateError([string]$Message) {
    try {
        $parent = Split-Path -Parent $job.ErrorPath
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
        [System.IO.File]::WriteAllText($job.ErrorPath, $Message)
    } catch { }
}

function Move-ItemWithRetry([string]$Source, [string]$Destination) {
    $lastError = $null
    for ($attempt = 1; $attempt -le 60; $attempt++) {
        try {
            Move-Item -LiteralPath $Source -Destination $Destination -ErrorAction Stop
            return
        } catch {
            $lastError = $_.Exception.Message
            if ($attempt -lt 60) { Wait-WithUi -Milliseconds 1000 }
        }
    }
    throw "Windows kept the app files in use for 60 seconds. Close any Playable Showcase windows and try again. Details: $lastError"
}

function Wait-ForInstallProcessesToExit([string]$InstallTarget, [string]$Mode) {
    if ($Mode -eq 'portable') {
        $processPath = [System.IO.Path]::GetFullPath((Join-Path $InstallTarget 'app')) + [System.IO.Path]::DirectorySeparatorChar
    } else {
        $processPath = [System.IO.Path]::GetFullPath($InstallTarget)
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(120)
    do {
        $active = @(Get-CimInstance -ClassName Win32_Process |
            Where-Object {
                if (-not $_.ExecutablePath) { return $false }
                $runningPath = [System.IO.Path]::GetFullPath($_.ExecutablePath)
                if ($Mode -eq 'portable') {
                    $runningPath.StartsWith($processPath, [StringComparison]::OrdinalIgnoreCase)
                } else {
                    $runningPath.Equals($processPath, [StringComparison]::OrdinalIgnoreCase)
                }
            })
        if ($active.Count -eq 0) { return }
        Wait-WithUi -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $deadline)

    $processDetails = ($active | ForEach-Object { "$($_.Name) (PID $($_.ProcessId), $($_.ExecutablePath))" }) -join '; '
    throw "Processes are still using the app files: $processDetails. Close all copies and try again."
}

try {
    $updateStep = 'Validating the downloaded update'
    if ($job.Mode -eq 'portable') {
        $targetExecutable = Join-Path $job.InstallTarget 'app\PlayableShowcase.exe'
        $originalExecutable = $targetExecutable
    } elseif ($job.Mode -eq 'single-file') {
        $targetExecutable = $job.InstallTarget
        $originalExecutable = $targetExecutable
    }

    Update-InstallerUi 'Verifying the update' 'Checking the downloaded package...'
    $stagedHash = Get-FileSha256WithProgress -Path $job.StagedPackage -StartPercent 0 -EndPercent 8 -Headline 'Verifying the update'
    if ($stagedHash -ne $job.Sha256) {
        throw 'The staged update checksum changed. Check for updates again.'
    }

    $updateStep = 'Waiting for Playable Showcase to close'
    Set-UpdateProgress 8 'Closing Playable Showcase' 'Waiting for the app to close...'
    Update-InstallerUi 'Closing Playable Showcase' 'Saving work and shutting down the browser engine...'
    $parent = Get-Process -Id $job.ParentProcessId -ErrorAction SilentlyContinue
    if ($null -ne $parent) {
        $isOriginalParent = $false
        try {
            $isOriginalParent = $parent.StartTime.ToUniversalTime().Ticks -eq [long]$job.ParentProcessStartTimeUtcTicks
        } catch { }
        if ($isOriginalParent) {
            $parentDeadline = [DateTime]::UtcNow.AddSeconds(120)
            while (-not $parent.HasExited -and [DateTime]::UtcNow -lt $parentDeadline) {
                Wait-WithUi -Milliseconds 200
            }
            if (-not $parent.HasExited) { throw 'Playable Showcase did not close. The update was cancelled.' }
        }
    }
    $parentStopped = $true

    $updateStep = 'Waiting for browser processes to release the app files'
    Set-UpdateProgress 8 'Closing browser processes' 'Waiting for Chromium to release the app files...'
    Wait-ForInstallProcessesToExit -InstallTarget $job.InstallTarget -Mode $job.Mode

    Remove-Item -LiteralPath $job.MarkerPath -Force -ErrorAction SilentlyContinue
    if ($job.Mode -eq 'portable') {
        $updateStep = 'Extracting the portable update'
        Set-UpdateProgress 8 'Preparing update files' 'Extracting the new portable version...'
        $installParent = Split-Path -Parent $job.InstallTarget
        $stageRoot = Join-Path $installParent ('.PlayableShowcase-stage-' + [guid]::NewGuid().ToString('N'))
        Expand-ArchiveWithProgress -ArchivePath $job.StagedPackage -DestinationPath $stageRoot -StartPercent 8 -EndPercent 85
        $targetExecutable = Join-Path $stageRoot 'app\PlayableShowcase.exe'
        if (-not (Test-Path -LiteralPath $targetExecutable -PathType Leaf) -or
            -not (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $targetExecutable) 'PlayableShowcase.dll') -PathType Leaf)) {
            throw 'The downloaded archive does not contain a valid portable app.'
        }

        foreach ($launcherFile in @('Start Playable Showcase.lnk', 'Create Shortcut.bat')) {
            $existingLauncher = Join-Path $job.InstallTarget $launcherFile
            $stagedLauncher = Join-Path $stageRoot $launcherFile
            if ((Test-Path -LiteralPath $existingLauncher -PathType Leaf) -and
                ($launcherFile -eq 'Start Playable Showcase.lnk' -or
                    -not (Test-Path -LiteralPath $stagedLauncher -PathType Leaf))) {
                Copy-Item -LiteralPath $existingLauncher -Destination $stagedLauncher -Force
            }
        }

        $backupPath = $job.InstallTarget + '.update-backup'
        if (Test-Path -LiteralPath $backupPath) { throw 'An update backup already exists beside the app.' }
        $updateStep = 'Moving the current portable app out of the way'
        Set-UpdateProgress 88 'Installing the update' 'Replacing the current portable app...'
        Move-ItemWithRetry -Source $job.InstallTarget -Destination $backupPath
        try {
            $updateStep = 'Installing the new portable app'
            Move-ItemWithRetry -Source $stageRoot -Destination $job.InstallTarget
            $stageRoot = $null
            $installChanged = $true
            $targetExecutable = Join-Path $job.InstallTarget 'app\PlayableShowcase.exe'
        } catch {
            if (Test-Path -LiteralPath $backupPath) {
                Move-ItemWithRetry -Source $backupPath -Destination $job.InstallTarget
                $targetExecutable = Join-Path $job.InstallTarget 'app\PlayableShowcase.exe'
            }
            throw
        }
        Set-UpdateProgress 90 'Installing the update' 'Portable files replaced.'
    } elseif ($job.Mode -eq 'single-file') {
        $updateStep = 'Preparing the new single-file executable'
        Set-UpdateProgress 8 'Preparing update files' 'Copying the new executable...'
        $targetExecutable = $job.InstallTarget
        $backupPath = $job.InstallTarget + '.update-backup'
        $stagedExecutable = $job.InstallTarget + '.update-new.exe'
        if (Test-Path -LiteralPath $backupPath) { throw 'An update backup already exists beside the app.' }
        Copy-FileWithProgress -Source $job.StagedPackage -Destination $stagedExecutable -StartPercent 8 -EndPercent 70
        $stagedExecutableHash = Get-FileSha256WithProgress -Path $stagedExecutable -StartPercent 70 -EndPercent 85 -Headline 'Verifying the executable'
        if ($stagedExecutableHash -ne $job.Sha256) {
            Remove-Item -LiteralPath $stagedExecutable -Force -ErrorAction SilentlyContinue
            throw 'The staged executable checksum changed. Check for updates again.'
        }
        $updateStep = 'Moving the current executable out of the way'
        Set-UpdateProgress 88 'Installing the update' 'Replacing the current executable...'
        Move-ItemWithRetry -Source $job.InstallTarget -Destination $backupPath
        try {
            $updateStep = 'Installing the new executable'
            Move-ItemWithRetry -Source $stagedExecutable -Destination $job.InstallTarget
            $installChanged = $true
        } catch {
            if (Test-Path -LiteralPath $backupPath) { Move-ItemWithRetry -Source $backupPath -Destination $job.InstallTarget }
            throw
        }
        Set-UpdateProgress 90 'Installing the update' 'Executable replaced.'
    } else {
        throw 'The update job has an unknown installation type.'
    }

    $markerArgument = '"' + $job.MarkerPath + '"'
    $versionArgument = '"' + $job.Version + '"'
    $updateStep = 'Starting the updated version'
    Set-UpdateProgress 92 'Starting Playable Showcase' "Starting version $($job.Version)..."
    $newProcess = Start-Process -FilePath $targetExecutable `
        -ArgumentList @('--update-confirm', $markerArgument, '--updated-version', $versionArgument) `
        -WorkingDirectory (Split-Path -Parent $targetExecutable) -PassThru

    $deadline = [DateTime]::UtcNow.AddSeconds(180)
    $started = $false
    while ([DateTime]::UtcNow -lt $deadline) {
        if (Test-Path -LiteralPath $job.MarkerPath) { $started = $true; break }
        $newProcess.Refresh()
        if ($newProcess.HasExited) { break }
        Wait-WithUi -Milliseconds 100
    }
    if (-not $started) {
        if (-not $newProcess.HasExited) {
            Stop-Process -Id $newProcess.Id -Force -ErrorAction SilentlyContinue
            $newProcess.WaitForExit()
        }
        throw 'The new version did not finish starting within 3 minutes. The previous version was restored.'
    }

    if ($backupPath) { Remove-Item -LiteralPath $backupPath -Recurse -Force -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $job.StagedPackage -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $job.MarkerPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $JobPath -Force -ErrorAction SilentlyContinue
    Set-UpdateProgress 100 'Update complete' "Playable Showcase $($job.Version) is ready."
    Wait-WithUi -Milliseconds 1200
} catch {
    $message = "$updateStep failed: $($_.Exception.Message)"
    Update-InstallerUi 'Update could not be completed' 'Restoring the previous version...'
    try {
        if ($newProcess) {
            $newProcess.Refresh()
            if (-not $newProcess.HasExited) {
                Stop-Process -Id $newProcess.Id -Force -ErrorAction SilentlyContinue
                $newProcess.WaitForExit()
            }
        }

        if ($installChanged -and $backupPath -and (Test-Path -LiteralPath $backupPath)) {
            if ($job.Mode -eq 'portable') {
                if (Test-Path -LiteralPath $job.InstallTarget) { Remove-Item -LiteralPath $job.InstallTarget -Recurse -Force }
                Move-ItemWithRetry -Source $backupPath -Destination $job.InstallTarget
                $targetExecutable = Join-Path $job.InstallTarget 'app\PlayableShowcase.exe'
            } else {
                if (Test-Path -LiteralPath $job.InstallTarget) { Remove-Item -LiteralPath $job.InstallTarget -Force }
                Move-ItemWithRetry -Source $backupPath -Destination $job.InstallTarget
                $targetExecutable = $job.InstallTarget
            }
        } elseif ($backupPath -and (Test-Path -LiteralPath $backupPath) -and
            -not (Test-Path -LiteralPath $job.InstallTarget)) {
            Move-ItemWithRetry -Source $backupPath -Destination $job.InstallTarget
            if ($job.Mode -eq 'portable') { $targetExecutable = Join-Path $job.InstallTarget 'app\PlayableShowcase.exe' }
            else { $targetExecutable = $job.InstallTarget }
        }
        if (-not $installChanged -and $originalExecutable) { $targetExecutable = $originalExecutable }
        if ($parentStopped -and $targetExecutable -and (Test-Path -LiteralPath $targetExecutable)) {
            Start-Process -FilePath $targetExecutable -WorkingDirectory (Split-Path -Parent $targetExecutable) | Out-Null
        }
    } catch {
        $message += " Rollback or restart also failed: $($_.Exception.Message)"
    }
    Write-UpdateError $message
    Update-InstallerUi 'Update failed' 'The previous version was restored. Restarting Playable Showcase...'
    Wait-WithUi -Milliseconds 4000
} finally {
    if ($stageRoot -and (Test-Path -LiteralPath $stageRoot)) {
        Remove-Item -LiteralPath $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($script:updateForm -and -not $script:updateForm.IsDisposed) {
        $script:updateForm.Close()
        $script:updateForm.Dispose()
    }
}
