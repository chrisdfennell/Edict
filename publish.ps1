<#
.SYNOPSIS
    Produces a self-contained Edict build that can be copied to any domain member
    machine and run without installing anything.

.DESCRIPTION
    Output is a single executable plus appsettings.json and wwwroot. No .NET
    runtime is needed on the target; the only requirement is the Group Policy
    management tools (RSAT).

    Edict runs as the interactively signed-in administrator and never
    impersonates (DECISIONS.md D4), so it is launched by that person rather than
    installed as a service.

.EXAMPLE
    .\publish.ps1
    .\publish.ps1 -Output \\fileserver\tools\edict
#>
[CmdletBinding()]
param(
    [string] $Output = (Join-Path $PSScriptRoot 'artifacts/publish'),
    [ValidateSet('win-x64', 'win-arm64')]
    [string] $Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'

Write-Host "Publishing Edict ($Runtime) to $Output" -ForegroundColor Cyan

dotnet publish (Join-Path $PSScriptRoot 'src/Edict.Web/Edict.Web.csproj') `
    --configuration Release `
    --runtime $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    --output $Output

if ($LASTEXITCODE -ne 0) {
    throw "Publish failed with exit code $LASTEXITCODE."
}

Write-Host ''
Write-Host 'Done. To run it on the target machine:' -ForegroundColor Green
Write-Host '  1. Sign in as the administrator whose rights Edict should use.'
Write-Host '  2. Run Edict.Web.exe.'
Write-Host '  3. Browse to http://localhost:5187'
