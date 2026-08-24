# Finds users, groups and computers to put in a GPO's security filtering.
#
# Uses ambiguous name resolution, which is what the object picker in GPMC uses:
# one term matches against name, display name, sAMAccountName, and the parts of a
# person's name, so "chris f" and "cfennell" both find the same account.
#
# Well-known principals are added by hand. They are not directory objects, so no
# search will ever return them, but "Authenticated Users" is the single most
# common trustee in a GPO's security filtering and leaving it unfindable would
# make the picker useless for the most ordinary case.
#
# Fetch only. Expects $Domain and $Term from the caller's parameter prelude.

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

# Escapes the LDAP filter metacharacters. A term is operator input and must not be
# able to change the shape of the filter it lands in.
function Format-LdapValue {
    param([string] $Value)

    $builder = New-Object System.Text.StringBuilder
    foreach ($c in $Value.ToCharArray()) {
        switch ($c) {
            '\' { [void] $builder.Append('\5c') }
            '*' { [void] $builder.Append('\2a') }
            '(' { [void] $builder.Append('\28') }
            ')' { [void] $builder.Append('\29') }
            "`0" { [void] $builder.Append('\00') }
            '/' { [void] $builder.Append('\2f') }
            default { [void] $builder.Append($c) }
        }
    }

    return $builder.ToString()
}

try {
    if ([string]::IsNullOrWhiteSpace($Domain)) { $Domain = $env:USERDNSDOMAIN }
    if ([string]::IsNullOrWhiteSpace($Domain)) {
        Out-Failure -Category 'DomainUnavailable' -Message 'No domain was configured and this machine does not report a domain.'
    }

    if ([string]::IsNullOrWhiteSpace($Term)) {
        Out-Envelope @{ ok = $true; data = @{ principals = @(); truncated = $false } }
        exit 0
    }

    $term = $Term.Trim()
    $principals = @()

    # Well-known principals first: they are the common answer, and they cost nothing.
    $wellKnown = @(
        @{ name = 'Authenticated Users'; sid = 'S-1-5-11'; type = 'Group' },
        @{ name = 'Everyone'; sid = 'S-1-1-0'; type = 'Group' },
        @{ name = 'INTERACTIVE'; sid = 'S-1-5-4'; type = 'Group' },
        @{ name = 'ENTERPRISE DOMAIN CONTROLLERS'; sid = 'S-1-5-9'; type = 'Group' }
    )

    foreach ($w in $wellKnown) {
        if ($w.name -like "*$term*") {
            $principals += @{
                name              = $w.name
                accountName       = $w.name
                distinguishedName = $null
                sid               = $w.sid
                type              = $w.type
                wellKnown         = $true
            }
        }
    }

    $searcher = $null
    try {
        $root = New-Object System.DirectoryServices.DirectoryEntry("LDAP://$Domain")
        $filter = "(&(|(objectCategory=person)(objectCategory=group)(objectCategory=computer))(anr=$(Format-LdapValue $term)))"

        $searcher = New-Object System.DirectoryServices.DirectorySearcher($root, $filter)
        $searcher.PageSize = 200
        $searcher.SizeLimit = 201
        foreach ($p in @('distinguishedname', 'name', 'samaccountname', 'objectsid', 'objectclass', 'displayname')) {
            [void] $searcher.PropertiesToLoad.Add($p)
        }

        $found = @($searcher.FindAll())

        foreach ($r in $found | Select-Object -First 200) {
            $classes = @($r.Properties['objectclass'])

            # Order matters: a computer is also a user in the directory's own terms.
            $type = 'User'
            if ($classes -contains 'computer') { $type = 'Computer' }
            elseif ($classes -contains 'group') { $type = 'Group' }

            $sid = $null
            $raw = Get-SearchProperty -Result $r -Name 'objectsid'
            if ($raw) {
                try { $sid = (New-Object System.Security.Principal.SecurityIdentifier($raw, 0)).Value } catch { }
            }

            $principals += @{
                name              = [string](Get-SearchProperty -Result $r -Name 'name')
                accountName       = [string](Get-SearchProperty -Result $r -Name 'samaccountname')
                distinguishedName = [string](Get-SearchProperty -Result $r -Name 'distinguishedname')
                sid               = $sid
                type              = $type
                wellKnown         = $false
            }
        }

        Out-Envelope @{
            ok   = $true
            data = @{
                principals = $principals
                truncated  = ($found.Count -gt 200)
            }
        }
    }
    finally {
        if ($searcher) { $searcher.Dispose() }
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
