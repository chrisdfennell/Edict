# Every WMI filter defined in the domain.
#
# The GroupPolicy module has no cmdlet for this — it can only tell you which
# filter a GPO already uses — so the filters are read straight out of the
# directory, where they live as msWMI-Som objects under
# CN=SOM,CN=WMIPolicy,CN=System.
#
# The query itself is in msWMI-Parm2, in a length-prefixed composite format:
#
#     1;3;10;49;WQL;root\CIMv2;SELECT * FROM Win32_OperatingSystem WHERE ...;
#
# The lengths are pulled apart in C# rather than here; this returns the raw value
# alongside everything else, because a filter whose query we cannot parse is still
# a filter the operator may want to assign.
#
# Fetch only. Expects $Domain from the caller's parameter prelude.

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

function Get-SearchProperty {
    param($Result, [string] $Name)
    if ($Result.Properties.Contains($Name) -and $Result.Properties[$Name].Count -gt 0) {
        return $Result.Properties[$Name][0]
    }
    return $null
}

try {
    if ([string]::IsNullOrWhiteSpace($Domain)) { $Domain = $env:USERDNSDOMAIN }
    if ([string]::IsNullOrWhiteSpace($Domain)) {
        Out-Failure -Category 'DomainUnavailable' -Message 'No domain was configured and this machine does not report a domain.'
    }

    $rootDse = New-Object System.DirectoryServices.DirectoryEntry("LDAP://$Domain/RootDSE")
    $defaultNc = [string]$rootDse.Properties['defaultNamingContext'].Value

    $filters = @()
    $problems = @()

    $container = "LDAP://$Domain/CN=SOM,CN=WMIPolicy,CN=System,$defaultNc"

    $searcher = $null
    try {
        $searchRoot = New-Object System.DirectoryServices.DirectoryEntry($container)
        $searcher = New-Object System.DirectoryServices.DirectorySearcher($searchRoot, '(objectClass=msWMI-Som)')
        $searcher.PageSize = 500

        foreach ($p in @('distinguishedname', 'mswmi-id', 'mswmi-name', 'mswmi-parm1', 'mswmi-parm2', 'mswmi-author', 'whenchanged')) {
            [void] $searcher.PropertiesToLoad.Add($p)
        }

        foreach ($r in $searcher.FindAll()) {
            $changed = Get-SearchProperty -Result $r -Name 'whenchanged'

            $filters += @{
                id                = [string](Get-SearchProperty -Result $r -Name 'mswmi-id')
                name              = [string](Get-SearchProperty -Result $r -Name 'mswmi-name')
                description       = [string](Get-SearchProperty -Result $r -Name 'mswmi-parm1')
                rawQuery          = [string](Get-SearchProperty -Result $r -Name 'mswmi-parm2')
                author            = [string](Get-SearchProperty -Result $r -Name 'mswmi-author')
                distinguishedName = [string](Get-SearchProperty -Result $r -Name 'distinguishedname')
                changedAt         = $(if ($changed) { ([datetime]$changed).ToUniversalTime().ToString('o') } else { $null })
            }
        }
    }
    catch {
        # A domain with no WMI filters has no SOM container at all, which is not a
        # problem worth reporting as one.
        if ($_.Exception.Message -match 'does not exist|There is no such object') {
            $problems += "No WMI filter container in this domain; none have ever been created."
        }
        else {
            $problems += "$($container): $($_.Exception.Message)"
        }
    }
    finally {
        if ($searcher) { $searcher.Dispose() }
    }

    Out-Envelope @{
        ok   = $true
        data = @{
            domain   = $Domain
            filters  = $filters
            problems = $problems
        }
    }

    exit 0
}
catch {
    $message = $_.Exception.Message
    $category = 'Unknown'

    if ($message -match 'access is denied|permission') { $category = 'AccessDenied' }
    elseif ($message -match 'server is not operational|does not exist|could not be contacted') { $category = 'DomainUnavailable' }

    Out-Failure -Category $category -Message $message -Detail ($_ | Out-String)
}
