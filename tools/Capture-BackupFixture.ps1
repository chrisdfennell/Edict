<#
.SYNOPSIS
    Captures a GPMC-authored GPO backup folder to use as a test fixture.

.DESCRIPTION
    Edict's backup emitter has to produce folders that Import-GPO accepts. Rather
    than author that structure from a specification, this captures a real one:
    it creates a throwaway GPO, sets a handful of Administrative Template values
    through Set-GPRegistryValue — GPMC's own writer, so the bytes are ground truth
    — backs it up, and copies the result out.

    The settings deliberately cover the cases that break naive registry.pol
    implementations: REG_DWORD, REG_SZ, REG_EXPAND_SZ and REG_MULTI_SZ, plus a
    value that is explicitly disabled.

.NOTES
    SAFETY. This is the only script in the project that creates anything in the
    domain, and it is bounded three ways (DECISIONS.md D9):

      * The GPO name always begins with EDICT-TEST-, asserted before any call.
      * The GPO is never linked to anything, so it applies to no machine or user
        no matter what it contains.
      * It is deleted again at the end unless -Keep is given.

    It supports -WhatIf. Run it that way first.

.EXAMPLE
    .\Capture-BackupFixture.ps1 -WhatIf

.EXAMPLE
    .\Capture-BackupFixture.ps1 -OutputPath C:\Temp\EdictFixture
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [string] $OutputPath,

    [string] $Domain = $env:USERDNSDOMAIN,

    [switch] $Keep
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Default the output next to this script rather than under $env:TEMP: over RDP
# that resolves to a per-session folder such as ...\AppData\Local\Temp\, which
# is awkward to find afterwards and may be cleaned up when the session ends.
#
# $PSScriptRoot is unavailable inside param() defaults for a script carrying
# [CmdletBinding()] when it is invoked as `powershell.exe -File`, so resolve here.
$scriptRoot = if ($PSScriptRoot) {
    $PSScriptRoot
}
else {
    Split-Path -Parent $MyInvocation.MyCommand.Path
}

if (-not $OutputPath) {
    $OutputPath = Join-Path $scriptRoot 'BackupFixture'
}

$savedWhatIfPreference = $WhatIfPreference
$WhatIfPreference = $false
try {
    Import-Module GroupPolicy -ErrorAction Stop
}
finally {
    $WhatIfPreference = $savedWhatIfPreference
}

# --- Guards ------------------------------------------------------------------

$RequiredPrefix = 'EDICT-TEST-'
$gpoName = "$RequiredPrefix Backup Fixture"

if (-not $gpoName.StartsWith($RequiredPrefix, [StringComparison]::Ordinal)) {
    throw "Refusing to continue: the GPO name must begin with '$RequiredPrefix'."
}

if ([string]::IsNullOrWhiteSpace($Domain)) {
    throw 'No domain was supplied and this machine does not report one.'
}

Write-Host ''
Write-Host "Running on $env:COMPUTERNAME against $Domain"

# Check reachability before touching the GroupPolicy module, which reports an
# unreachable domain as a raw COM exception that says nothing useful.
try {
    $rootDse = New-Object System.DirectoryServices.DirectoryEntry("LDAP://$Domain/RootDSE")
    # RefreshCache forces the bind now and reports the real directory error.
    # Reading a property instead binds lazily and fails as "cannot index into a
    # null array", which tells the operator nothing.
    $rootDse.RefreshCache()
}
catch {
    throw @"
Cannot reach a domain controller for '$Domain' from $env:COMPUTERNAME.

Run this on a machine that can: the domain controller itself is simplest. A
domain-joined workstation works too, provided it can locate a DC and has the
Group Policy management tools installed.

Underlying error: $($_.Exception.Message)
"@
}

# Get-GPO -Name throws when the GPO is absent, which is the expected case here.
# Catching that is awkward: a typed catch cannot be used because PowerShell
# resolves catch types at parse time and the GroupPolicy types are not loadable
# then, and matching the message is locale-dependent. Enumerating and filtering
# simply returns nothing instead.
$existing = Get-GPO -All -Domain $Domain | Where-Object { $_.DisplayName -eq $gpoName }

if ($existing) {
    throw "'$gpoName' already exists (created $($existing.CreationTime)). Remove it first, or it may not be ours."
}

Write-Host ''
Write-Host 'This will, in the domain:' -ForegroundColor Cyan
Write-Host "  1. Create an UNLINKED GPO named '$gpoName' in $Domain."
Write-Host '  2. Set five Administrative Template values in it.'
Write-Host "  3. Back it up to $OutputPath."
Write-Host $(if ($Keep) { '  4. Leave the GPO in place (-Keep).' } else { '  4. Delete the GPO again.' })
Write-Host ''
Write-Host 'The GPO is never linked, so it applies to nothing at any point.' -ForegroundColor Cyan
Write-Host ''

# --- The settings ------------------------------------------------------------
# Chosen to exercise each registry value type the writer must produce.

$settings = @(
    @{ Key = 'HKLM\Software\Policies\Edict\Fixture'; ValueName = 'DwordValue';  Type = 'DWord';       Value = 4242 },
    @{ Key = 'HKLM\Software\Policies\Edict\Fixture'; ValueName = 'StringValue'; Type = 'String';      Value = 'a string value' },
    @{ Key = 'HKLM\Software\Policies\Edict\Fixture'; ValueName = 'ExpandValue'; Type = 'ExpandString'; Value = '%SystemRoot%\System32' },
    @{ Key = 'HKLM\Software\Policies\Edict\Fixture'; ValueName = 'MultiValue';  Type = 'MultiString'; Value = @('one', 'two', 'three') }
)

# --- Do it -------------------------------------------------------------------

$gpo = $null

try {
    if ($PSCmdlet.ShouldProcess($gpoName, 'Create an unlinked GPO')) {
        $gpo = New-GPO -Name $gpoName -Comment 'Temporary fixture for Edict. Safe to delete.' -Domain $Domain
        Write-Host "Created $($gpo.Id)"
    }

    foreach ($setting in $settings) {
        if ($PSCmdlet.ShouldProcess("$($setting.Key)\$($setting.ValueName)", 'Set a registry value')) {
            Set-GPRegistryValue -Name $gpoName -Domain $Domain `
                -Key $setting.Key `
                -ValueName $setting.ValueName `
                -Type $setting.Type `
                -Value $setting.Value | Out-Null

            Write-Host "  set $($setting.ValueName) ($($setting.Type))"
        }
    }

    # A value the policy explicitly disables, which GPMC records as a **del. entry.
    if ($PSCmdlet.ShouldProcess('DisabledValue', 'Set a disabled registry value')) {
        Set-GPRegistryValue -Name $gpoName -Domain $Domain `
            -Key 'HKLM\Software\Policies\Edict\Fixture' `
            -ValueName 'DisabledValue' `
            -Disable | Out-Null

        Write-Host '  set DisabledValue (disabled)'
    }

    if ($PSCmdlet.ShouldProcess($OutputPath, 'Back up the GPO')) {
        if (Test-Path $OutputPath) {
            Remove-Item $OutputPath -Recurse -Force
        }

        New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null

        # $env:TEMP is an 8.3 short path, while FullName comes back long. Trimming
        # one by the length of the other mangles the display, so normalise first.
        $OutputPath = (Resolve-Path $OutputPath).Path

        $backup = Backup-GPO -Name $gpoName -Domain $Domain -Path $OutputPath `
            -Comment 'Edict fixture capture'

        Write-Host ''
        Write-Host "Backed up to $OutputPath (backup id $($backup.Id))" -ForegroundColor Green
    }
}
finally {
    if ($gpo -and -not $Keep) {
        if ($PSCmdlet.ShouldProcess($gpoName, 'Delete the GPO')) {
            Remove-GPO -Guid $gpo.Id -Domain $Domain -ErrorAction SilentlyContinue | Out-Null
            Write-Host "Deleted $gpoName."
        }
    }
    elseif ($gpo -and $Keep) {
        Write-Warning "'$gpoName' was left in place. It is unlinked and applies to nothing, but remember to remove it."
    }
}

# --- What we got -------------------------------------------------------------

if (-not $WhatIfPreference -and (Test-Path $OutputPath)) {
    Write-Host ''
    Write-Host 'Folder structure:' -ForegroundColor Cyan

    # -Force matters: Backup-GPO marks manifest.xml and bkupInfo.xml hidden, and
    # without it they are invisible here and easy to conclude do not exist.
    Get-ChildItem $OutputPath -Recurse -Force -File |
        ForEach-Object {
            $relative = $_.FullName
            if ($relative.StartsWith($OutputPath, [StringComparison]::OrdinalIgnoreCase)) {
                $relative = $relative.Substring($OutputPath.Length).TrimStart('\')
            }
            Write-Host "  $relative  ($($_.Length) bytes)"
        }

    $pol = Get-ChildItem $OutputPath -Recurse -Filter 'registry.pol' | Select-Object -First 1

    if ($pol) {
        Write-Host ''
        Write-Host "registry.pol: $($pol.FullName)" -ForegroundColor Green
        Write-Host 'This is the file to compare Edict''s writer against.'
    }

    Write-Host ''
    Write-Host 'Nothing in the domain was linked, and the GPO is gone unless you passed -Keep.'
}
else {
    Write-Host ''
    Write-Host 'Dry run complete. NOTHING WAS CHANGED.' -ForegroundColor Yellow
}
