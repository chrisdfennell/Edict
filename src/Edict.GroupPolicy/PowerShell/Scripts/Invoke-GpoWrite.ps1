# The write operations, in one script selected by $Operation. Keeping them
# together means one place to audit every cmdlet Edict can invoke against the
# domain, which matters more than tidiness here.
#
# Expects, from the caller's parameter prelude:
#   $Operation   Backup | Create | Import | Delete
#   $Domain      target domain, may be empty for the machine's own
#   $GpoId       Backup, Delete
#   $Path        Backup, Import
#   $Comment     Backup, Create
#   $BackupId    Import
#   $TargetName  Import
#   $DisplayName Create
#
# Emits one JSON envelope on stdout, as every script here does.

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

function Out-Envelope {
    param([hashtable] $Envelope)
    [Console]::Out.Write(($Envelope | ConvertTo-Json -Depth 10 -Compress))
}

function Out-Failure {
    param([string] $Category, [string] $Message, [string] $Detail)
    Out-Envelope @{ ok = $false; error = @{ category = $Category; message = $Message; detail = $Detail } }
    exit 1
}

try {
    if (-not (Get-Module -ListAvailable -Name GroupPolicy)) {
        Out-Failure -Category 'ModuleMissing' -Message 'The GroupPolicy PowerShell module is not installed on this machine.'
    }

    Import-Module GroupPolicy -ErrorAction Stop | Out-Null

    if ([string]::IsNullOrWhiteSpace($Domain)) { $Domain = $env:USERDNSDOMAIN }
    if ([string]::IsNullOrWhiteSpace($Domain)) {
        Out-Failure -Category 'DomainUnavailable' -Message 'No domain was configured and this machine does not report a domain.'
    }

    switch ($Operation) {

        'Backup' {
            if (-not (Test-Path $Path)) {
                Out-Failure -Category 'Unknown' -Message "The backup folder '$Path' does not exist."
            }

            $arguments = @{ Guid = [Guid]$GpoId; Domain = $Domain; Path = $Path }
            if (-not [string]::IsNullOrWhiteSpace($Comment)) { $arguments['Comment'] = $Comment }

            $result = Backup-GPO @arguments

            Out-Envelope @{
                ok   = $true
                data = @{
                    backupId       = $result.Id.ToString()
                    gpoId          = $result.GpoId.ToString()
                    gpoDisplayName = [string]$result.DisplayName
                    path           = [string]$result.BackupDirectory
                    takenAt        = $result.Timestamp.ToString('o')
                }
            }
        }

        'Create' {
            # New-GPO creates the GPO unlinked, which is what we want: it applies to
            # nothing until something links it, so a failure part-way leaves an
            # inert object rather than a live one.
            $arguments = @{ Name = $DisplayName; Domain = $Domain }
            if (-not [string]::IsNullOrWhiteSpace($Comment)) { $arguments['Comment'] = $Comment }

            $gpo = New-GPO @arguments

            Out-Envelope @{
                ok   = $true
                data = @{
                    id                    = $gpo.Id.ToString()
                    displayName           = [string]$gpo.DisplayName
                    description           = $(if ($gpo.Description) { [string]$gpo.Description } else { $null })
                    owner                 = $(if ($gpo.Owner) { [string]$gpo.Owner } else { $null })
                    domainName            = [string]$gpo.DomainName
                    creationTime          = $gpo.CreationTime.ToString('o')
                    modificationTime      = $gpo.ModificationTime.ToString('o')
                    gpoStatus             = [string]$gpo.GpoStatus
                    computerDsVersion     = [int]$gpo.Computer.DSVersion
                    computerSysvolVersion = [int]$gpo.Computer.SysvolVersion
                    userDsVersion         = [int]$gpo.User.DSVersion
                    userSysvolVersion     = [int]$gpo.User.SysvolVersion
                    wmiFilterName         = $null
                    wmiFilterDescription  = $null
                    permissions           = @()
                    permissionError       = $null
                }
            }
        }

        'Import' {
            if (-not (Test-Path $Path)) {
                Out-Failure -Category 'Unknown' -Message "The backup folder '$Path' does not exist."
            }

            # Import replaces the target's settings rather than merging into them
            # (DECISIONS.md D2), so the backup being imported must already describe
            # the complete desired state.
            $result = Import-GPO -BackupId ([Guid]$BackupId) `
                -Path $Path `
                -TargetName $TargetName `
                -Domain $Domain

            Out-Envelope @{
                ok   = $true
                data = @{
                    id          = $result.Id.ToString()
                    displayName = [string]$result.DisplayName
                }
            }
        }

        'Delete' {
            Remove-GPO -Guid ([Guid]$GpoId) -Domain $Domain | Out-Null
            Out-Envelope @{ ok = $true; data = @{ deleted = $true } }
        }

        default {
            Out-Failure -Category 'Unknown' -Message "Unknown operation '$Operation'."
        }
    }

    exit 0
}
catch {
    $message = $_.Exception.Message
    $category = 'Unknown'

    if ($message -match 'access is denied|permission|not have') { $category = 'AccessDenied' }
    elseif ($message -match 'domain either does not exist|could not be contacted|server is not operational') { $category = 'DomainUnavailable' }

    Out-Failure -Category $category -Message $message -Detail ($_ | Out-String)
}
