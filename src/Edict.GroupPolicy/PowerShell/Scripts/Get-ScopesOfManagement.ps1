# Every container a GPO can be linked to: the domain root, every organisational
# unit, and every site. Unlike the inventory script this returns containers with no
# links too, because those are exactly the ones an operator wants to link to.
#
# Fetch only, as ever: gPLink values come back verbatim and are parsed in C#.
#
# Expects $Domain from the caller's parameter prelude.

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
    $configNc = [string]$rootDse.Properties['configurationNamingContext'].Value

    $scopes = @()
    $problems = @()

    $searches = @(
        @{
            root   = "LDAP://$Domain/$defaultNc"
            filter = '(|(objectClass=domainDNS)(objectClass=organizationalUnit))'
        },
        @{
            root   = "LDAP://$Domain/CN=Sites,$configNc"
            filter = '(objectClass=site)'
        }
    )

    foreach ($search in $searches) {
        $searcher = $null
        try {
            $searchRoot = New-Object System.DirectoryServices.DirectoryEntry($search.root)
            $searcher = New-Object System.DirectoryServices.DirectorySearcher($searchRoot, $search.filter)
            $searcher.PageSize = 1000
            foreach ($p in @('distinguishedname', 'name', 'gplink', 'gpoptions', 'objectclass', 'canonicalname')) {
                [void] $searcher.PropertiesToLoad.Add($p)
            }

            foreach ($r in $searcher.FindAll()) {
                $classes = @($r.Properties['objectclass'])
                $type = 'Unknown'
                if ($classes -contains 'organizationalUnit') { $type = 'OrganizationalUnit' }
                elseif ($classes -contains 'domainDNS') { $type = 'Domain' }
                elseif ($classes -contains 'site') { $type = 'Site' }

                $gpOptions = Get-SearchProperty -Result $r -Name 'gpoptions'

                $scopes += @{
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
            $problems += "$($search.root): $($_.Exception.Message)"
        }
        finally {
            if ($searcher) { $searcher.Dispose() }
        }
    }

    Out-Envelope @{
        ok   = $true
        data = @{
            domain   = $Domain
            scopes   = $scopes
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
