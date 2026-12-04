#Requires -Version 7.0
<#
.SYNOPSIS
    Creates reusable (multi-use) Temporary Access Passes for a set of Entra ID users.

.DESCRIPTION
    Resolves each user by display name (or UPN / mail / object ID), creates a reusable TAP valid for the
    requested window via Microsoft Graph, and prints a table of UPN and TAP.

    All users are processed concurrently (lookups -> existing TAPs -> create/replace), so the total time
    is roughly that of a single user regardless of how many are given.

    Requirements:
      - TAP authentication method enabled for the target users, with reusable TAPs allowed by policy.
      - Signed-in account holds Authentication Administrator (non-admin targets) or Privileged
        Authentication Administrator (admin targets). Activate with: .\Invoke-PimActivation.ps1 -Target Entra
      - Delegated Graph scopes UserAuthenticationMethod.ReadWrite.All and User.ReadBasic.All.

    Entra allows a single TAP per user. An existing TAP that is expired (or a spent one-time TAP) is replaced
    automatically. Users with a still-valid TAP are skipped unless -Force is given, in which case it is replaced.

.PARAMETER User
    Display names (or UPN / mail / object ID). Accepts arrays, comma-separated strings and pipeline input.

.PARAMETER TenantId
    Tenant to sign in to. Defaults to tenantId from the AccessDeck config (accessdeck.json) or ACCESSDECK_TENANT.

.PARAMETER StartDateTime
    When the TAP becomes usable (local time unless specified otherwise). Defaults to now.

.PARAMETER LifetimeHours
    TAP validity duration. Defaults to 8 hours. Graph accepts 10 minutes to 30 days, further limited by tenant policy.

.PARAMETER EndDateTime
    Alternative to -LifetimeHours: when the TAP stops being usable.

.PARAMETER ThrottleLimit
    Maximum number of concurrent Graph requests. Defaults to 16.

.EXAMPLE
    .\New-ReusableTap.ps1 'Alice Smith', 'Bob Jones'

.EXAMPLE
    .\New-ReusableTap.ps1 -User 'Alice Smith' -StartDateTime '2026-11-28 09:00' -EndDateTime '2026-11-28 18:00'

.EXAMPLE
    Get-Content users.txt | .\New-ReusableTap.ps1 -LifetimeHours 24 -Force -PassThru | Export-Csv taps.csv
#>
[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName = 'Lifetime')]
param(
    [Parameter(Mandatory, Position = 0, ValueFromPipeline)]
    [Alias('DisplayName')]
    [string[]]$User,

    [string]$TenantId,

    [datetime]$StartDateTime,

    [Parameter(ParameterSetName = 'Lifetime')]
    [double]$LifetimeHours = 8,

    [Parameter(Mandatory, ParameterSetName = 'EndDateTime')]
    [datetime]$EndDateTime,

    [switch]$Force,

    [ValidateRange(1, 64)]
    [int]$ThrottleLimit = 16,

    [switch]$PassThru
)

begin {
    $ErrorActionPreference = 'Stop'
    Import-Module (Join-Path $PSScriptRoot 'AccessDeck.Common.psm1')
    $names = [System.Collections.Generic.List[string]]::new()

    function Get-ErrorHint {
        param([string]$Code, [string]$Message)
        switch -Regex ("$Code $Message") {
            'Authorization_RequestDenied|Forbidden|Insufficient privileges' {
                return 'Requires an active Authentication Administrator role (Privileged Authentication Administrator for admin users). Run .\Invoke-PimActivation.ps1 -Target Entra.'
            }
            'usable ?once|isUsableOnce|one-time' { return 'Tenant TAP policy enforces one-time use; allow reusable TAPs in the policy.' }
            'lifetime|duration' { return 'Requested lifetime is outside the tenant TAP policy bounds; adjust -LifetimeHours / -EndDateTime.' }
        }
        return $null
    }

    function Set-Failure {
        param($Item, $Response)
        $Item.Status = 'Failed'
        $Item.Detail = (@("$($Response.ErrorCode): $($Response.ErrorMessage)", (Get-ErrorHint $Response.ErrorCode $Response.ErrorMessage)) -join ' ').Trim()
    }

    function Get-UserLookupUri {
        param([string]$Identity)
        $v = $Identity.Replace("'", "''")
        $filter = switch -Regex ($Identity) {
            '^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$' { "id eq '$v'"; break }
            '^[^\s@]+@[^\s@]+$' { "userPrincipalName eq '$v' or mail eq '$v'"; break }
            default { "displayName eq '$v'" }
        }
        "/v1.0/users?`$filter=$([uri]::EscapeDataString($filter))&`$select=id,displayName,userPrincipalName"
    }

    function ConvertTo-UtcDate {
        param($Value)
        if (-not $Value) { return $null }
        if ($Value -is [datetime]) { return $Value.ToUniversalTime() }
        return [datetimeoffset]::Parse("$Value", [cultureinfo]::InvariantCulture).UtcDateTime
    }

    function Get-TapEnd {
        # Local end time of a TAP method, or $null when it cannot be determined.
        param($Tap)
        $startUtc = ConvertTo-UtcDate (Get-OptionalProperty $Tap 'startDateTime')
        $minutes = Get-OptionalProperty $Tap 'lifetimeInMinutes'
        if (-not $startUtc -or -not $minutes) { return $null }
        return $startUtc.AddMinutes([double]$minutes).ToLocalTime()
    }

    function Test-TapStale {
        # A TAP that can never be used again (expired or spent one-time pass) is safe to replace without -Force.
        param($Tap)
        if ((Get-OptionalProperty $Tap 'methodUsabilityReason') -in 'Expired', 'OneTimeUsed') { return $true }
        $end = Get-TapEnd $Tap
        return $null -ne $end -and $end -le [datetime]::Now
    }

    function Test-Pending { param($Item) -not $Item.Status }
}

process {
    $names.AddRange([string[]]@($User | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ }))
}

end {
    $start = if ($PSBoundParameters.ContainsKey('StartDateTime')) { $StartDateTime } else { [datetime]::Now }
    $end = if ($PSCmdlet.ParameterSetName -eq 'EndDateTime') { $EndDateTime } else { $start.AddHours($LifetimeHours) }
    $lifetimeMinutes = [int][math]::Floor(($end - $start).TotalMinutes)
    if ($lifetimeMinutes -lt 10 -or $lifetimeMinutes -gt 43200) {
        throw "TAP lifetime must be between 10 minutes and 30 days; requested $lifetimeMinutes minutes."
    }

    if (-not $TenantId) { $TenantId = (Read-AccessDeckConfig).tenantId }
if (-not $TenantId) { throw 'Specify -TenantId (or set tenantId in accessdeck.json / ACCESSDECK_TENANT).' }
$null = Connect-AccessDeckGraph -TenantId $TenantId -Scopes 'UserAuthenticationMethod.ReadWrite.All', 'User.ReadBasic.All'

    $window = "$($start.ToString('g')) -> $($end.ToString('g')) ($lifetimeMinutes min)"
    $items = @(foreach ($name in $names) {
            [pscustomobject]@{
                User = $name; UserPrincipalName = $null; TemporaryAccessPass = $null; ValidFrom = $null; ValidUntil = $null
                Status = $null; Detail = $null
                Base = $null; Lookup = $null; List = $null; Existing = @(); Replaced = $null; Deletes = @(); Create = $null
            }
        })

    # Round 1: resolve every user.
    foreach ($i in $items) { $i.Lookup = New-ApiRequest Graph (Get-UserLookupUri $i.User) -Paged }
    Invoke-ApiRequests @($items.Lookup) -ThrottleLimit $ThrottleLimit
    foreach ($i in $items) {
        $resp = $i.Lookup.Response
        if (-not $resp.Ok) { Set-Failure $i $resp; continue }
        $found = @($resp.Body)
        if ($found.Count -eq 0) { $i.Status = 'NotFound'; $i.Detail = 'No matching user'; continue }
        if ($found.Count -gt 1) { $i.Status = 'Ambiguous'; $i.Detail = "Matches: $(($found.userPrincipalName) -join ', '). Use the UPN instead."; continue }
        $i.UserPrincipalName = $found[0].userPrincipalName
        $i.Base = "/v1.0/users/$($found[0].id)/authentication/temporaryAccessPassMethods"
    }

    # The same user given twice (e.g. by name and UPN) must only get one TAP.
    $seen = @{}
    foreach ($i in $items | Where-Object { Test-Pending $_ }) {
        if ($seen.ContainsKey($i.Base)) { $i.Status = 'Skipped'; $i.Detail = "Duplicate of '$($seen[$i.Base])'" }
        else { $seen[$i.Base] = $i.User }
    }

    # Round 2: list existing TAPs.
    $pending = @($items | Where-Object { Test-Pending $_ })
    foreach ($i in $pending) { $i.List = New-ApiRequest Graph $i.Base -Paged }
    Invoke-ApiRequests @($pending.List) -ThrottleLimit $ThrottleLimit

    $body = @{ isUsableOnce = $false; lifetimeInMinutes = $lifetimeMinutes }
    if ($PSBoundParameters.ContainsKey('StartDateTime')) { $body.startDateTime = $start.ToUniversalTime().ToString('o') }

    foreach ($i in $pending) {
        $resp = $i.List.Response
        if (-not $resp.Ok) { Set-Failure $i $resp; continue }
        $i.Existing = @($resp.Body)
        $live = @($i.Existing | Where-Object { -not (Test-TapStale $_) })
        if ($live -and -not $Force) {
            $until = Get-TapEnd $live[0]
            $i.Status = 'Skipped'; $i.ValidUntil = $until
            $i.Detail = "User already has a valid TAP (until $(if ($until) { $until.ToString('g') } else { 'unknown' })). Use -Force to replace it."
            continue
        }
        $i.Replaced = if ($live) { 'existing' } elseif ($i.Existing) { 'expired' }
        $action = if ($i.Replaced) { "Replace $($i.Replaced) TAP with reusable TAP valid $window" } else { "Create reusable TAP valid $window" }
        if (-not $PSCmdlet.ShouldProcess($i.UserPrincipalName, $action)) {
            $i.Status = 'WhatIf'; $i.Detail = $action; $i.ValidFrom = $start; $i.ValidUntil = $end
            continue
        }
        $i.Deletes = @($i.Existing | ForEach-Object { New-ApiRequest Graph "$($i.Base)/$($_.id)" -Method DELETE })
        $i.Create = New-ApiRequest Graph $i.Base -Method POST -Body $body
    }

    # Round 3: delete old TAPs and create TAPs for users without one, all at once.
    $toProcess = @($pending | Where-Object { (Test-Pending $_) -and $_.Create })
    Invoke-ApiRequests @(foreach ($i in $toProcess) { if ($i.Deletes) { $i.Deletes } else { $i.Create } }) -ThrottleLimit $ThrottleLimit

    # Round 4: create TAPs for users whose old TAP was deleted.
    foreach ($i in $toProcess | Where-Object { $_.Deletes }) {
        $failed = $i.Deletes | Where-Object { -not $_.Response.Ok } | Select-Object -First 1
        if ($failed) { Set-Failure $i $failed.Response; $i.Create = $null }
    }
    Invoke-ApiRequests @($toProcess | Where-Object { (Test-Pending $_) -and $_.Deletes } | ForEach-Object Create) -ThrottleLimit $ThrottleLimit

    foreach ($i in $toProcess | Where-Object { Test-Pending $_ }) {
        $resp = $i.Create.Response
        if (-not $resp.Ok) { Set-Failure $i $resp; continue }
        $tap = $resp.Body
        $from = if ($tap.startDateTime) { (ConvertTo-UtcDate $tap.startDateTime).ToLocalTime() } else { $start }
        $i.TemporaryAccessPass = $tap.temporaryAccessPass
        $i.ValidFrom = $from
        $i.ValidUntil = $from.AddMinutes((Get-OptionalProperty $tap 'lifetimeInMinutes' $lifetimeMinutes))
        $i.Status = 'Created'
        $i.Detail = if ($tap.isUsableOnce) { 'WARNING: policy forced a one-time TAP' } elseif ($i.Replaced) { "Replaced $($i.Replaced) TAP" } else { '' }
    }

    $results = @($items | Select-Object User, UserPrincipalName, TemporaryAccessPass, ValidFrom, ValidUntil, Status, Detail)
    $results | Format-Table -AutoSize -Wrap | Out-Host
    if ($PassThru) { $results }
    if ($results | Where-Object Status -in 'Failed', 'NotFound', 'Ambiguous') { exit 1 }
}
