# Reads every GPO in the domain plus every scope of management that carries a
# gPLink. Fetch only: no parsing, no formatting, no interpretation. gPLink values
# are returned verbatim and parsed in C# where they can be unit tested. See
# DECISIONS.md D7.
#
# Expects $Domain to be supplied by the caller's parameter prelude.
#
# Emits exactly one JSON envelope on stdout:
#   {"ok":true,"data":{...}}  or  {"ok":false,"error":{"category":...}}

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

function Out-Envelope {
    param([hashtable] $Envelope)
    [Console]::Out.Write(($Envelope | ConvertTo-Json -Depth 12 -Compress))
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
    if (-not (Get-Module -ListAvailable -Name GroupPolicy)) {
        Out-Failure -Category 'ModuleMissing' -Message 'The GroupPolicy PowerShell module is not installed on this machine.'
    }

    Import-Module GroupPolicy -ErrorAction Stop | Out-Null

    if ([string]::IsNullOrWhiteSpace($Domain)) { $Domain = $env:USERDNSDOMAIN }
    if ([string]::IsNullOrWhiteSpace($Domain)) {
        Out-Failure -Category 'DomainUnavailable' -Message 'No domain was configured and this machine does not report a domain.'
    }

    try {
        $gpoList = @(Get-GPO -All -Domain $Domain)
    }
    catch {
        $message = $_.Exception.Message
        $category = 'DomainUnavailable'
        if ($message -match 'access is denied|permission') { $category = 'AccessDenied' }
        Out-Failure -Category $category -Message "Could not enumerate GPOs in '$Domain'." -Detail $message
    }

    $gpos = @(foreach ($g in $gpoList) {
        $permissions = @()
        $permissionError = $null

        try {
            $permissions = @(Get-GPPermission -Guid $g.Id -All -Domain $Domain | ForEach-Object {
                $sid = $null
                if ($_.Trustee -and $_.Trustee.Sid) { $sid = [string]$_.Trustee.Sid.Value }
                @{
                    trustee    = $(if ($_.Trustee) { [string]$_.Trustee.Name } else { $null })
                    sid        = $sid
                    permission = [string]$_.Permission
                    denied     = [bool]$_.Denied
                }
            })
        }
        catch {
            # A GPO whose ACL we cannot read is still reported. Dropping it would
            # hide exactly the object an operator needs to know about.
            $permissionError = $_.Exception.Message
        }

        @{
            id                    = $g.Id.ToString()
            displayName           = [string]$g.DisplayName
            description           = $(if ($g.Description) { [string]$g.Description } else { $null })
            owner                 = $(if ($g.Owner) { [string]$g.Owner } else { $null })
            domainName            = [string]$g.DomainName
            creationTime          = $g.CreationTime.ToString('o')
            modificationTime      = $g.ModificationTime.ToString('o')
            gpoStatus             = [string]$g.GpoStatus
            computerDsVersion     = [int]$g.Computer.DSVersion
            computerSysvolVersion = [int]$g.Computer.SysvolVersion
            userDsVersion         = [int]$g.User.DSVersion
            userSysvolVersion     = [int]$g.User.SysvolVersion
            wmiFilterName         = $(if ($g.WmiFilter) { [string]$g.WmiFilter.Name } else { $null })
            wmiFilterDescription  = $(if ($g.WmiFilter) { [string]$g.WmiFilter.Description } else { $null })
            permissions           = $permissions
            permissionError       = $permissionError
        }
    })

    # --- Scopes of management -------------------------------------------------
    # One subtree search over the domain naming context and one over the sites
    # container, rather than N per-GPO XML reports. See DECISIONS.md D8.

    $soms = @()
    $somErrors = @()

    try {
        $rootDse   = New-Object System.DirectoryServices.DirectoryEntry("LDAP://$Domain/RootDSE")
        $defaultNc = [string]$rootDse.Properties['defaultNamingContext'].Value
        $configNc  = [string]$rootDse.Properties['configurationNamingContext'].Value

        $scopes = @(
            @{
                root   = "LDAP://$Domain/$defaultNc"
                filter = '(&(gPLink=*)(|(objectClass=domainDNS)(objectClass=organizationalUnit)))'
            },
            @{
                root   = "LDAP://$Domain/CN=Sites,$configNc"
                filter = '(&(gPLink=*)(objectClass=site))'
            }
        )

        foreach ($scope in $scopes) {
            $searcher = $null
            try {
                $searchRoot = New-Object System.DirectoryServices.DirectoryEntry($scope.root)
                $searcher = New-Object System.DirectoryServices.DirectorySearcher($searchRoot, $scope.filter)
                $searcher.PageSize = 500
                foreach ($p in @('distinguishedname', 'name', 'gplink', 'gpoptions', 'objectclass', 'canonicalname')) {
                    [void] $searcher.PropertiesToLoad.Add($p)
                }

                foreach ($r in $searcher.FindAll()) {
                    $classes = @($r.Properties['objectclass'])
                    $type = 'Unknown'
                    if ($classes -contains 'organizationalUnit')  { $type = 'OrganizationalUnit' }
                    elseif ($classes -contains 'domainDNS')       { $type = 'Domain' }
                    elseif ($classes -contains 'site')            { $type = 'Site' }

                    $gpOptions = Get-SearchProperty -Result $r -Name 'gpoptions'

                    $soms += @{
                        distinguishedName = [string](Get-SearchProperty -Result $r -Name 'distinguishedname')
                        name              = [string](Get-SearchProperty -Result $r -Name 'name')
                        canonicalName     = [string](Get-SearchProperty -Result $r -Name 'canonicalname')
                        gpLink            = [string](Get-SearchProperty -Result $r -Name 'gplink')
                        blocksInheritance = [bool]($null -ne $gpOptions -and ([int]$gpOptions -band 1) -eq 1)
                        type              = $type
                    }
                }
            }
            catch {
                $somErrors += "$($scope.root): $($_.Exception.Message)"
            }
            finally {
                if ($searcher) { $searcher.Dispose() }
            }
        }
    }
    catch {
        $somErrors += $_.Exception.Message
    }

    Out-Envelope @{
        ok   = $true
        data = @{
            domain    = $Domain
            gpos      = $gpos
            soms      = $soms
            somErrors = $somErrors
        }
    }
    exit 0
}
catch {
    Out-Failure -Category 'Unknown' -Message $_.Exception.Message -Detail ($_ | Out-String)
}
