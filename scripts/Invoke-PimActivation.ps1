#Requires -Version 7.0
<#
.SYNOPSIS
    Activates (or deactivates) Entra ID and Azure resource PIM role eligibilities declared in a JSON config.

.DESCRIPTION
    Entra ID roles are activated through Microsoft Graph (session from Microsoft.Graph.Authentication).
    Azure resource roles are activated through Azure Resource Manager using an Azure CLI token.

    All API calls are issued concurrently in a few dependency-ordered rounds (lookups -> policies -> activation),
    and the Azure CLI token is fetched in the background while the Graph session is established.

    Roles already active are skipped. Requested durations are clamped to the PIM policy maximum when the
    policy can be read. Add/remove roles by editing the config file - no code changes needed.

    Config (accessdeck.json, shared with the cockpit; pim-config.json is still recognised). Found like the cockpit:
    -ConfigPath, $env:ACCESSDECK_CONFIG, the current directory / scripts folder / their parents, then
    %LOCALAPPDATA%\AccessDeck\accessdeck.json. ACCESSDECK_TENANT and ACCESSDECK_ACCOUNT override tenantId / userPrincipalName.
      tenantId            Tenant to activate in.
      userPrincipalName   Expected signed-in account (sanity check).
      defaults            justification, durationHours, ticketNumber, ticketSystem.
      entraRoles[]        "Role name" or { role, directoryScopeId?, justification?, durationHours?, enabled? }
      azureRoles[]        { role, subscription (name or id) | scope, justification?, durationHours?, enabled? }

.EXAMPLE
    ./Invoke-PimActivation.ps1
    Activates every role in the config for the default duration.

.EXAMPLE
    ./Invoke-PimActivation.ps1 -Target Entra -DurationHours 2 -Justification "Fix app registration"

.EXAMPLE
    ./Invoke-PimActivation.ps1 -Deactivate

.EXAMPLE
    ./Invoke-PimActivation.ps1 -WhatIf
    Resolves eligibilities and shows what would be activated without submitting requests.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$ConfigPath,

    [string]$Justification,

    [ValidateRange(0.5, 24)]
    [double]$DurationHours,

    [ValidateSet('All', 'Entra', 'Azure')]
    [string]$Target = 'All',

    [switch]$Deactivate,

    [ValidateRange(1, 64)]
    [int]$ThrottleLimit = 16,

    [switch]$PassThru
)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'AccessDeck.Common.psm1')

$ArmApi = 'api-version=2020-10-01'
$GraphScopes = @(
    'RoleEligibilitySchedule.Read.Directory'
    'RoleAssignmentSchedule.ReadWrite.Directory'
    'RoleManagementPolicy.Read.Directory'
    'User.Read'
)

#region Helpers

function Get-RoleSettings {
    # Resolves per-role justification/duration/ticket with precedence: CLI parameter > role entry > defaults.
    param($Entry)
    $d = $script:Config.defaults
    [pscustomobject]@{
        Justification = if ($Justification) { $Justification } else {
            Get-OptionalProperty $Entry 'justification' (Get-OptionalProperty $d 'justification' 'PIM activation via script') }
        Duration      = [TimeSpan]::FromHours($(if ($DurationHours) { $DurationHours } else {
                    [double](Get-OptionalProperty $Entry 'durationHours' (Get-OptionalProperty $d 'durationHours' 8)) }))
        TicketNumber  = Get-OptionalProperty $Entry 'ticketNumber' (Get-OptionalProperty $d 'ticketNumber')
        TicketSystem  = Get-OptionalProperty $Entry 'ticketSystem' (Get-OptionalProperty $d 'ticketSystem')
    }
}

function Limit-Duration {
    param([TimeSpan]$Requested, [string]$PolicyMax, [string]$RoleLabel)
    if (-not $PolicyMax) { return $Requested }
    $max = [System.Xml.XmlConvert]::ToTimeSpan($PolicyMax)
    if ($Requested -gt $max) {
        Write-Warning "${RoleLabel}: requested $($Requested.TotalHours)h exceeds policy maximum $($max.TotalHours)h; using maximum."
        return $max
    }
    return $Requested
}

function Get-ErrorHint {
    param([string]$Code, [string]$Message)
    switch -Regex ("$Code $Message") {
        'Acrs|claims|MFA|multi-?factor|AuthenticationContext' {
            return 'Policy requires MFA / authentication context. Re-authenticate with MFA (Disconnect-MgGraph / az logout) and retry.'
        }
        'PendingRoleAssignmentRequest' { return 'A request is already pending (likely awaiting approval).' }
        'ActiveDurationTooShort' { return 'Roles must stay active at least 5 minutes before deactivation.' }
        'JustificationRule|Justification' { return 'Policy requires a justification.' }
        'TicketingRule|Ticket' { return 'Policy requires ticket info (set ticketNumber/ticketSystem in config).' }
        'ExpirationRule' { return 'Requested duration violates policy; lower -DurationHours.' }
    }
    return $null
}

function Set-ItemResult {
    param($Item, [string]$Result, [string]$Detail)
    $Item.Result = $Result
    $Item.Detail = $Detail
}

function Set-ItemApiFailure {
    param($Item, $Response, [switch]$TreatExistsAsActive)
    $result = if ($TreatExistsAsActive -and $Response.ErrorCode -eq 'RoleAssignmentExists') { 'AlreadyActive' } else { 'Failed' }
    $detail = (@("$($Response.ErrorCode): $($Response.ErrorMessage)", (Get-ErrorHint $Response.ErrorCode $Response.ErrorMessage)) -join ' ').Trim()
    Set-ItemResult $Item $result $detail
}

function Format-Until {
    param($End)
    if (-not $End) { return 'Permanent assignment' }
    $dt = if ($End -is [datetime]) { $End } else { [datetimeoffset]::Parse("$End", [cultureinfo]::InvariantCulture).UtcDateTime }
    return "Until $($dt.ToLocalTime().ToString('g'))"
}

function Get-PolicyMaxDuration {
    # Extracts the end-user activation maximum duration from a policy response; $null when unavailable.
    param($Request, [object[]]$Rules, [string]$RoleLabel)
    if (-not $Request.Response.Ok) {
        Write-Verbose "${RoleLabel}: could not read PIM policy: $($Request.Response.ErrorCode) $($Request.Response.ErrorMessage)"
        return $null
    }
    $rule = $Rules | Where-Object id -eq 'Expiration_EndUser_Assignment' | Select-Object -First 1
    return Get-OptionalProperty $rule 'maximumDuration'
}

function New-ScheduleInfo {
    param([TimeSpan]$Duration, [string]$Type)
    $exp = @{ type = $Type; duration = [System.Xml.XmlConvert]::ToString($Duration) }
    if ($Type -ceq 'AfterDuration') { $exp.endDateTime = $null }
    @{ startDateTime = [DateTime]::UtcNow.ToString('o'); expiration = $exp }
}

function Add-TicketInfo {
    param([hashtable]$Body, $Settings)
    if ($Settings.TicketNumber) { $Body.ticketInfo = @{ ticketNumber = $Settings.TicketNumber; ticketSystem = $Settings.TicketSystem } }
}

function Test-ScopeCovers {
    # True when $Parent equals or is an ancestor of $Child.
    param([string]$Parent, [string]$Child)
    $p = $Parent.TrimEnd('/').ToLowerInvariant(); $c = $Child.TrimEnd('/').ToLowerInvariant()
    return $p -eq '' -or $c -eq $p -or $c.StartsWith("$p/")
}

function Test-Pending { param($Item) -not $Item.Result }

#endregion

#region Load config and build work items

$script:Config = Read-AccessDeckConfig $ConfigPath
if (-not $script:Config.__path -and -not $env:ACCESSDECK_TENANT) { throw 'No config found. Create accessdeck.json (see accessdeck.example.json) or pass -ConfigPath.' }
$tenantId = $script:Config.tenantId
if (-not $tenantId) { throw "Config is missing 'tenantId'." }
$expectedUpn = Get-OptionalProperty $script:Config 'userPrincipalName'

function New-WorkItem {
    param([string]$Type, $Entry, [string]$Scope)
    [pscustomobject]@{
        Type = $Type; Role = $Entry.role; Entry = $Entry; Scope = $Scope; Settings = (Get-RoleSettings $Entry)
        Result = $null; Detail = $null
        Elig = $null; Current = $null; Activated = $null; RequestScope = $null
        PolicyRequest = $null; ActionRequest = $null; Verb = $null
    }
}

$entraItems = @(if ($Target -in 'All', 'Entra') {
        foreach ($e in $script:Config.entraRoles) {
            $entry = if ($e -is [string]) { [pscustomobject]@{ role = $e } } else { $e }
            if ((Get-OptionalProperty $entry 'enabled' $true) -ne $false) {
                New-WorkItem 'Entra' $entry (Get-OptionalProperty $entry 'directoryScopeId' '/')
            }
        }
    })
$azureItems = @(if ($Target -in 'All', 'Azure') {
        foreach ($entry in $script:Config.azureRoles) {
            if ((Get-OptionalProperty $entry 'enabled' $true) -ne $false) {
                New-WorkItem 'Azure' $entry (Get-OptionalProperty $entry 'subscription' (Get-OptionalProperty $entry 'scope' '?'))
            }
        }
    })

#endregion

#region Authentication (az token fetched in the background while Graph signs in)

$armTokenRequest = if ($azureItems) { Start-ArmTokenRequest -TenantId $tenantId }
$me = if ($entraItems) { Connect-AccessDeckGraph -TenantId $tenantId -Scopes $GraphScopes -ExpectedUpn $expectedUpn }
if ($azureItems) {
    $claims = Complete-ArmTokenRequest $armTokenRequest
    $signedIn = @('upn', 'unique_name', 'email' | ForEach-Object { Get-OptionalProperty $claims $_ }) | Where-Object { $_ }
    if ($expectedUpn -and -not (Test-IdentityMatch $expectedUpn $signedIn)) {
        Write-Warning "Azure CLI token is for '$($signedIn -join ', ')' but config expects '$expectedUpn'."
    }
    $armPrincipalId = $claims.oid
}

#endregion

#region Round 1: Entra eligibility/active assignments, Azure subscription lookup

$entraElig = $entraActive = $subsRequest = $null
if ($entraItems) {
    $entraElig = New-ApiRequest Graph "/v1.0/roleManagement/directory/roleEligibilitySchedules/filterByCurrentUser(on='principal')?`$expand=roleDefinition" -Paged
    $entraActive = New-ApiRequest Graph "/v1.0/roleManagement/directory/roleAssignmentScheduleInstances/filterByCurrentUser(on='principal')?`$expand=roleDefinition" -Paged
}
if ($azureItems | Where-Object { -not (Get-OptionalProperty $_.Entry 'scope') -and (Get-OptionalProperty $_.Entry 'subscription') -notmatch '^[0-9a-fA-F-]{36}$' }) {
    $subsRequest = New-ApiRequest Arm '/subscriptions?api-version=2022-12-01' -Paged
}
Invoke-ApiRequests @($entraElig, $entraActive, $subsRequest) -ThrottleLimit $ThrottleLimit

$principalId = $null
if ($entraItems) {
    $failed = @($entraElig, $entraActive) | Where-Object { -not $_.Response.Ok } | Select-Object -First 1
    if ($failed) { foreach ($i in $entraItems) { Set-ItemApiFailure $i $failed.Response } }
    else {
        $eligible = $entraElig.Response.Body
        $active = $entraActive.Response.Body
        $principalId = if ($me.id) { $me.id } else { (@($eligible) + @($active) | Where-Object principalId | Select-Object -First 1).principalId }
        foreach ($i in $entraItems) {
            $i.Elig = $eligible | Where-Object { $_.roleDefinition.displayName -eq $i.Role -and $_.directoryScopeId -eq $i.Scope } | Select-Object -First 1
            $i.Current = @($active | Where-Object { $_.roleDefinition.displayName -eq $i.Role -and $_.directoryScopeId -eq $i.Scope })
            if ($Deactivate) {
                $i.Activated = $i.Current | Where-Object assignmentType -eq 'Activated' | Select-Object -First 1
                if (-not $i.Activated) { Set-ItemResult $i 'Skipped' 'Not currently activated' }
            }
            elseif ($i.Current) { Set-ItemResult $i 'AlreadyActive' (Format-Until $i.Current[0].endDateTime) }
            elseif (-not $i.Elig) { Set-ItemResult $i 'NotEligible' 'No eligible assignment found' }
        }
    }
}

foreach ($i in $azureItems) {
    $scope = Get-OptionalProperty $i.Entry 'scope'
    $sub = Get-OptionalProperty $i.Entry 'subscription'
    if ($scope) { $i.Scope = $scope.TrimEnd('/') }
    elseif (-not $sub) { Set-ItemResult $i 'Failed' "Azure role '$($i.Role)' needs either 'scope' or 'subscription'." }
    elseif ($sub -match '^[0-9a-fA-F-]{36}$') { $i.Scope = "/subscriptions/$sub" }
    elseif (-not $subsRequest.Response.Ok) { Set-ItemApiFailure $i $subsRequest.Response }
    else {
        $match = @($subsRequest.Response.Body | Where-Object displayName -eq $sub)
        if ($match.Count -eq 1) { $i.Scope = "/subscriptions/$($match[0].subscriptionId)" }
        else { Set-ItemResult $i 'Failed' "Subscription '$sub' not found (or ambiguous) in tenant $tenantId." }
    }
}

#endregion

#region Round 2: Entra policies, Azure eligibility/active assignments per scope

$round = [System.Collections.Generic.List[object]]::new()
if (-not $Deactivate) {
    foreach ($i in $entraItems | Where-Object { Test-Pending $_ }) {
        $filter = "scopeId eq '$($i.Scope)' and scopeType eq 'DirectoryRole' and roleDefinitionId eq '$($i.Elig.roleDefinitionId)'"
        $i.PolicyRequest = New-ApiRequest Graph "/v1.0/policies/roleManagementPolicyAssignments?`$filter=$([uri]::EscapeDataString($filter))&`$expand=policy(`$expand=rules)"
        $round.Add($i.PolicyRequest)
    }
}
$scopeRequests = @{}
foreach ($i in $azureItems | Where-Object { Test-Pending $_ }) {
    $key = $i.Scope.ToLowerInvariant()
    if (-not $scopeRequests.ContainsKey($key)) {
        $scopeRequests[$key] = [pscustomobject]@{
            Eligible = New-ApiRequest Arm "$($i.Scope)/providers/Microsoft.Authorization/roleEligibilityScheduleInstances?$ArmApi&`$filter=asTarget()" -Paged
            Active   = New-ApiRequest Arm "$($i.Scope)/providers/Microsoft.Authorization/roleAssignmentScheduleInstances?$ArmApi&`$filter=asTarget()" -Paged
        }
        $round.Add($scopeRequests[$key].Eligible); $round.Add($scopeRequests[$key].Active)
    }
}
Invoke-ApiRequests $round -ThrottleLimit $ThrottleLimit

# Prepare Entra activation/deactivation requests.
foreach ($i in $entraItems | Where-Object { Test-Pending $_ }) {
    $label = "Entra role '$($i.Role)' (scope $($i.Scope))"
    if ($Deactivate) {
        $body = @{ action = 'selfDeactivate'; principalId = $principalId; roleDefinitionId = $i.Activated.roleDefinitionId; directoryScopeId = $i.Scope }
        $i.Verb = 'Deactivate'
    }
    else {
        $max = Get-PolicyMaxDuration $i.PolicyRequest @($i.PolicyRequest.Response.Body.value | Select-Object -First 1 | ForEach-Object { $_.policy.rules }) $label
        $duration = Limit-Duration $i.Settings.Duration $max $label
        $body = @{
            action           = 'selfActivate'
            principalId      = $principalId
            roleDefinitionId = $i.Elig.roleDefinitionId
            directoryScopeId = $i.Scope
            justification    = $i.Settings.Justification
            scheduleInfo     = New-ScheduleInfo $duration 'afterDuration'
        }
        Add-TicketInfo $body $i.Settings
        $i.Verb = "Activate for $($body.scheduleInfo.expiration.duration)"
    }
    if ($PSCmdlet.ShouldProcess($label, $i.Verb)) {
        $i.ActionRequest = New-ApiRequest Graph '/v1.0/roleManagement/directory/roleAssignmentScheduleRequests' -Method POST -Body $body
    }
    else { Set-ItemResult $i 'WhatIf' $i.Verb }
}

# Match Azure eligibility/active assignments.
foreach ($i in $azureItems | Where-Object { Test-Pending $_ }) {
    $sr = $scopeRequests[$i.Scope.ToLowerInvariant()]
    $failed = @($sr.Eligible, $sr.Active) | Where-Object { -not $_.Response.Ok } | Select-Object -First 1
    if ($failed) { Set-ItemApiFailure $i $failed.Response; continue }

    $matching = @($sr.Eligible.Response.Body | Where-Object {
            $_.properties.expandedProperties.roleDefinition.displayName -eq $i.Role -and (Test-ScopeCovers $_.properties.scope $i.Scope) })
    $exact = @($matching | Where-Object { $_.properties.scope -eq $i.Scope })
    $i.Elig = if ($exact) { $exact[0] } elseif ($matching) { $matching[0] }
    $i.Current = @($sr.Active.Response.Body | Where-Object {
            $_.properties.expandedProperties.roleDefinition.displayName -eq $i.Role -and (Test-ScopeCovers $_.properties.scope $i.Scope) })

    if ($Deactivate) {
        $i.Activated = $i.Current | Where-Object { $_.properties.assignmentType -eq 'Activated' } | Select-Object -First 1
        if (-not $i.Activated) { Set-ItemResult $i 'Skipped' 'Not currently activated'; continue }
        $i.RequestScope = $i.Activated.properties.scope
        $i.Verb = 'Deactivate'
        $label = "Azure role '$($i.Role)' (scope $($i.RequestScope))"
        if ($PSCmdlet.ShouldProcess($label, $i.Verb)) {
            $properties = @{ principalId = $armPrincipalId; roleDefinitionId = $i.Activated.properties.roleDefinitionId; requestType = 'SelfDeactivate' }
            $i.ActionRequest = New-ApiRequest Arm "$($i.RequestScope)/providers/Microsoft.Authorization/roleAssignmentScheduleRequests/$([guid]::NewGuid())?$ArmApi" -Method PUT -Body @{ properties = $properties }
        }
        else { Set-ItemResult $i 'WhatIf' $i.Verb }
        continue
    }

    if ($i.Current) { Set-ItemResult $i 'AlreadyActive' (Format-Until (Get-OptionalProperty $i.Current[0].properties 'endDateTime')); continue }
    if (-not $i.Elig) { Set-ItemResult $i 'NotEligible' 'No eligible assignment found'; continue }

    $i.RequestScope = $i.Elig.properties.scope
    if ($i.RequestScope -ne $i.Scope) { Write-Warning "Azure role '$($i.Role)': eligible at inherited scope $($i.RequestScope); activating there." }
    $filter = [uri]::EscapeDataString("roleDefinitionId eq '$($i.Elig.properties.roleDefinitionId)'")
    $i.PolicyRequest = New-ApiRequest Arm "$($i.RequestScope)/providers/Microsoft.Authorization/roleManagementPolicyAssignments?$ArmApi&`$filter=$filter" -Paged
}

#endregion

#region Round 3: Entra (de)activations, Azure policies and deactivations

$round = @($entraItems + $azureItems | Where-Object { Test-Pending $_ } | ForEach-Object {
        if ($_.ActionRequest) { $_.ActionRequest } elseif ($_.PolicyRequest -and -not $_.PolicyRequest.Response) { $_.PolicyRequest }
    })
Invoke-ApiRequests $round -ThrottleLimit $ThrottleLimit

foreach ($i in $entraItems + $azureItems | Where-Object { (Test-Pending $_) -and $_.ActionRequest -and $_.ActionRequest.Response }) {
    $resp = $i.ActionRequest.Response
    if ($resp.Ok) {
        $status = if ($i.Type -eq 'Entra') { $resp.Body.status } else { $resp.Body.properties.status }
        Set-ItemResult $i $status $i.Verb
    }
    else { Set-ItemApiFailure $i $resp -TreatExistsAsActive }
}

# Prepare Azure activation requests.
foreach ($i in $azureItems | Where-Object { (Test-Pending $_) -and -not $_.ActionRequest }) {
    $label = "Azure role '$($i.Role)' (scope $($i.RequestScope))"
    $max = Get-PolicyMaxDuration $i.PolicyRequest @($i.PolicyRequest.Response.Body | Select-Object -First 1 | ForEach-Object { $_.properties.effectiveRules }) $label
    $duration = Limit-Duration $i.Settings.Duration $max $label
    $properties = @{
        principalId                     = $armPrincipalId
        roleDefinitionId                = $i.Elig.properties.roleDefinitionId
        requestType                     = 'SelfActivate'
        linkedRoleEligibilityScheduleId = $i.Elig.properties.roleEligibilityScheduleId
        justification                   = $i.Settings.Justification
        scheduleInfo                    = New-ScheduleInfo $duration 'AfterDuration'
    }
    Add-TicketInfo $properties $i.Settings
    $i.Verb = "Activate for $($properties.scheduleInfo.expiration.duration)"
    if ($PSCmdlet.ShouldProcess($label, $i.Verb)) {
        $i.ActionRequest = New-ApiRequest Arm "$($i.RequestScope)/providers/Microsoft.Authorization/roleAssignmentScheduleRequests/$([guid]::NewGuid())?$ArmApi" -Method PUT -Body @{ properties = $properties }
    }
    else { Set-ItemResult $i 'WhatIf' $i.Verb }
}

#endregion

#region Round 4: Azure activations

$pendingAzure = @($azureItems | Where-Object { (Test-Pending $_) -and $_.ActionRequest })
Invoke-ApiRequests @($pendingAzure.ActionRequest) -ThrottleLimit $ThrottleLimit
foreach ($i in $pendingAzure) {
    $resp = $i.ActionRequest.Response
    if ($resp.Ok) { Set-ItemResult $i $resp.Body.properties.status $i.Verb }
    else { Set-ItemApiFailure $i $resp -TreatExistsAsActive }
}

#endregion

$results = @($entraItems + $azureItems | ForEach-Object {
        [pscustomobject]@{ Type = $_.Type; Role = $_.Role; Scope = $(if ($_.RequestScope) { $_.RequestScope } else { $_.Scope }); Result = $_.Result; Detail = $_.Detail }
    })
$results | Format-Table Type, Role, Result, Scope, Detail -AutoSize -Wrap | Out-Host
if ($PassThru) { $results }
if ($results | Where-Object Result -eq 'Failed') { exit 1 }
