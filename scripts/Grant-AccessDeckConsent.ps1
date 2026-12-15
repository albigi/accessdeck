#Requires -Version 7.0
<#
.SYNOPSIS
    Grants tenant-wide (admin) consent for the Microsoft Graph scopes used by AccessDeck and its scripts.

.DESCRIPTION
    The scripts and the cockpit sign in with the "Microsoft Graph Command Line Tools" public client
    (14d82eec-204b-4c2f-b7e8-296a70dab67e). Most of their delegated scopes need admin consent, and the Enterprise
    application's "Grant admin consent" button only grants the scopes the app declares statically (User.Read).

    This script merges the required scopes into the client's tenant-wide (AllPrincipals) delegated permission grant
    for Microsoft Graph, creating the grant when it does not exist. Existing scopes are kept. Run it once per tenant.

    Requirements: the signed-in account must hold an active Privileged Role Administrator or Global Administrator
    role (activate it on the cockpit PIM tab or with .\Invoke-PimActivation.ps1). The sign-in asks for
    DelegatedPermissionGrant.ReadWrite.All and Application.Read.All; accept the consent prompt.

.PARAMETER TenantId
    Tenant to grant consent in. Defaults to tenantId from the AccessDeck config (accessdeck.json) or ACCESSDECK_TENANT.

.PARAMETER Scope
    Additional delegated Graph scopes to grant.

.PARAMETER IncludeAppConsent
    Also grants Application.Read.All, DelegatedPermissionGrant.ReadWrite.All and AppRoleAssignment.ReadWrite.All,
    needed by Grant-AppConsent.ps1 and the cockpit's "App consent" tab. Opt-in because the Microsoft Graph Command
    Line Tools client is shared by every Graph PowerShell user in the tenant; the scopes are still bounded by each
    user's own directory role (Cloud Application Administrator, Application Administrator or Privileged Role
    Administrator), since they are delegated, not application permissions.

.EXAMPLE
    .\Grant-AccessDeckConsent.ps1

.EXAMPLE
    .\Grant-AccessDeckConsent.ps1 -TenantId contoso.onmicrosoft.com -WhatIf

.EXAMPLE
    .\Grant-AccessDeckConsent.ps1 -IncludeAppConsent
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$TenantId,
    [string[]]$Scope = @(),
    [switch]$IncludeAppConsent
)

$ErrorActionPreference = 'Stop'
$GraphCliAppId = '14d82eec-204b-4c2f-b7e8-296a70dab67e'
$MicrosoftGraphAppId = '00000003-0000-0000-c000-000000000000'
$Required = @(
    'User.Read'
    'User.ReadBasic.All'
    'RoleEligibilitySchedule.Read.Directory'
    'RoleAssignmentSchedule.ReadWrite.Directory'
    'RoleManagementPolicy.Read.Directory'
    'UserAuthenticationMethod.ReadWrite.All'
    'AuditLog.Read.All'   # TAP "Discover" (authentication methods registration report)
) + @(if ($IncludeAppConsent) {
    'Application.Read.All'
    'DelegatedPermissionGrant.ReadWrite.All'
    'AppRoleAssignment.ReadWrite.All'
}) + $Scope

if (-not $TenantId) {
    Import-Module (Join-Path $PSScriptRoot 'AccessDeck.Common.psm1')
    $TenantId = (Read-AccessDeckConfig).tenantId
    if (-not $TenantId) { throw 'Specify -TenantId (or set tenantId in accessdeck.json / ACCESSDECK_TENANT).' }
}

Import-Module Microsoft.Graph.Authentication -ErrorAction Stop
Write-Host "Signing in to Microsoft Graph (tenant $TenantId) as an administrator..." -ForegroundColor Cyan
Connect-MgGraph -TenantId $TenantId -Scopes 'DelegatedPermissionGrant.ReadWrite.All', 'Application.Read.All' -NoWelcome

function Get-ServicePrincipal([string]$AppId) {
    $r = Invoke-MgGraphRequest -Method GET -Uri "/v1.0/servicePrincipals?`$filter=appId eq '$AppId'&`$select=id,displayName"
    $r.value | Select-Object -First 1
}

$graph = Get-ServicePrincipal $MicrosoftGraphAppId
if (-not $graph) { throw 'Microsoft Graph service principal not found in the tenant.' }
$client = Get-ServicePrincipal $GraphCliAppId
if (-not $client) {
    # First use in this tenant: provision the Microsoft Graph Command Line Tools enterprise application.
    if (-not $PSCmdlet.ShouldProcess('Microsoft Graph Command Line Tools', 'Create service principal')) { return }
    $client = Invoke-MgGraphRequest -Method POST -Uri '/v1.0/servicePrincipals' -Body @{ appId = $GraphCliAppId }
}

$filter = "clientId eq '$($client.id)' and consentType eq 'AllPrincipals' and resourceId eq '$($graph.id)'"
$grant = (Invoke-MgGraphRequest -Method GET -Uri "/v1.0/oauth2PermissionGrants?`$filter=$filter").value | Select-Object -First 1
$current = @(if ($grant) { "$($grant.scope)".Split(' ', [StringSplitOptions]::RemoveEmptyEntries) })
$missing = @($Required | Where-Object { $_ -notin $current } | Select-Object -Unique)

if (-not $missing) {
    Write-Host "All required scopes are already granted for the organization: $($current -join ', ')" -ForegroundColor Green
    return
}

$scopes = (@($current) + $missing) -join ' '
if (-not $PSCmdlet.ShouldProcess("$($client.displayName) → Microsoft Graph", "Grant admin consent for $($missing -join ', ')")) { return }
if ($grant) {
    Invoke-MgGraphRequest -Method PATCH -Uri "/v1.0/oauth2PermissionGrants/$($grant.id)" -Body @{ scope = $scopes } | Out-Null
}
else {
    Invoke-MgGraphRequest -Method POST -Uri '/v1.0/oauth2PermissionGrants' -Body @{
        clientId = $client.id; consentType = 'AllPrincipals'; resourceId = $graph.id; scope = $scopes
    } | Out-Null
}
Write-Host "Granted admin consent for: $($missing -join ', ')" -ForegroundColor Green
Write-Host 'Restart the cockpit (or re-run the scripts); the next sign-in no longer asks for admin approval.' -ForegroundColor Yellow
