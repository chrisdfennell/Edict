<#
.SYNOPSIS
    Builds a self-contained Edict package and, optionally, copies it to the machine
    that will host it.

.DESCRIPTION
    Produces one folder containing everything needed on the target: the single
    executable, its configuration, and the deploy scripts under deploy\. Copy that
    one folder across and run deploy\Install-Edict.ps1 (first time) or
    deploy\Update-Edict.ps1 (afterwards).

    The build is stamped with the current git commit so the running service can be
    matched back to source. Edict shows it in the title bar.

.PARAMETER Destination
    Copies the finished package here as well — a UNC path to the host works, e.g.
    \\DC01\C$\Edict-Staging. Files are unblocked at the destination, so
    PowerShell's execution policy does not refuse them for having come over the
    network.

.EXAMPLE
    .\publish.ps1

.EXAMPLE
    .\publish.ps1 -Destination \\DC01\C$\Edict-Staging
#>
[CmdletBinding()]
param(
    [string] $Output,

    [ValidateSet('win-x64', 'win-arm64')]
    [string] $Runtime = 'win-x64',

    [string] $Destination
)

$ErrorActionPreference = 'Stop'

# $PSScriptRoot is not populated inside param() defaults when a script carrying
# [CmdletBinding()] is invoked as `powershell.exe -File`, though it is when the
# script is run from a prompt. Resolve the root here so both work.
$repositoryRoot = if ($PSScriptRoot) {
    $PSScriptRoot
}
else {
    Split-Path -Parent $MyInvocation.MyCommand.Path
}

if (-not $Output) {
    $Output = Join-Path $repositoryRoot 'artifacts/publish'
}

# --- Version stamp -----------------------------------------------------------

$version = 'unknown'

try {
    $sha = (& git -C $repositoryRoot rev-parse --short HEAD 2>$null)

    if ($LASTEXITCODE -eq 0 -and $sha) {
        $dirty = (& git -C $repositoryRoot status --porcelain 2>$null)
        $version = if ($dirty) { "$sha+local" } else { $sha }
    }
}
catch {
    # A build outside a git checkout is fine; it just gets no stamp.
}

Write-Host "Publishing Edict ($Runtime, build $version) to $Output" -ForegroundColor Cyan

# --- Build -------------------------------------------------------------------

if (Test-Path $Output) {
    Remove-Item $Output -Recurse -Force
}

dotnet publish (Join-Path $repositoryRoot 'src/Edict.Web/Edict.Web.csproj') `
    --configuration Release `
    --runtime $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:InformationalVersion=$version `
    -p:IncludeSourceRevisionInInformationalVersion=false `
    --output $Output

if ($LASTEXITCODE -ne 0) {
    throw "Publish failed with exit code $LASTEXITCODE."
}

# --- Stage the deploy scripts alongside the app ------------------------------
# One folder to copy is one fewer thing to get wrong.

$deployStaging = Join-Path $Output 'deploy'
New-Item -ItemType Directory -Path $deployStaging -Force | Out-Null

Copy-Item -Path (Join-Path $repositoryRoot 'deploy/*.ps1') -Destination $deployStaging -Force

# The lab tools travel too. -Destination mirrors rather than merges, so anything
# copied to the target by hand is deleted by the next publish; shipping them means
# they are always present and always current.
$toolsSource = Join-Path $repositoryRoot 'tools'

if (Test-Path $toolsSource) {
    $toolsStaging = Join-Path $Output 'tools'
    New-Item -ItemType Directory -Path $toolsStaging -Force | Out-Null
    Copy-Item -Path (Join-Path $toolsSource '*.ps1') -Destination $toolsStaging -Force
}

Write-Host ''
Write-Host "Packaged to $Output" -ForegroundColor Green

# --- Optional copy to the host -----------------------------------------------

if ($Destination) {
    Write-Host ''
    Write-Host "Copying to $Destination" -ForegroundColor Cyan

    if (-not (Test-Path $Destination)) {
        # Not New-Item -Force: with a UNC path it walks up creating missing parents
        # and fails on the share root itself, reporting "the path is not of a legal
        # form" against \\host\share. Directory.CreateDirectory creates only what is
        # actually missing.
        try {
            [void][System.IO.Directory]::CreateDirectory($Destination)
        }
        catch {
            throw "Could not create '$Destination': $($_.Exception.Message)"
        }
    }

    # Mirror rather than merge, so a file removed from the build does not linger.
    Get-ChildItem -Path $Destination -Force | Remove-Item -Recurse -Force
    Copy-Item -Path (Join-Path $Output '*') -Destination $Destination -Recurse -Force

    # Files that arrive over the network are tagged mark-of-the-web, and PowerShell's
    # default RemoteSigned policy then refuses to run them. Clear that here so the
    # operator does not meet it on the far side.
    try {
        Get-ChildItem -Path $Destination -Filter *.ps1 -Recurse | Unblock-File
        Write-Host '    Unblocked the copied scripts.'
    }
    catch {
        Write-Warning "Could not unblock the copied scripts: $($_.Exception.Message)"
        Write-Warning "Run 'Unblock-File <path>\deploy\*.ps1' on the target before running them."
    }

    Write-Host "    Copied." -ForegroundColor Green
    Write-Host ''
    Write-Host 'On the target machine, in an elevated PowerShell:' -ForegroundColor Green
    Write-Host '  first time:  .\deploy\Install-Edict.ps1 -Hostname <name> -ServiceAccount <DOMAIN\user>'
    Write-Host '  afterwards:  .\deploy\Update-Edict.ps1'
}
else {
    Write-Host ''
    Write-Host 'Next:' -ForegroundColor Green
    Write-Host "  Copy $Output to the host machine, then in an elevated PowerShell there:"
    Write-Host '    first time:  .\deploy\Install-Edict.ps1 -Hostname <name> -ServiceAccount <DOMAIN\user>'
    Write-Host '    afterwards:  .\deploy\Update-Edict.ps1'
    Write-Host ''
    Write-Host '  Or publish straight to it:'
    Write-Host '    .\publish.ps1 -Destination \\<host>\C$\Edict-Staging'
}
