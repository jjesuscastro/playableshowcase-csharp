param([Parameter(Mandatory = $true)][string]$JobPath)

$ErrorActionPreference = 'Stop'
$job = Get-Content -LiteralPath $JobPath -Raw | ConvertFrom-Json
$script:cleanupForm = $null
$script:progressPercent = 0
$failures = [System.Collections.Generic.List[string]]::new()

function Set-CleanupProgress([int]$Percent, [string]$Headline, [string]$Detail) {
    if ($script:cleanupForm -and -not $script:cleanupForm.IsDisposed) {
        $script:progressPercent = [Math]::Max(0, [Math]::Min(100, $Percent))
        $script:cleanupHeadline.Text = $Headline
        $script:cleanupDetail.Text = $Detail
        $script:cleanupPercent.Text = "$($script:progressPercent)%"
        $script:cleanupFill.Width = [int]($script:cleanupTrack.ClientSize.Width * $script:progressPercent / 100)
        $script:cleanupForm.Refresh()
        [System.Windows.Forms.Application]::DoEvents()
    }
}

try {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class CacheCleanupWindowDrag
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

    $script:cleanupForm = New-Object System.Windows.Forms.Form
    $script:cleanupForm.Text = 'Playable Showcase Cleanup'
    $script:cleanupForm.StartPosition = 'CenterScreen'
    $script:cleanupForm.FormBorderStyle = 'None'
    $script:cleanupForm.ClientSize = New-Object System.Drawing.Size(480, 158)
    $script:cleanupForm.BackColor = [System.Drawing.Color]::FromArgb(23, 26, 35)
    $script:cleanupForm.ShowInTaskbar = $true
    $script:cleanupForm.TopMost = $false

    $script:cleanupHeader = New-Object System.Windows.Forms.Panel
    $script:cleanupHeader.Location = New-Object System.Drawing.Point(0, 0)
    $script:cleanupHeader.Size = New-Object System.Drawing.Size(480, 34)
    $script:cleanupHeader.BackColor = [System.Drawing.Color]::FromArgb(29, 32, 43)
    $script:cleanupForm.Controls.Add($script:cleanupHeader)

    $script:cleanupAccent = New-Object System.Windows.Forms.Panel
    $script:cleanupAccent.Location = New-Object System.Drawing.Point(0, 0)
    $script:cleanupAccent.Size = New-Object System.Drawing.Size(480, 3)
    $script:cleanupAccent.BackColor = [System.Drawing.Color]::FromArgb(139, 107, 255)
    $script:cleanupHeader.Controls.Add($script:cleanupAccent)

    $script:cleanupBrand = New-Object System.Windows.Forms.Label
    $script:cleanupBrand.Location = New-Object System.Drawing.Point(20, 9)
    $script:cleanupBrand.Size = New-Object System.Drawing.Size(330, 18)
    $script:cleanupBrand.Font = New-Object System.Drawing.Font('Segoe UI', 9, [System.Drawing.FontStyle]::Bold)
    $script:cleanupBrand.ForeColor = [System.Drawing.Color]::FromArgb(241, 242, 246)
    $script:cleanupBrand.Text = 'PLAYABLE SHOWCASE'
    $script:cleanupHeader.Controls.Add($script:cleanupBrand)

    $script:cleanupTag = New-Object System.Windows.Forms.Label
    $script:cleanupTag.Location = New-Object System.Drawing.Point(386, 10)
    $script:cleanupTag.Size = New-Object System.Drawing.Size(74, 16)
    $script:cleanupTag.Font = New-Object System.Drawing.Font('Segoe UI', 8, [System.Drawing.FontStyle]::Bold)
    $script:cleanupTag.ForeColor = [System.Drawing.Color]::FromArgb(183, 161, 255)
    $script:cleanupTag.TextAlign = 'MiddleRight'
    $script:cleanupTag.Text = 'CLEANUP'
    $script:cleanupHeader.Controls.Add($script:cleanupTag)

    $script:cleanupDragHandler = {
        if ($_.Button -eq [System.Windows.Forms.MouseButtons]::Left) {
            [CacheCleanupWindowDrag]::BeginDrag($script:cleanupForm.Handle)
        }
    }
    $script:cleanupHeader.Add_MouseDown($script:cleanupDragHandler)
    $script:cleanupBrand.Add_MouseDown($script:cleanupDragHandler)
    $script:cleanupTag.Add_MouseDown($script:cleanupDragHandler)

    $script:cleanupHeadline = New-Object System.Windows.Forms.Label
    $script:cleanupHeadline.Location = New-Object System.Drawing.Point(20, 40)
    $script:cleanupHeadline.Size = New-Object System.Drawing.Size(440, 25)
    $script:cleanupHeadline.Font = New-Object System.Drawing.Font('Segoe UI', 12, [System.Drawing.FontStyle]::Bold)
    $script:cleanupHeadline.ForeColor = [System.Drawing.Color]::FromArgb(241, 242, 246)
    $script:cleanupHeadline.Text = 'Waiting for Playable Showcase to close...'
    $script:cleanupForm.Controls.Add($script:cleanupHeadline)

    $script:cleanupDetail = New-Object System.Windows.Forms.Label
    $script:cleanupDetail.Location = New-Object System.Drawing.Point(20, 74)
    $script:cleanupDetail.Size = New-Object System.Drawing.Size(370, 22)
    $script:cleanupDetail.Font = New-Object System.Drawing.Font('Segoe UI', 9)
    $script:cleanupDetail.ForeColor = [System.Drawing.Color]::FromArgb(166, 170, 183)
    $script:cleanupDetail.Text = 'Cache and app settings will reset after the app exits.'
    $script:cleanupForm.Controls.Add($script:cleanupDetail)

    $script:cleanupPercent = New-Object System.Windows.Forms.Label
    $script:cleanupPercent.Location = New-Object System.Drawing.Point(400, 74)
    $script:cleanupPercent.Size = New-Object System.Drawing.Size(60, 22)
    $script:cleanupPercent.Font = New-Object System.Drawing.Font('Segoe UI', 9, [System.Drawing.FontStyle]::Bold)
    $script:cleanupPercent.ForeColor = [System.Drawing.Color]::FromArgb(183, 161, 255)
    $script:cleanupPercent.TextAlign = 'MiddleRight'
    $script:cleanupPercent.Text = '0%'
    $script:cleanupForm.Controls.Add($script:cleanupPercent)

    $script:cleanupTrack = New-Object System.Windows.Forms.Panel
    $script:cleanupTrack.Location = New-Object System.Drawing.Point(20, 112)
    $script:cleanupTrack.Size = New-Object System.Drawing.Size(440, 12)
    $script:cleanupTrack.BackColor = [System.Drawing.Color]::FromArgb(48, 54, 70)
    $script:cleanupForm.Controls.Add($script:cleanupTrack)

    $script:cleanupFill = New-Object System.Windows.Forms.Panel
    $script:cleanupFill.Location = New-Object System.Drawing.Point(0, 0)
    $script:cleanupFill.Size = New-Object System.Drawing.Size(0, 12)
    $script:cleanupFill.BackColor = [System.Drawing.Color]::FromArgb(139, 107, 255)
    $script:cleanupTrack.Controls.Add($script:cleanupFill)

    $script:cleanupForm.Show()
    [System.Windows.Forms.Application]::DoEvents()

    while ($true) {
        $parent = Get-Process -Id ([int]$job.ProcessId) -ErrorAction SilentlyContinue
        if (-not $parent) { break }
        try {
            if ($parent.StartTime.ToUniversalTime().Ticks -ne [long]$job.ProcessStartTimeUtcTicks) { break }
        } catch { break }
        [System.Windows.Forms.Application]::DoEvents()
        Start-Sleep -Milliseconds 250
    }
    Set-CleanupProgress 2 'Waiting for browser files to release' 'Closing Chromium...'
    Start-Sleep -Milliseconds 750

    $files = [System.Collections.Generic.List[object]]::new()
    foreach ($target in $job.Targets) {
        if ([System.IO.File]::Exists($target)) {
            try {
                $info = New-Object System.IO.FileInfo($target)
                $files.Add([pscustomobject]@{ Path = $target; Weight = [Math]::Max(1L, [long]$info.Length) })
            } catch { $failures.Add("$target : $($_.Exception.Message)") }
        } elseif ([System.IO.Directory]::Exists($target)) {
            try {
                foreach ($path in [System.IO.Directory]::EnumerateFiles($target, '*', [System.IO.SearchOption]::AllDirectories)) {
                    try {
                        $info = New-Object System.IO.FileInfo($path)
                        $files.Add([pscustomobject]@{ Path = $path; Weight = [Math]::Max(1L, [long]$info.Length) })
                    } catch { $failures.Add("$path : $($_.Exception.Message)") }
                }
            } catch { $failures.Add("$target : $($_.Exception.Message)") }
        }
    }

    [long]$totalWeight = 0
    foreach ($file in $files) { $totalWeight += [long]$file.Weight }
    [long]$deletedWeight = 0
    $fileNumber = 0
    foreach ($file in $files) {
        $fileNumber++
        $deleted = $false
        $lastError = $null
        for ($attempt = 1; $attempt -le 20; $attempt++) {
            try {
                if ([System.IO.File]::Exists($file.Path)) {
                    [System.IO.File]::SetAttributes($file.Path, [System.IO.FileAttributes]::Normal)
                    [System.IO.File]::Delete($file.Path)
                }
                $deleted = -not [System.IO.File]::Exists($file.Path)
                if ($deleted) { break }
            } catch {
                $lastError = $_.Exception.Message
            }
            Set-CleanupProgress ([Math]::Min(94, 2 + [int][Math]::Floor((($deletedWeight + [long]$file.Weight) / [double][Math]::Max(1L, $totalWeight)) * 92))) `
                'Waiting for a temporary file' "File $fileNumber of $($files.Count) is still in use. Retrying..."
            Start-Sleep -Milliseconds 300
        }
        if (-not $deleted) { $failures.Add("$($file.Path) : $lastError") }
        $deletedWeight += [long]$file.Weight
        $percent = if ($totalWeight -gt 0) { 2 + [int][Math]::Floor(($deletedWeight / [double]$totalWeight) * 92) } else { 94 }
        Set-CleanupProgress ([Math]::Min(94, $percent)) 'Clearing temporary files' "Removed file $fileNumber of $($files.Count)."
    }

        Set-CleanupProgress 96 'Resetting app preferences' 'Finishing cleanup...'
    foreach ($target in $job.Targets) {
        if ([System.IO.Directory]::Exists($target)) {
            try {
                $directories = @([System.IO.Directory]::EnumerateDirectories($target, '*', [System.IO.SearchOption]::AllDirectories)) |
                    Sort-Object { $_.Length } -Descending
                foreach ($directory in $directories) {
                    try { [System.IO.Directory]::Delete($directory, $false) }
                    catch { $failures.Add("$directory : $($_.Exception.Message)") }
                }
                [System.IO.Directory]::Delete($target, $false)
            } catch { $failures.Add("$target : $($_.Exception.Message)") }
        }
    }

    if ($failures.Count -eq 0) {
        Set-CleanupProgress 100 'Cache and preferences reset' 'Cleanup is complete. You can reopen Playable Showcase.'
        Start-Sleep -Milliseconds 1800
    } else {
        $firstFailure = [System.IO.Path]::GetFileName(($failures[0] -split ' : ', 2)[0])
        Set-CleanupProgress 100 'Cleanup finished with locked files' "$($failures.Count) item(s) remain; first: $firstFailure. Run Clear Cache and Exit again."
        Start-Sleep -Seconds 8
    }
} catch {
    if ($script:cleanupForm -and -not $script:cleanupForm.IsDisposed) {
        Set-CleanupProgress 100 'Cleanup could not finish' $_.Exception.Message
        Start-Sleep -Seconds 8
    }
} finally {
    if ($script:cleanupForm -and -not $script:cleanupForm.IsDisposed) {
        $script:cleanupForm.Close()
        $script:cleanupForm.Dispose()
    }
    try { Remove-Item -LiteralPath $JobPath -Force -ErrorAction SilentlyContinue } catch { }
    try { Remove-Item -LiteralPath $job.HelperDirectory -Recurse -Force -ErrorAction SilentlyContinue } catch { }
}
