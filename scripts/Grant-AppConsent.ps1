#Requires -Version 7.0
<#
.SYNOPSIS
    Grants or revokes tenant-wide admin consent for specific delegated or application permissions of an existing
    enterprise app, for any API.

.DESCRIPTION
    Generalizes Grant-AccessDeckConsent.ps1 to any enterprise app (service principal) and any API: it merges the
    requested delegated permissions into the client's tenant-wide (AllPrincipals) oauth2PermissionGrant for the API,
    and/or adds application permission (app role) assignments. Existing permissions are kept; use -Revoke to remove
    the given ones instead.

    AccessDeck never creates service principals: both the app and the API must already exist as enterprise
    applications in the tenant (sign in to the app once, or add it in Entra, if it does not).

    Requirements: the signed-in account must hold an active Cloud Application Administrator or Application
    Administrator role for any API other than Microsoft Graph application permissions, which need Privileged Role
    Administrator (activate on the cockpit PIM tab or with .\Invoke-PimActivation.ps1). The sign-in asks for
    Application.Read.All, DelegatedPermissionGrant.ReadWrite.All and AppRoleAssignment.ReadWrite.All.

.PARAMETER App
    The client app to grant or revoke consent for: its application (client) id, service principal object id, or
    exact display name.

.PARAMETER Scope
    Delegated permission values (from the API's oauth2PermissionScopes) to grant, or revoke with -Revoke.

.PARAMETER AppRole
    Application permission values (from the API's appRoles) to grant, or revoke with -Revoke.

.PARAMETER Api
    The API whose permissions are granted: its application id, service principal object id, or exact display name.
    Defaults to Microsoft Graph.

.PARAMETER Revoke
    Removes the given -Scope / -AppRole instead of granting them.

.PARAMETER TenantId
    Tenant to sign in to. Defaults to tenantId from the AccessDeck config (accessdeck.json) or ACCESSDECK_TENANT.

.EXAMPLE
    .\Grant-AppConsent.ps1 -App 14d82eec-204b-4c2f-b7e8-296a70dab67e -Scope Policy.Read.All, User.Read

.EXAMPLE
    .\Grant-AppConsent.ps1 -App 'Contoso HR Sync' -AppRole User.Read.All

.EXAMPLE
    .\Grant-AppConsent.ps1 -App 'Contoso HR Sync' -Api 'Contoso API' -Scope access_as_user

.EXAMPLE
    .\Grant-AppConsent.ps1 -App 'Contoso HR Sync' -AppRole User.Read.All -Revoke
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [string]$App,

    [string[]]$Scope = @(),

    [string[]]$AppRole = @(),

    # Microsoft Graph.
    [string]$Api = '00000003-0000-0000-c000-000000000000',

    [switch]$Revoke,

    [string]$TenantId
)

$ErrorActionPreference = 'Stop'
if (-not $Scope -and -not $AppRole) { throw 'Specify at least one of -Scope or -AppRole.' }

Import-Module (Join-Path $PSScriptRoot 'AccessDeck.Common.psm1')
if (-not $TenantId) {
    $TenantId = (Read-AccessDeckConfig).tenantId
    if (-not $TenantId) { throw 'Specify -TenantId (or set tenantId in accessdeck.json / ACCESSDECK_TENANT).' }
}

Import-Module Microsoft.Graph.Authentication -ErrorAction Stop
Write-Host "Signing in to Microsoft Graph (tenant $TenantId)..." -ForegroundColor Cyan
Connect-MgGraph -TenantId $TenantId -Scopes 'Application.Read.All', 'DelegatedPermissionGrant.ReadWrite.All', 'AppRoleAssignment.ReadWrite.All' -NoWelcome

function Invoke-Graph {
    # Invoke-MgGraphRequest that returns $null on a 404 with -IgnoreNotFound and adds a role hint on 403s.
    param([string]$Method, [string]$Uri, $Body, [switch]$IgnoreNotFound)
    $request = @{ Method = $Method; Uri = $Uri }
    if ($null -ne $Body) { $request.Body = $Body }
    try { Invoke-MgGraphRequest @request }
    catch {
        $status = "$($_.Exception.Response.StatusCode)"
        if ($IgnoreNotFound -and $status -eq 'NotFound') { return $null }
        $detail = if ($_.ErrorDetails.Message) { $_.ErrorDetails.Message } else { $_.Exception.Message }
        $hint = if ($status -eq 'Forbidden' -or $detail -match 'Authorization_RequestDenied') {
            ' Requires Cloud Application Administrator or Application Administrator (Privileged Role Administrator for Microsoft Graph application permissions).'
        }
        throw "$Method $Uri failed: $detail$hint"
    }
}

function Resolve-ServicePrincipal {
    # Resolves an app by application (client) id, service principal object id or exact display name.
    # Never creates one: throws when no matching service principal exists in the tenant.
    param([string]$Identity, [string]$Role)
    $select = 'id,appId,displayName,oauth2PermissionScopes,appRoles'
    $sp = if ($Identity -match '^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$') {
        $byAppId = (Invoke-Graph GET "/v1.0/servicePrincipals?`$filter=appId eq '$Identity'&`$select=$select").value | Select-Object -First 1
        if ($byAppId) { $byAppId } else { Invoke-Graph GET "/v1.0/servicePrincipals/$Identity`?`$select=$select" -IgnoreNotFound }
    }
    else {
        $filter = [uri]::EscapeDataString("displayName eq '$($Identity.Replace("'", "''"))'")
        $found = @((Invoke-Graph GET "/v1.0/servicePrincipals?`$filter=$filter&`$select=$select").value)
        if ($found.Count -gt 1) {
            throw "$($found.Count) service principals are named '$Identity'. Pass the app id instead: $($found.appId -join ', ')."
        }
        $found | Select-Object -First 1
    }
    if (-not $sp) {
        throw "No service principal found for $Role '$Identity' in this tenant. AccessDeck never creates enterprise apps " +
            'or app registrations; sign in to the app once, or add it in Entra, then retry.'
    }
    return $sp
}

$client = Resolve-ServicePrincipal $App 'app'
$api = Resolve-ServicePrincipal $Api 'API'

if ($Scope) {
    $catalog = @($api.oauth2PermissionScopes.value)
    foreach ($s in $Scope) {
        if ($s -notin $catalog) { throw "Unknown delegated permission '$s' for API '$($api.displayName)'." }
    }

    # Filtered on the server: an app can have many per-user grants, and only the first page comes back.
    $filter = "clientId eq '$($client.id)' and consentType eq 'AllPrincipals' and resourceId eq '$($api.id)'"
    $grant = (Invoke-Graph GET "/v1.0/oauth2PermissionGrants?`$filter=$filter").value | Select-Object -First 1
    $current = @(if ($grant) { "$($grant.scope)".Split(' ', [StringSplitOptions]::RemoveEmptyEntries) })

    if ($Revoke) {
        foreach ($s in $Scope | Where-Object { $_ -notin $current }) {
            Write-Host "Skipped '$s' (delegated): not currently granted to $($client.displayName) for $($api.displayName)." -ForegroundColor Yellow
        }
        $toRemove = @($Scope | Where-Object { $_ -in $current })
        if ($toRemove) {
            $remaining = @($current | Where-Object { $_ -notin $toRemove })
            $action = "Revoke delegated permission(s) $($toRemove -join ', ') for $($api.displayName)"
            if ($PSCmdlet.ShouldProcess("$($client.displayName) -> $($api.displayName)", $action)) {
                if ($remaining) { Invoke-Graph PATCH "/v1.0/oauth2PermissionGrants/$($grant.id)" @{ scope = $remaining -join ' ' } | Out-Null }
                else { Invoke-Graph DELETE "/v1.0/oauth2PermissionGrants/$($grant.id)" | Out-Null }
                Write-Host "Revoked delegated permission(s) for $($client.displayName) -> $($api.displayName): $($toRemove -join ', ')" -ForegroundColor Green
            }
        }
    }
    else {
        foreach ($s in $Scope | Where-Object { $_ -in $current }) {
            Write-Host "Skipped '$s' (delegated): already granted to $($client.displayName) for $($api.displayName)." -ForegroundColor Yellow
        }
        $missing = @($Scope | Where-Object { $_ -notin $current } | Select-Object -Unique)
        if ($missing) {
            $union = (@($current) + $missing) -join ' '
            $action = "Grant delegated permission(s) $($missing -join ', ') for $($api.displayName)"
            if ($PSCmdlet.ShouldProcess("$($client.displayName) -> $($api.displayName)", $action)) {
                if ($grant) { Invoke-Graph PATCH "/v1.0/oauth2PermissionGrants/$($grant.id)" @{ scope = $union } | Out-Null }
                else {
                    Invoke-Graph POST '/v1.0/oauth2PermissionGrants' @{
                        clientId = $client.id; consentType = 'AllPrincipals'; resourceId = $api.id; scope = $union
                    } | Out-Null
                }
                Write-Host "Granted delegated permission(s) for $($client.displayName) -> $($api.displayName): $($missing -join ', ')" -ForegroundColor Green
            }
        }
    }
}

if ($AppRole) {
    $catalog = @($api.appRoles | Where-Object { $_.allowedMemberTypes -contains 'Application' })
    $roles = @($AppRole | ForEach-Object {
            $name = $_
            $role = $catalog | Where-Object { $_.value -eq $name } | Select-Object -First 1
            if (-not $role) { throw "Unknown application permission '$name' for API '$($api.displayName)'." }
            $role
        })
    $assigned = @()
    $uri = "/v1.0/servicePrincipals/$($client.id)/appRoleAssignments"
    while ($uri) {
        $page = Invoke-Graph GET $uri
        $assigned += @($page.value | Where-Object { $_.resourceId -eq $api.id })
        $uri = $page.'@odata.nextLink'
    }

    foreach ($role in $roles) {
        $assignment = $assigned | Where-Object { $_.appRoleId -eq $role.id } | Select-Object -First 1
        if ($Revoke) {
            if (-not $assignment) {
                Write-Host "Skipped '$($role.value)' (application): not currently assigned to $($client.displayName) for $($api.displayName)." -ForegroundColor Yellow
                continue
            }
            $action = "Revoke application permission $($role.value) for $($api.displayName)"
            if ($PSCmdlet.ShouldProcess("$($client.displayName) -> $($api.displayName)", $action)) {
                Invoke-Graph DELETE "/v1.0/servicePrincipals/$($api.id)/appRoleAssignedTo/$($assignment.id)" | Out-Null
                Write-Host "Revoked application permission for $($client.displayName) -> $($api.displayName): $($role.value)" -ForegroundColor Green
            }
        }
        else {
            if ($assignment) {
                Write-Host "Skipped '$($role.value)' (application): already assigned to $($client.displayName) for $($api.displayName)." -ForegroundColor Yellow
                continue
            }
            $action = "Grant application permission $($role.value) for $($api.displayName)"
            if ($PSCmdlet.ShouldProcess("$($client.displayName) -> $($api.displayName)", $action)) {
                Invoke-Graph POST "/v1.0/servicePrincipals/$($api.id)/appRoleAssignedTo" @{
                    principalId = $client.id; resourceId = $api.id; appRoleId = $role.id
                } | Out-Null
                Write-Host "Granted application permission for $($client.displayName) -> $($api.displayName): $($role.value)" -ForegroundColor Green
            }
        }
    }
}
