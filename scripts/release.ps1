[CmdletBinding()]
param(
    [string]$Remote = 'origin'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot 'PlayableRecorder.csproj'

function Invoke-Git {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)

    $output = & git @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "git $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
    return $output
}

try {
    Set-Location $repoRoot
    if (-not (Test-Path -LiteralPath $projectPath -PathType Leaf)) {
        throw 'PlayableRecorder.csproj was not found.'
    }

    [xml]$project = Get-Content -LiteralPath $projectPath -Raw
    $version = [string]@($project.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
    if ($version -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') {
        throw "PlayableRecorder.csproj has an invalid stable version: '$version'."
    }

    $tag = "v$version"
    $status = Invoke-Git -Arguments @('status', '--porcelain')
    if ($status) {
        throw 'Commit or discard all working tree changes before releasing. The release tag points at the current commit.'
    }

    $localTag = Invoke-Git -Arguments @('tag', '--list', $tag)
    if ($localTag) { throw "Local tag $tag already exists." }

    $null = Invoke-Git -Arguments @('remote', 'get-url', $Remote)
    $remoteTag = Invoke-Git -Arguments @('ls-remote', '--tags', '--refs', $Remote, "refs/tags/$tag")
    if ($remoteTag) { throw "Tag $tag already exists on remote '$Remote'." }

    $head = [string](Invoke-Git -Arguments @('rev-parse', '--short', 'HEAD'))
    Write-Host "Creating release tag $tag at $head and pushing it to '$Remote'." -ForegroundColor Cyan
    $null = Invoke-Git -Arguments @('tag', '-a', $tag, '-m', "Release $tag")
    try {
        $null = Invoke-Git -Arguments @('push', $Remote, $tag)
    }
    catch {
        throw "The local tag $tag was created, but pushing it failed. Check the remote before retrying. $($_.Exception.Message)"
    }

    Write-Host "Tag $tag pushed. GitHub Actions will build and publish the release." -ForegroundColor Green
}
catch {
    Write-Error "Release failed: $($_.Exception.Message)"
    exit 1
}
