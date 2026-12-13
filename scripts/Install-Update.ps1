param([Parameter(Mandatory = $true)][string]$JobPath)

$ErrorActionPreference = 'Stop'
$job = Get-Content -LiteralPath $JobPath -Raw | ConvertFrom-Json
$stageRoot = $null
$backupPath = $null
$newProcess = $null
$targetExecutable = $null
$installChanged = $false
$parentStopped = $false

function Write-UpdateError([string]$Message) {
    try {
        $parent = Split-Path -Parent $job.ErrorPath
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
        [System.IO.File]::WriteAllText($job.ErrorPath, $Message)
    } catch { }
}

try {
    if ($job.Mode -eq 'portable') {
        $targetExecutable = Join-Path $job.InstallTarget 'app\PlayableShowcase.exe'
        $originalExecutable = $targetExecutable
    } elseif ($job.Mode -eq 'single-file') {
        $targetExecutable = $job.InstallTarget
        $originalExecutable = $targetExecutable
    }

    if ((Get-FileHash -LiteralPath $job.StagedPackage -Algorithm SHA256).Hash -ne $job.Sha256) {
        throw 'The staged update checksum changed. Check for updates again.'
    }

    $parent = Get-Process -Id $job.ParentProcessId -ErrorAction Stop
    if (-not $parent.WaitForExit(120000)) {
        throw 'Playable Showcase did not close. The update was cancelled.'
    }
    $parentStopped = $true

    Remove-Item -LiteralPath $job.MarkerPath -Force -ErrorAction SilentlyContinue
    if ($job.Mode -eq 'portable') {
        $installParent = Split-Path -Parent $job.InstallTarget
        $stageRoot = Join-Path $installParent ('.PlayableShowcase-stage-' + [guid]::NewGuid().ToString('N'))
        Expand-Archive -LiteralPath $job.StagedPackage -DestinationPath $stageRoot
        $targetExecutable = Join-Path $stageRoot 'app\PlayableShowcase.exe'
        if (-not (Test-Path -LiteralPath $targetExecutable -PathType Leaf) -or
            -not (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $targetExecutable) 'PlayableShowcase.dll') -PathType Leaf)) {
            throw 'The downloaded archive does not contain a valid portable app.'
        }

        $backupPath = $job.InstallTarget + '.update-backup'
        if (Test-Path -LiteralPath $backupPath) { throw 'An update backup already exists beside the app.' }
        Move-Item -LiteralPath $job.InstallTarget -Destination $backupPath
        try {
            Move-Item -LiteralPath $stageRoot -Destination $job.InstallTarget
            $stageRoot = $null
            $installChanged = $true
            $targetExecutable = Join-Path $job.InstallTarget 'app\PlayableShowcase.exe'
        } catch {
            if (Test-Path -LiteralPath $backupPath) {
                Move-Item -LiteralPath $backupPath -Destination $job.InstallTarget
                $targetExecutable = Join-Path $job.InstallTarget 'app\PlayableShowcase.exe'
            }
            throw
        }
    } elseif ($job.Mode -eq 'single-file') {
        $targetExecutable = $job.InstallTarget
        $backupPath = $job.InstallTarget + '.update-backup'
        $stagedExecutable = $job.InstallTarget + '.update-new.exe'
        if (Test-Path -LiteralPath $backupPath) { throw 'An update backup already exists beside the app.' }
        Copy-Item -LiteralPath $job.StagedPackage -Destination $stagedExecutable -Force
        if ((Get-FileHash -LiteralPath $stagedExecutable -Algorithm SHA256).Hash -ne $job.Sha256) {
            Remove-Item -LiteralPath $stagedExecutable -Force -ErrorAction SilentlyContinue
            throw 'The staged executable checksum changed. Check for updates again.'
        }
        Move-Item -LiteralPath $job.InstallTarget -Destination $backupPath
        try {
            Move-Item -LiteralPath $stagedExecutable -Destination $job.InstallTarget
            $installChanged = $true
        } catch {
            if (Test-Path -LiteralPath $backupPath) { Move-Item -LiteralPath $backupPath -Destination $job.InstallTarget }
            throw
        }
    } else {
        throw 'The update job has an unknown installation type.'
    }

    $markerArgument = '"' + $job.MarkerPath + '"'
    $versionArgument = '"' + $job.Version + '"'
    $newProcess = Start-Process -FilePath $targetExecutable `
        -ArgumentList @('--update-confirm', $markerArgument, '--updated-version', $versionArgument) `
        -WorkingDirectory (Split-Path -Parent $targetExecutable) -PassThru

    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    $started = $false
    while ([DateTime]::UtcNow -lt $deadline) {
        if (Test-Path -LiteralPath $job.MarkerPath) { $started = $true; break }
        $newProcess.Refresh()
        if ($newProcess.HasExited) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $started) {
        if (-not $newProcess.HasExited) {
            Stop-Process -Id $newProcess.Id -Force -ErrorAction SilentlyContinue
            $newProcess.WaitForExit()
        }
        throw 'The new version did not finish starting. The previous version was restored.'
    }

    if ($backupPath) { Remove-Item -LiteralPath $backupPath -Recurse -Force -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $job.StagedPackage -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $job.MarkerPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $JobPath -Force -ErrorAction SilentlyContinue
} catch {
    $message = $_.Exception.Message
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
            Move-Item -LiteralPath $backupPath -Destination $job.InstallTarget
            $targetExecutable = Join-Path $job.InstallTarget 'app\PlayableShowcase.exe'
        } else {
            if (Test-Path -LiteralPath $job.InstallTarget) { Remove-Item -LiteralPath $job.InstallTarget -Force }
            Move-Item -LiteralPath $backupPath -Destination $job.InstallTarget
            $targetExecutable = $job.InstallTarget
        }
    } elseif ($backupPath -and (Test-Path -LiteralPath $backupPath) -and
        -not (Test-Path -LiteralPath $job.InstallTarget)) {
        Move-Item -LiteralPath $backupPath -Destination $job.InstallTarget
        if ($job.Mode -eq 'portable') { $targetExecutable = Join-Path $job.InstallTarget 'app\PlayableShowcase.exe' }
        else { $targetExecutable = $job.InstallTarget }
    }
    if (-not $installChanged -and $originalExecutable) { $targetExecutable = $originalExecutable }
    if ($parentStopped -and $targetExecutable -and (Test-Path -LiteralPath $targetExecutable)) {
        Start-Process -FilePath $targetExecutable -WorkingDirectory (Split-Path -Parent $targetExecutable) | Out-Null
    }
    Write-UpdateError $message
} finally {
    if ($stageRoot -and (Test-Path -LiteralPath $stageRoot)) {
        Remove-Item -LiteralPath $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
