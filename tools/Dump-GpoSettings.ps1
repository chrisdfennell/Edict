<#
.SYNOPSIS
    Dumps a GPO's Administrative Template settings so Edict's output can be
    compared against GPMC's.

.DESCRIPTION
    Edict emits registry.pol from a policy definition and a chosen state. Whether
    it emits what GPMC would, for the same policy, can only be settled by looking
    at what GPMC actually wrote — there is no cmdlet that sets an ADMX policy, so
    the setting has to be made in GPMC by hand first.

    This backs the GPO up and prints its registry.pol for each hive, decoded for
    reading and base64-encoded for exact comparison.

.NOTES
    Read-only with respect to the domain. Backup-GPO does not modify the GPO, and
    nothing here writes, links or deletes anything. The backup folder is temporary
    and removed at the end unless -Keep is given.

.EXAMPLE
    .\Dump-GpoSettings.ps1 -Name 'EDICT-TEST- Emitter Check'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Name,

    [string] $Domain = $env:USERDNSDOMAIN,

    [string] $WorkPath,

    [switch] $Keep
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

Import-Module GroupPolicy -ErrorAction Stop

$scriptRoot = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $WorkPath) { $WorkPath = Join-Path $scriptRoot 'GpoDump' }

if ([string]::IsNullOrWhiteSpace($Domain)) {
    throw 'No domain was supplied and this machine does not report one.'
}

Write-Host ''
Write-Host "Running on $env:COMPUTERNAME against $Domain"

try {
    $rootDse = New-Object System.DirectoryServices.DirectoryEntry("LDAP://$Domain/RootDSE")
    $rootDse.RefreshCache()
}
catch {
    throw "Cannot reach a domain controller for '$Domain' from $env:COMPUTERNAME. Run this on the DC."
}

$gpo = Get-GPO -All -Domain $Domain | Where-Object { $_.DisplayName -eq $Name }

if (-not $gpo) {
    throw "No GPO named '$Name' in $Domain."
}

if (Test-Path $WorkPath) { Remove-Item $WorkPath -Recurse -Force }
New-Item -ItemType Directory -Path $WorkPath -Force | Out-Null

try {
    $backup = Backup-GPO -Guid $gpo.Id -Domain $Domain -Path $WorkPath
    $backupFolder = Join-Path $WorkPath $backup.Id.ToString('B').ToUpperInvariant()

    Write-Host "Backed up '$Name' ($($gpo.Id))"

    foreach ($hive in @('Machine', 'User')) {
        $pol = Join-Path $backupFolder "DomainSysvol\GPO\$hive\registry.pol"

        Write-Host ''
        Write-Host "=== $hive ===" -ForegroundColor Cyan

        if (-not (Test-Path $pol)) {
            Write-Host '  (no Administrative Template settings)'
            continue
        }

        $bytes = [IO.File]::ReadAllBytes($pol)
        Write-Host "  $($bytes.Length) bytes"
        Write-Host ''

        # Readable form, so the values can be eyeballed before comparing bytes.
        Get-GPRegistryValue -Guid $gpo.Id -Domain $Domain -All |
            Where-Object { $_.Hive -eq $hive -or $null -eq $_.Hive } |
            ForEach-Object {
                $value = if ($_.Value -is [array]) { $_.Value -join ', ' } else { $_.Value }
                Write-Host "  $($_.FullKeyPath)\$($_.ValueName) = [$($_.Type)] $value"
            }

        Write-Host ''
        Write-Host "  base64 ($hive):" -ForegroundColor Green
        Write-Host ([Convert]::ToBase64String($bytes))
    }
}
finally {
    if (-not $Keep -and (Test-Path $WorkPath)) {
        Remove-Item $WorkPath -Recurse -Force -ErrorAction SilentlyContinue
    }
    elseif ($Keep) {
        Write-Host ''
        Write-Host "Backup kept at $WorkPath"
    }
}
