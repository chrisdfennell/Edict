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
#   $Target      Link, UpdateLink, Unlink — the distinguished name of the container
#   $LinkEnabled Link, UpdateLink — Yes or No
#   $Enforced    Link, UpdateLink — Yes or No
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

function Get-FirstProperty {
    # The objects the GroupPolicy cmdlets return are not documented property by
    # property, and the names differ between Windows versions. Reading them
    # defensively is the difference between a clear failure and
    # "You cannot call a method on a null-valued expression".
    param($Object, [string[]] $Names)

    if ($null -eq $Object) { return $null }

    foreach ($name in $Names) {
        $property = $Object.PSObject.Properties[$name]
        if ($property -and $null -ne $property.Value) {
            return $property.Value
        }
    }

    return $null
}

function Get-PropertyNames {
    param($Object)
    if ($null -eq $Object) { return '(null)' }
    return (($Object.PSObject.Properties | ForEach-Object { $_.Name }) -join ', ')
}

function Format-Timestamp {
    param($Value)
    if ($null -eq $Value) { return (Get-Date).ToUniversalTime().ToString('o') }
    try { return ([datetime]$Value).ToString('o') } catch { return (Get-Date).ToUniversalTime().ToString('o') }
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

            $resultBackupId = Get-FirstProperty $result @('Id', 'BackupId')

            if ($null -eq $resultBackupId) {
                Out-Failure -Category 'UnexpectedOutput' `
                    -Message 'Backup-GPO returned an object with no backup identifier.' `
                    -Detail "Available properties: $(Get-PropertyNames $result)"
            }

            # Not falling back to the backup id for gpoId: they are different things,
            # and the caller already knows which GPO it asked for.
            $resultGpoId = Get-FirstProperty $result @('GpoId')
            $resultName = Get-FirstProperty $result @('DisplayName', 'GpoDisplayName')
            $resultDirectory = Get-FirstProperty $result @('BackupDirectory', 'Path', 'Directory')
            $resultTime = Get-FirstProperty $result @('Timestamp', 'CreationTime', 'BackupTime', 'Time')

            Out-Envelope @{
                ok   = $true
                data = @{
                    backupId       = [string]$resultBackupId
                    gpoId          = $(if ($resultGpoId) { [string]$resultGpoId } else { $null })
                    gpoDisplayName = $(if ($resultName) { [string]$resultName } else { $null })
                    path           = $(if ($resultDirectory) { [string]$resultDirectory } else { $Path })
                    takenAt        = Format-Timestamp $resultTime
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

            if ($null -eq (Get-FirstProperty $gpo @('Id'))) {
                Out-Failure -Category 'UnexpectedOutput' `
                    -Message 'New-GPO returned an object with no identifier.' `
                    -Detail "Available properties: $(Get-PropertyNames $gpo)"
            }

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
                    id          = [string](Get-FirstProperty $result @('Id'))
                    displayName = [string](Get-FirstProperty $result @('DisplayName'))
                }
            }
        }

        'Link' {
            # New-GPLink makes a GPO start applying. It is the one Edict operation
            # whose effect is immediate and domain-wide, so the caller confirms it
            # explicitly; there is no diff to preview because a link is not part of
            # the GPO's contents (DECISIONS.md D3).
            $arguments = @{
                Guid   = [Guid]$GpoId
                Target = $Target
                Domain = $Domain
            }

            if (-not [string]::IsNullOrWhiteSpace($LinkEnabled)) { $arguments['LinkEnabled'] = $LinkEnabled }
            if (-not [string]::IsNullOrWhiteSpace($Enforced)) { $arguments['Enforced'] = $Enforced }

            $link = New-GPLink @arguments

            Out-Envelope @{
                ok   = $true
                data = @{ target = [string](Get-FirstProperty $link @('Target')) }
            }
        }

        'UpdateLink' {
            $arguments = @{
                Guid   = [Guid]$GpoId
                Target = $Target
                Domain = $Domain
            }

            if (-not [string]::IsNullOrWhiteSpace($LinkEnabled)) { $arguments['LinkEnabled'] = $LinkEnabled }
            if (-not [string]::IsNullOrWhiteSpace($Enforced)) { $arguments['Enforced'] = $Enforced }

            $link = Set-GPLink @arguments

            Out-Envelope @{
                ok   = $true
                data = @{ target = [string](Get-FirstProperty $link @('Target')) }
            }
        }

        'Unlink' {
            Remove-GPLink -Guid ([Guid]$GpoId) -Target $Target -Domain $Domain | Out-Null
            Out-Envelope @{ ok = $true; data = @{ target = $Target } }
        }

        'SetPermission' {
            # Security filtering is a permission on the GPO, not part of its
            # contents, so like a link this has no diff to preview (DECISIONS.md
            # D3). The caller confirms instead.
            #
            # -Replace is not optional. Without it Set-GPPermission only ever
            # raises a trustee's permission level and silently does nothing when
            # asked to lower one, which is exactly the case that matters here:
            # taking Apply away from Authenticated Users.
            $arguments = @{
                Guid            = [Guid]$GpoId
                TargetName      = $TrusteeName
                TargetType      = $TrusteeType
                PermissionLevel = $PermissionLevel
                Replace         = $true
                Domain          = $Domain
            }

            Set-GPPermission @arguments | Out-Null

            # Read the permissions back rather than reporting what we asked for.
            # What the directory now says is the only answer worth returning.
            $permissions = @()
            $permissionError = $null

            try {
                foreach ($p in @(Get-GPPermission -Guid ([Guid]$GpoId) -All -Domain $Domain)) {
                    $permissions += @{
                        trustee     = [string]$p.Trustee.Name
                        sid         = $(if ($p.Trustee.Sid) { [string]$p.Trustee.Sid } else { $null })
                        permission  = [string]$p.Permission
                        denied      = [bool]$p.Denied
                    }
                }
            }
            catch {
                $permissionError = $_.Exception.Message
            }

            Out-Envelope @{
                ok   = $true
                data = @{
                    trustee         = $TrusteeName
                    permissionLevel = $PermissionLevel
                    permissions     = $permissions
                    permissionError = $permissionError
                }
            }
        }

        'SetWmiFilter' {
            # There is no cmdlet for this. The GroupPolicy module exposes the WMI
            # filter as a settable property on the Gpo object, and the only way to
            # get a WmiFilter object to put in it is GPDomain.GetWmiFilter, which
            # takes a path rather than a GUID.
            #
            # If the path spelling is wrong this fails loudly with the path in the
            # detail, which is the point: a silently unassigned filter would leave a
            # GPO applying to machines it was meant to skip.
            $gpDomain = New-Object Microsoft.GroupPolicy.GPDomain($Domain)
            $gpo = $gpDomain.GetGpo([Guid]$GpoId)

            if ([string]::IsNullOrWhiteSpace($FilterId)) {
                $gpo.WmiFilter = $null
            }
            else {
                $id = $FilterId.Trim()
                if (-not $id.StartsWith('{')) { $id = '{' + $id + '}' }

                $path = 'MSFT_SomFilter.Domain="' + $Domain + '",ID="' + $id + '"'

                try {
                    $filter = $gpDomain.GetWmiFilter($path)
                }
                catch {
                    Out-Failure -Category 'UnexpectedOutput' `
                        -Message "The WMI filter '$id' could not be retrieved from the domain." `
                        -Detail "Path attempted: $path`n$($_ | Out-String)"
                }

                if ($null -eq $filter) {
                    Out-Failure -Category 'UnexpectedOutput' `
                        -Message "The WMI filter '$id' was not found in this domain." `
                        -Detail "Path attempted: $path"
                }

                $gpo.WmiFilter = $filter
            }

            # Read it back from a fresh object. What the directory says now is the
            # only answer worth returning.
            $confirmed = Get-GPO -Guid ([Guid]$GpoId) -Domain $Domain

            Out-Envelope @{
                ok   = $true
                data = @{
                    gpoId       = $GpoId
                    filterName  = $(if ($confirmed.WmiFilter) { [string]$confirmed.WmiFilter.Name } else { $null })
                    filterQuery = $(if ($confirmed.WmiFilter) { [string]$confirmed.WmiFilter.Description } else { $null })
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
