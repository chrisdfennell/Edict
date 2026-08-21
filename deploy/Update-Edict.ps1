<#
.SYNOPSIS
    Updates an existing Edict install with a newer build.

.DESCRIPTION
    Stops the service, replaces the files, starts it again, and reports which build
    is now running.

    Deliberately does nothing else. The certificate, DNS record, SPN, firewall rules,
    service account and "Log on as a service" grant are already in place from the
    install and are not touched — so this needs no password and makes no changes to
    the domain. Use Install-Edict.ps1 if any of those need to change.

.EXAMPLE
    .\Update-Edict.ps1 -WhatIf

.EXAMPLE
    .\Update-Edict.ps1
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string] $SourcePath,

    [string] $InstallPath = 'C:\Program Files\Edict',

    [string] $ServiceName = 'Edict'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Get-BuildStamp {
    param([string] $Path)

    if (-not (Test-Path $Path)) {
        return 'not installed'
    }

    $item = Get-Item $Path
    $version = $item.VersionInfo.ProductVersion

    if ([string]::IsNullOrWhiteSpace($version)) {
        $version = 'unstamped'
    }

    return "$version  ($($item.LastWriteTime.ToString('yyyy-MM-dd HH:mm')))"
}

# --- Preflight ---------------------------------------------------------------

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated PowerShell session.'
}

# The published package puts these scripts in deploy\ beside the app, so the parent
# folder is the source. In the source repository it is artifacts\publish instead.
if (-not $SourcePath) {
    $beside = Split-Path $PSScriptRoot -Parent

    $SourcePath = if (Test-Path (Join-Path $beside 'Edict.Web.exe')) {
        $beside
    }
    else {
        Join-Path $beside 'artifacts/publish'
    }
}

if (-not (Test-Path (Join-Path $SourcePath 'Edict.Web.exe'))) {
    throw "No published build at '$SourcePath'. Pass -SourcePath, or run publish.ps1 first."
}

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue

if (-not $service) {
    throw "The '$ServiceName' service is not installed. Run Install-Edict.ps1 first."
}

$installedExe = Join-Path $InstallPath 'Edict.Web.exe'

Write-Host ''
Write-Host "  Source    : $SourcePath"
Write-Host "  Installed : $InstallPath"
Write-Host "  Running   : $(Get-BuildStamp $installedExe)"
Write-Host "  Incoming  : $(Get-BuildStamp (Join-Path $SourcePath 'Edict.Web.exe'))"
Write-Host ''

# --- Stop --------------------------------------------------------------------

$wasRunning = $service.Status -ne 'Stopped'

if ($wasRunning) {
    if ($PSCmdlet.ShouldProcess($ServiceName, 'Stop the service')) {
        Stop-Service -Name $ServiceName -Force

        # The single-file host unpacks to a temp folder and can hold its executable
        # briefly after the service reports stopped. Copying too early fails with a
        # file-in-use error that looks like a permissions problem.
        $deadline = (Get-Date).AddSeconds(15)

        while ((Get-Date) -lt $deadline) {
            try {
                if (Test-Path $installedExe) {
                    $stream = [IO.File]::Open($installedExe, 'Open', 'Write', 'None')
                    $stream.Dispose()
                }

                break
            }
            catch [IO.IOException] {
                Start-Sleep -Milliseconds 500
            }
        }

        Write-Host 'Stopped the service.'
    }
}
else {
    Write-Host 'The service was already stopped.'
}

# --- Replace -----------------------------------------------------------------

if ($PSCmdlet.ShouldProcess($InstallPath, 'Replace the application files')) {
    # appsettings.Production.json is written by the installer and holds this machine's
    # endpoints and certificate. It is not part of the build and must survive.
    $productionConfig = Join-Path $InstallPath 'appsettings.Production.json'
    $preserved = if (Test-Path $productionConfig) { Get-Content $productionConfig -Raw } else { $null }

    Copy-Item -Path (Join-Path $SourcePath '*') -Destination $InstallPath -Recurse -Force

    if ($preserved) {
        Set-Content -Path $productionConfig -Value $preserved -Encoding UTF8 -NoNewline
        Write-Host 'Preserved appsettings.Production.json.'
    }

    Write-Host 'Replaced the application files.'
}

# --- Start -------------------------------------------------------------------

if ($PSCmdlet.ShouldProcess($ServiceName, 'Start the service')) {
    Start-Service -Name $ServiceName
    Start-Sleep -Seconds 3

    $started = Get-Service -Name $ServiceName

    Write-Host ''

    if ($started.Status -eq 'Running') {
        Write-Host "Updated. Now running: $(Get-BuildStamp $installedExe)" -ForegroundColor Green
    }
    else {
        Write-Warning "The service is $($started.Status) rather than Running."
        Write-Warning 'Check the Application event log for source "Edict".'
    }
}
elseif ($WhatIfPreference) {
    Write-Host ''
    Write-Host 'Dry run complete. NOTHING WAS CHANGED.' -ForegroundColor Yellow
    Write-Host 'Re-run without -WhatIf to update for real.'
}
