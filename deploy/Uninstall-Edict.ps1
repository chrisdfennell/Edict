<#
.SYNOPSIS
    Removes Edict and the domain objects Install-Edict.ps1 created.

.DESCRIPTION
    Install-Edict.ps1 registers an SPN and can add a DNS record, so uninstalling
    is not just deleting a folder. This removes the service, the firewall rules,
    the SPN and, if you ask for it, the DNS record and the installed files.

    The HTTPS certificate is left in place — it may be shared, and deleting
    certificates is not something a script should decide.

.EXAMPLE
    .\Uninstall-Edict.ps1 -Hostname ad.contoso.com `
                          -ServiceAccount CONTOSO\gpo-admin -WhatIf
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory)]
    [string] $Hostname,

    [Parameter(Mandatory)]
    [string] $ServiceAccount,

    [string] $InstallPath = 'C:\Program Files\Edict',

    [string] $ServiceName = 'Edict',

    [switch] $RemoveDns,
    [switch] $RemoveFiles
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Module auto-loading inherits -WhatIf and then narrates every alias it defines,
# which buries the actual plan in noise. Import-Module has no -WhatIf parameter in
# Windows PowerShell 5.1, so suppress the preference around the imports instead.
# ShouldProcess is unaffected: it still returns false for a dry run.
$savedWhatIfPreference = $WhatIfPreference
$WhatIfPreference = $false
try {
    foreach ($module in @('CimCmdlets', 'NetSecurity', 'DnsServer', 'PKI')) {
        Import-Module $module -ErrorAction SilentlyContinue
    }
}
finally {
    $WhatIfPreference = $savedWhatIfPreference
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated PowerShell session.'
}

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue

if ($service) {
    if ($PSCmdlet.ShouldProcess($ServiceName, 'Stop and remove the service')) {
        if ($service.Status -ne 'Stopped') {
            Stop-Service -Name $ServiceName -Force
        }

        & sc.exe delete $ServiceName | Out-Null
        Write-Host "Removed the $ServiceName service."
    }
}
else {
    Write-Host "No $ServiceName service found."
}

foreach ($ruleName in @('Edict (HTTPS)', 'Edict (HTTP redirect)')) {
    $rule = Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue

    if ($rule -and $PSCmdlet.ShouldProcess($ruleName, 'Remove firewall rule')) {
        $rule | Remove-NetFirewallRule
        Write-Host "Removed firewall rule '$ruleName'."
    }
}

$spn = "HTTP/$Hostname"

if ($PSCmdlet.ShouldProcess("$spn on $ServiceAccount", 'Remove SPN')) {
    # See the note in Install-Edict.ps1: native stderr plus 2>&1 plus
    # $ErrorActionPreference 'Stop' is a terminating error we do not want here.
    $result = & {
        $ErrorActionPreference = 'Continue'
        & setspn.exe -D $spn $ServiceAccount 2>&1 | ForEach-Object { $_.ToString() } | Out-String
    }

    if ($LASTEXITCODE -eq 0) {
        Write-Host "Removed $spn."
    }
    else {
        Write-Warning "Could not remove ${spn}: $($result.Trim())"
    }
}

if ($RemoveDns -and (Get-Command Remove-DnsServerResourceRecord -ErrorAction SilentlyContinue)) {
    $zone = $Hostname.Substring($Hostname.IndexOf('.') + 1)
    $leaf = $Hostname.Substring(0, $Hostname.IndexOf('.'))

    if ($PSCmdlet.ShouldProcess("$Hostname in $zone", 'Remove DNS record')) {
        Remove-DnsServerResourceRecord -ZoneName $zone -Name $leaf -RRType A -Force -ErrorAction SilentlyContinue
        Write-Host "Removed the DNS record for $Hostname."
    }
}

if ($RemoveFiles -and (Test-Path $InstallPath)) {
    if ($PSCmdlet.ShouldProcess($InstallPath, 'Delete installed files')) {
        Remove-Item -Path $InstallPath -Recurse -Force
        Write-Host "Deleted $InstallPath."
    }
}

Write-Host ''

if ($WhatIfPreference) {
    Write-Host 'Dry run complete. NOTHING WAS CHANGED.' -ForegroundColor Yellow
    Write-Host 'Re-run without -WhatIf to uninstall for real.'
}
else {
    Write-Host 'Done. The HTTPS certificate was left in place; remove it from'
    Write-Host 'Cert:\LocalMachine\My yourself if nothing else uses it.'
}
