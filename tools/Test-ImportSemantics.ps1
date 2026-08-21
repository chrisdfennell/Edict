<#
.SYNOPSIS
    Answers one question: does Import-GPO replace a GPO's settings, or merge into
    them?

.DESCRIPTION
    Everything about Edict's write path rests on the answer (DECISIONS.md D2). If
    import REPLACES, then changing one setting in a GPO means reconstructing all of
    its contents, and an emitter that only understands registry.pol would silently
    delete anything it does not understand. If import MERGES, the design can be much
    simpler.

    The experiment:

      1. Create SOURCE, containing only ValueA.
      2. Back SOURCE up.
      3. Create TARGET, containing ValueA and ValueB.
      4. Import SOURCE's backup into TARGET.
      5. Read TARGET back.

    ValueB is the probe. It exists in TARGET and not in the backup:

      * ValueB gone      -> import REPLACES.
      * ValueB survives  -> import MERGES.

.NOTES
    SAFETY (DECISIONS.md D9). Both GPOs are named EDICT-TEST-*, asserted before any
    call. Neither is ever linked, so neither applies to any machine or user at any
    point. Both are deleted in a finally block. Supports -WhatIf.

.EXAMPLE
    .\Test-ImportSemantics.ps1 -WhatIf

.EXAMPLE
    .\Test-ImportSemantics.ps1
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [string] $Domain = $env:USERDNSDOMAIN,

    [string] $WorkPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$savedWhatIfPreference = $WhatIfPreference
$WhatIfPreference = $false
try {
    Import-Module GroupPolicy -ErrorAction Stop
}
finally {
    $WhatIfPreference = $savedWhatIfPreference
}

$scriptRoot = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $WorkPath) { $WorkPath = Join-Path $scriptRoot 'ImportSemantics' }

$RequiredPrefix = 'EDICT-TEST-'
$sourceName = "$RequiredPrefix Import Source"
$targetName = "$RequiredPrefix Import Target"
$key = 'HKLM\Software\Policies\Edict\ImportTest'

foreach ($name in @($sourceName, $targetName)) {
    if (-not $name.StartsWith($RequiredPrefix, [StringComparison]::Ordinal)) {
        throw "Refusing to continue: '$name' does not begin with '$RequiredPrefix'."
    }
}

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

foreach ($name in @($sourceName, $targetName)) {
    if (Get-GPO -All -Domain $Domain | Where-Object { $_.DisplayName -eq $name }) {
        throw "'$name' already exists. Remove it first, or it may not be ours."
    }
}

Write-Host ''
Write-Host 'This will, in the domain:' -ForegroundColor Cyan
Write-Host "  1. Create two UNLINKED GPOs: '$sourceName' and '$targetName'."
Write-Host '  2. Put ValueA in the source; ValueA and ValueB in the target.'
Write-Host '  3. Back up the source and import that backup into the target.'
Write-Host '  4. Read the target back and report whether ValueB survived.'
Write-Host '  5. Delete both GPOs.'
Write-Host ''
Write-Host 'Neither GPO is ever linked, so neither applies to anything.' -ForegroundColor Cyan

$source = $null
$target = $null
$backup = $null

try {
    # --- 1. Source, with one value ------------------------------------------

    if ($PSCmdlet.ShouldProcess($sourceName, 'Create an unlinked GPO')) {
        $source = New-GPO -Name $sourceName -Comment 'Edict import test. Safe to delete.' -Domain $Domain
        Set-GPRegistryValue -Name $sourceName -Domain $Domain -Key $key -ValueName 'ValueA' -Type DWord -Value 1 | Out-Null
        Write-Host "Created source with ValueA."
    }

    # --- 2. Target, with two ------------------------------------------------

    if ($PSCmdlet.ShouldProcess($targetName, 'Create an unlinked GPO')) {
        $target = New-GPO -Name $targetName -Comment 'Edict import test. Safe to delete.' -Domain $Domain
        Set-GPRegistryValue -Name $targetName -Domain $Domain -Key $key -ValueName 'ValueA' -Type DWord -Value 1 | Out-Null
        Set-GPRegistryValue -Name $targetName -Domain $Domain -Key $key -ValueName 'ValueB' -Type DWord -Value 2 | Out-Null
        Write-Host "Created target with ValueA and ValueB."
    }

    # --- 3. Back up the source ----------------------------------------------

    if ($PSCmdlet.ShouldProcess($WorkPath, 'Back up the source GPO')) {
        if (Test-Path $WorkPath) { Remove-Item $WorkPath -Recurse -Force }
        New-Item -ItemType Directory -Path $WorkPath -Force | Out-Null

        $backup = Backup-GPO -Name $sourceName -Domain $Domain -Path $WorkPath
        Write-Host "Backed up the source (backup id $($backup.Id))."
    }

    # --- 4. Import into the target ------------------------------------------

    if ($backup -and $PSCmdlet.ShouldProcess($targetName, 'Import the source backup into the target')) {
        Import-GPO -BackupId $backup.Id -Path $WorkPath -TargetName $targetName -Domain $Domain | Out-Null
        Write-Host 'Imported.'
    }
    elseif (-not $backup -and -not $WhatIfPreference) {
        throw 'The backup step did not run, so there is nothing to import. Aborting before the result would be meaningless.'
    }

    # --- 5. What happened ---------------------------------------------------

    if (-not $WhatIfPreference -and $backup) {
        # Get-GPRegistryValue throws when the key holds no values, and -ErrorAction
        # does not reliably suppress it. An empty result is a legitimate outcome
        # here — it would mean import wiped everything — so it must not abort.
        $after = @()

        try {
            $after = @(Get-GPRegistryValue -Name $targetName -Domain $Domain -Key $key -ErrorAction Stop)
        }
        catch {
            Write-Host "  (reading the target returned nothing: $($_.Exception.Message))"
        }

        Write-Host ''
        Write-Host 'Target now contains:' -ForegroundColor Cyan

        if ($after.Count -eq 0) {
            Write-Host '  (nothing)'
        }
        else {
            $after | ForEach-Object { Write-Host "  $($_.ValueName) = $($_.Value)" }
        }

        $hasA = [bool]($after | Where-Object { $_.ValueName -eq 'ValueA' })
        $hasB = [bool]($after | Where-Object { $_.ValueName -eq 'ValueB' })

        Write-Host ''
        Write-Host '================ RESULT ================' -ForegroundColor Yellow

        if ($hasB) {
            Write-Host 'ValueB SURVIVED  ->  Import-GPO MERGES into the target.' -ForegroundColor Yellow
        }
        else {
            Write-Host 'ValueB IS GONE   ->  Import-GPO REPLACES the target''s settings.' -ForegroundColor Yellow
        }

        Write-Host "ValueA present: $hasA"
        Write-Host '========================================' -ForegroundColor Yellow
    }
}
finally {
    foreach ($gpo in @($source, $target)) {
        if ($gpo) {
            if ($PSCmdlet.ShouldProcess($gpo.DisplayName, 'Delete the GPO')) {
                Remove-GPO -Guid $gpo.Id -Domain $Domain -ErrorAction SilentlyContinue | Out-Null
                Write-Host "Deleted $($gpo.DisplayName)."
            }
        }
    }

    if (-not $WhatIfPreference -and (Test-Path $WorkPath)) {
        Remove-Item $WorkPath -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($WhatIfPreference) {
    Write-Host ''
    Write-Host 'Dry run complete. NOTHING WAS CHANGED.' -ForegroundColor Yellow
}
