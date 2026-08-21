<#
.SYNOPSIS
    Installs Edict as a Windows service reachable over HTTPS from anywhere on the
    domain.

.DESCRIPTION
    Edict runs under a named administrator's own account rather than a service
    account, so every LDAP and SYSVOL call it makes is genuinely that person's and
    the AD audit log names them (DECISIONS.md D12). Windows stores the password as
    an LSA secret; Edict never sees or stores it.

    The script is idempotent — running it again upgrades an existing install — and
    supports -WhatIf so you can see everything it would do before it does anything.

    It performs the following, each of which can be skipped:

      1. Copies the published build to -InstallPath.
      2. Finds or creates an HTTPS certificate for -Hostname, and grants the
         service account read access to its private key.
      3. Adds a DNS record for -Hostname on -DnsServer.          (-SkipDns)
      4. Registers the HTTP SPN against the service account.     (-SkipSpn)
      5. Opens the firewall for the chosen ports.                (-SkipFirewall)
      6. Writes appsettings.Production.json.
      7. Grants "Log on as a service" and creates the service.

.PARAMETER Hostname
    The name you will browse to, e.g. ad.contoso.com.

.PARAMETER ServiceAccount
    The administrator account Edict acts as, e.g. CONTOSO\gpo-admin.
    This is also the ONLY account allowed to use Edict: it refuses any other caller.

.EXAMPLE
    .\Install-Edict.ps1 -Hostname ad.contoso.com `
                        -ServiceAccount CONTOSO\gpo-admin -WhatIf

.EXAMPLE
    .\Install-Edict.ps1 -Hostname ad.contoso.com `
                        -ServiceAccount CONTOSO\gpo-admin
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory)]
    [string] $Hostname,

    [Parameter(Mandatory)]
    [string] $ServiceAccount,

    [string] $InstallPath = 'C:\Program Files\Edict',

    [string] $SourcePath,

    [string] $ServiceName = 'Edict',

    [int] $HttpPort = 80,

    [int] $HttpsPort = 443,

    [string] $IPAddress,

    [string] $DnsServer,

    [switch] $SkipDns,
    [switch] $SkipSpn,
    [switch] $SkipFirewall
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

function Write-Step {
    param([string] $Message)
    Write-Host ''
    Write-Host "==> $Message" -ForegroundColor Cyan
}

function Write-Note {
    param([string] $Message)
    Write-Host "    $Message"
}

function Write-Warn {
    param([string] $Message)
    Write-Warning $Message
}

# --- Preflight ---------------------------------------------------------------

Write-Step 'Checking prerequisites'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated PowerShell session.'
}

# The published package puts these scripts in deploy\ beside the app, so the parent
# folder is the source. In the source repository it is artifacts\publish instead.
if (-not $SourcePath) {
    $beside = Split-Path $PSScriptRoot -Parent

    $SourcePath = if (Test-Path (Join-Path $beside 'Edict.Web.exe')) {
        $beside
    }
    else {
        Join-Path $beside 'artifacts/publish'
    }
}

if (-not (Test-Path (Join-Path $SourcePath 'Edict.Web.exe'))) {
    throw "No published build at '$SourcePath'. Run publish.ps1 first, or pass -SourcePath."
}

if (-not (Get-Module -ListAvailable -Name GroupPolicy)) {
    throw 'The GroupPolicy module is not installed on this machine. Edict cannot work without it.'
}

try {
    $accountSid = (New-Object Security.Principal.NTAccount($ServiceAccount)).
        Translate([Security.Principal.SecurityIdentifier]).Value
}
catch {
    throw "Could not resolve '$ServiceAccount'. Use DOMAIN\username form."
}

# ProductType rather than Win32_ComputerSystem: a registry read needs no module,
# so it cannot drag CIM into a -WhatIf run.
#   LanmanNT = domain controller, ServerNT = member server, WinNT = workstation
$productType = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\ProductOptions').ProductType
$isDomainController = $productType -eq 'LanmanNT'

$role = switch ($productType) {
    'LanmanNT' { 'domain controller' }
    'ServerNT' { 'member server' }
    default { 'workstation' }
}

Write-Note "Installing on   : $env:COMPUTERNAME ($role)"
Write-Note "Service account : $ServiceAccount ($accountSid)"
Write-Note "Hostname        : $Hostname"
Write-Note "Source          : $SourcePath"
Write-Note "Install path    : $InstallPath"
Write-Note "Ports           : $HttpPort (redirects) / $HttpsPort (HTTPS)"

# Edict is installed on the machine this script runs on. Getting that wrong is
# easy and the symptoms are confusing, so say it plainly.
if ($productType -eq 'WinNT') {
    Write-Warn @"
$env:COMPUTERNAME is a workstation. Edict installs onto the machine this script
runs on, and is only reachable while that machine is powered on and connected.
If you meant to host Edict elsewhere, copy the published build and this deploy
folder to that machine and run the script there.
"@
}

# A dry run has no business asking for a Domain Admin password.
$credential = $null

if ($WhatIfPreference) {
    Write-Note 'Dry run: skipping the password prompt.'
}
else {
    $credential = Get-Credential -UserName $ServiceAccount `
        -Message "Password for $ServiceAccount. Windows stores this as an LSA secret; Edict never sees it."

    if ($credential.UserName -ne $ServiceAccount) {
        Write-Warn "Using '$($credential.UserName)' from the prompt rather than '$ServiceAccount'."
        $ServiceAccount = $credential.UserName
    }
}

# --- 1. Copy files -----------------------------------------------------------

Write-Step "Copying the build to $InstallPath"

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue

if ($service -and $service.Status -ne 'Stopped') {
    if ($PSCmdlet.ShouldProcess($ServiceName, 'Stop the existing service')) {
        Stop-Service -Name $ServiceName -Force
        Write-Note 'Stopped the running service.'
    }
}

if ($PSCmdlet.ShouldProcess($InstallPath, 'Copy published files')) {
    New-Item -ItemType Directory -Path $InstallPath -Force | Out-Null
    Copy-Item -Path (Join-Path $SourcePath '*') -Destination $InstallPath -Recurse -Force
    Write-Note 'Copied.'
}

$exePath = Join-Path $InstallPath 'Edict.Web.exe'

# --- 2. Certificate ----------------------------------------------------------

Write-Step "Finding or creating an HTTPS certificate for $Hostname"

$certificate = Get-ChildItem 'Cert:\LocalMachine\My' |
    Where-Object {
        $_.NotAfter -gt (Get-Date) -and
        $_.HasPrivateKey -and
        ($_.DnsNameList | ForEach-Object { $_.Unicode }) -contains $Hostname
    } |
    Sort-Object NotAfter -Descending |
    Select-Object -First 1

if ($certificate) {
    Write-Note "Using existing certificate $($certificate.Thumbprint), expires $($certificate.NotAfter.ToString('d'))."
}
elseif ($PSCmdlet.ShouldProcess($Hostname, 'Create a self-signed HTTPS certificate')) {
    $dnsNames = @($Hostname, [Net.Dns]::GetHostEntry($env:COMPUTERNAME).HostName, $env:COMPUTERNAME) |
        Select-Object -Unique

    $certificate = New-SelfSignedCertificate `
        -DnsName $dnsNames `
        -CertStoreLocation 'Cert:\LocalMachine\My' `
        -FriendlyName 'Edict' `
        -KeyExportPolicy NonExportable `
        -KeyUsage DigitalSignature, KeyEncipherment `
        -Type SSLServerAuthentication `
        -NotAfter (Get-Date).AddYears(5)

    Write-Note "Created self-signed certificate $($certificate.Thumbprint) for: $($dnsNames -join ', ')"

    $cerPath = Join-Path $InstallPath 'edict-https.cer'
    Export-Certificate -Cert $certificate -FilePath $cerPath -Force | Out-Null

    Write-Note "Exported the public certificate to $cerPath."
    Write-Note 'Distribute it to Trusted Root Certification Authorities via Group Policy,'
    Write-Note 'or browsers will warn on every visit.'
}

if ($certificate -and $PSCmdlet.ShouldProcess($ServiceAccount, 'Grant read access to the certificate private key')) {
    try {
        $rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($certificate)
        $keyFile = Join-Path $env:ProgramData "Microsoft\Crypto\Keys\$($rsa.Key.UniqueName)"

        if (Test-Path $keyFile) {
            $acl = Get-Acl $keyFile
            $rule = New-Object Security.AccessControl.FileSystemAccessRule(
                $ServiceAccount, 'Read', 'Allow')
            $acl.AddAccessRule($rule)
            Set-Acl -Path $keyFile -AclObject $acl
            Write-Note 'Granted the service account read access to the private key.'
        }
        else {
            Write-Warn "Could not locate the private key file for $($certificate.Thumbprint). If the service fails to start with a certificate error, grant $ServiceAccount read access to it manually."
        }
    }
    catch {
        Write-Warn "Could not set private key permissions: $($_.Exception.Message)"
        Write-Warn 'If the service fails to start with a certificate error, this is why.'
    }
}

# --- 3. DNS ------------------------------------------------------------------

if ($SkipDns) {
    Write-Step 'Skipping DNS (-SkipDns)'
}
elseif (-not (Get-Command Add-DnsServerResourceRecordA -ErrorAction SilentlyContinue)) {
    Write-Step 'Skipping DNS'
    Write-Note 'The DnsServer module is not available here. Add the record manually:'
    Write-Note "  $Hostname -> this machine"
}
else {
    Write-Step "Adding a DNS record for $Hostname"

    $zone = $Hostname.Substring($Hostname.IndexOf('.') + 1)
    $leaf = $Hostname.Substring(0, $Hostname.IndexOf('.'))

    # The DnsServer cmdlets are RSAT tools and will happily be present on a machine
    # that is not itself a DNS server, where they fail with RPC errors. Target the
    # logon server unless told otherwise.
    if (-not $DnsServer) {
        # LOGONSERVER arrives as \\NAME; Split-Path -Leaf strips the prefix.
        $DnsServer = if ($env:LOGONSERVER) { Split-Path $env:LOGONSERVER -Leaf } else { $env:COMPUTERNAME }
    }

    if (-not $IPAddress) {
        $IPAddress = (Get-NetIPAddress -AddressFamily IPv4 |
            Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' } |
            Select-Object -First 1).IPAddress
    }

    Write-Note "DNS server: $DnsServer"

    # DNS is a convenience, not a prerequisite. A failure here must not abort an
    # install that is otherwise fine — and these cmdlets surface connection
    # failures in a way -ErrorAction does not always suppress.
    try {
        $existingRecord = Get-DnsServerResourceRecord `
            -ComputerName $DnsServer -ZoneName $zone -Name $leaf -ErrorAction Stop

        if ($existingRecord) {
            Write-Note "A record for '$leaf' already exists in '$zone'. Leaving it alone."
        }
    }
    catch {
        $existingRecord = $null
    }

    if (-not $existingRecord) {
        if ($PSCmdlet.ShouldProcess("$Hostname -> $IPAddress on $DnsServer", 'Add DNS A record')) {
            try {
                Add-DnsServerResourceRecordA `
                    -ComputerName $DnsServer -ZoneName $zone -Name $leaf -IPv4Address $IPAddress -ErrorAction Stop
                Write-Note "Added $Hostname -> $IPAddress."
            }
            catch {
                Write-Warn "Could not add the DNS record on '$DnsServer': $($_.Exception.Message)"
                Write-Warn "Add it by hand, or re-run with -DnsServer <your DNS server>. Everything else continues."
            }
        }
    }
}

# --- 4. SPN ------------------------------------------------------------------

if ($SkipSpn) {
    Write-Step 'Skipping SPN (-SkipSpn)'
}
else {
    Write-Step "Registering the HTTP service principal name for $Hostname"

    $spn = "HTTP/$Hostname"

    # setspn writes diagnostics to stderr, and 2>&1 under $ErrorActionPreference
    # 'Stop' turns those into a terminating error. An SPN we cannot register is
    # not worth aborting an otherwise good install over — Kerberos falls back to
    # NTLM, which still authenticates — so relax the preference and judge by exit
    # code instead.
    $query = & {
        $ErrorActionPreference = 'Continue'
        # ToString() on the redirected stream yields the tool's own text rather
        # than PowerShell's full error-record rendering.
        & setspn.exe -Q $spn 2>&1 | ForEach-Object { $_.ToString() } | Out-String
    }

    if ($LASTEXITCODE -ne 0) {
        Write-Warn "Could not query service principal names (setspn exit code $LASTEXITCODE)."
        Write-Warn $query.Trim()
        Write-Warn 'Register it later, or Kerberos falls back to NTLM. Continuing.'
    }
    elseif ($query -match [regex]::Escape($spn)) {
        Write-Note "$spn is already registered:"
        Write-Note ($query -split "`n" | Where-Object { $_ -match 'CN=' } | Select-Object -First 1)
    }
    elseif ($PSCmdlet.ShouldProcess("$spn on $ServiceAccount", 'Register SPN')) {
        $result = & {
            $ErrorActionPreference = 'Continue'
            & setspn.exe -S $spn $ServiceAccount 2>&1 | ForEach-Object { $_.ToString() } | Out-String
        }

        if ($LASTEXITCODE -eq 0) {
            Write-Note "Registered $spn."
        }
        else {
            Write-Warn "Could not register $spn. Kerberos will fall back to NTLM, which still authenticates."
            Write-Warn $result.Trim()
        }
    }
}

# --- 5. Firewall -------------------------------------------------------------

if ($SkipFirewall) {
    Write-Step 'Skipping firewall (-SkipFirewall)'
}
else {
    Write-Step 'Opening the firewall on the domain profile'

    foreach ($rule in @(
            @{ Name = 'Edict (HTTPS)'; Port = $HttpsPort },
            @{ Name = 'Edict (HTTP redirect)'; Port = $HttpPort })) {

        if ($PSCmdlet.ShouldProcess("$($rule.Name) TCP $($rule.Port)", 'Create firewall rule')) {
            Get-NetFirewallRule -DisplayName $rule.Name -ErrorAction SilentlyContinue |
                Remove-NetFirewallRule -ErrorAction SilentlyContinue

            New-NetFirewallRule `
                -DisplayName $rule.Name `
                -Direction Inbound `
                -Protocol TCP `
                -LocalPort $rule.Port `
                -Action Allow `
                -Profile Domain | Out-Null

            Write-Note "$($rule.Name) on TCP $($rule.Port), domain profile only."
        }
    }
}

# --- 6. Configuration --------------------------------------------------------

Write-Step 'Writing appsettings.Production.json'

$configuration = [ordered]@{
    Kestrel     = [ordered]@{
        Endpoints = [ordered]@{
            Http  = [ordered]@{ Url = "http://*:$HttpPort" }
            Https = [ordered]@{
                Url         = "https://*:$HttpsPort"
                Certificate = [ordered]@{
                    Subject       = $Hostname
                    Store         = 'My'
                    Location      = 'LocalMachine'
                    AllowInvalid  = $true
                }
            }
        }
    }
    Edict       = [ordered]@{ HttpsPort = $HttpsPort }
    GroupPolicy = [ordered]@{ Domain = ''; TimeoutSeconds = 120 }
}

$configPath = Join-Path $InstallPath 'appsettings.Production.json'

if ($PSCmdlet.ShouldProcess($configPath, 'Write configuration')) {
    $configuration | ConvertTo-Json -Depth 8 | Set-Content -Path $configPath -Encoding UTF8
    Write-Note "Wrote $configPath."
}

# --- 7. Service --------------------------------------------------------------

Write-Step 'Granting "Log on as a service"'

if ($PSCmdlet.ShouldProcess($ServiceAccount, 'Grant SeServiceLogonRight')) {
    $exportPath = Join-Path $env:TEMP 'edict-rights-export.inf'
    $importPath = Join-Path $env:TEMP 'edict-rights-import.inf'

    try {
        & secedit.exe /export /cfg $exportPath /areas USER_RIGHTS | Out-Null

        $current = (Get-Content $exportPath | Where-Object { $_ -like 'SeServiceLogonRight*' })

        if ($current -and $current -match [regex]::Escape($accountSid)) {
            Write-Note 'Already granted.'
        }
        else {
            $accounts = if ($current) {
                ($current -split '=', 2)[1].Trim() + ",*$accountSid"
            }
            else {
                "*$accountSid"
            }

            @(
                '[Unicode]'
                'Unicode=yes'
                '[Version]'
                'signature="$CHICAGO$"'
                'Revision=1'
                '[Privilege Rights]'
                "SeServiceLogonRight = $accounts"
            ) | Set-Content -Path $importPath -Encoding Unicode

            & secedit.exe /configure /db secedit.sdb /cfg $importPath /areas USER_RIGHTS | Out-Null
            Write-Note 'Granted.'
        }
    }
    catch {
        Write-Warn "Could not grant the right automatically: $($_.Exception.Message)"
        Write-Warn 'Grant it manually, or the service will not start.'
    }
    finally {
        Remove-Item $exportPath, $importPath -ErrorAction SilentlyContinue
    }
}

Write-Step "Installing the $ServiceName service"

if ($service) {
    if ($PSCmdlet.ShouldProcess($ServiceName, 'Remove the existing service')) {
        & sc.exe delete $ServiceName | Out-Null
        Start-Sleep -Seconds 2
        Write-Note 'Removed the previous service registration.'
    }
}

if ($PSCmdlet.ShouldProcess($ServiceName, "Create the service running as $ServiceAccount")) {
    New-Service `
        -Name $ServiceName `
        -BinaryPathName "`"$exePath`"" `
        -DisplayName 'Edict — Group Policy authoring' `
        -Description "Group Policy authoring tool. Runs as $ServiceAccount so that domain changes are attributed to that account." `
        -StartupType Automatic `
        -Credential $credential | Out-Null

    & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null

    Write-Note 'Created.'
}

if ($PSCmdlet.ShouldProcess($ServiceName, 'Start the service')) {
    Start-Service -Name $ServiceName
    Start-Sleep -Seconds 3

    $started = Get-Service -Name $ServiceName
    Write-Note "Service status: $($started.Status)"

    if ($started.Status -ne 'Running') {
        Write-Warn 'The service did not start. Check the Application event log for source "Edict".'
    }
}

# --- Done --------------------------------------------------------------------

Write-Host ''

if ($WhatIfPreference) {
    # Saying "Installed." after a dry run is a lie that costs an afternoon.
    Write-Host 'Dry run complete. NOTHING WAS CHANGED.' -ForegroundColor Yellow
    Write-Host ''
    Write-Host '  No files were copied, no service was created, no DNS record was added.'
    Write-Host '  Re-run the same command without -WhatIf to install for real.'
    Write-Host ''
}
else {
    Write-Host 'Installed.' -ForegroundColor Green
    Write-Host ''
    Write-Host "  Browse to: https://$Hostname" -ForegroundColor Green
    Write-Host ''
    Write-Host "  Only $ServiceAccount can use Edict. Any other authenticated caller is"
    Write-Host '  refused and logged by name — that is the whole access control model.'
    Write-Host ''
}

if ($isDomainController) {
    Write-Warn @"
This machine is a domain controller, and user rights on a DC are typically
governed by the Default Domain Controllers Policy. If that GPO defines
"Log on as a service", the local grant made above will be reverted at the next
policy refresh (within roughly two hours) and the service will stop starting.

Check with:
    gpresult /scope computer /v | Select-String "Log on as a service"

If it is defined there, add $ServiceAccount to it in the
Default Domain Controllers Policy instead of relying on the local grant.
"@
}
