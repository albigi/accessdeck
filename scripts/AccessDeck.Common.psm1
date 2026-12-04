#Requires -Version 7.0
<#
    Shared helpers for the AccessDeck scripts:
      - Graph / ARM authentication (Graph PowerShell SDK session, Azure CLI token)
      - Concurrent REST engine (HttpClient + async SendAsync) with paging, retry and a concurrency limit.
#>

$script:HttpClient = $null
$script:Tokens = @{}
$script:BaseUris = @{ Graph = 'https://graph.microsoft.com'; Arm = 'https://management.azure.com' }

function Get-OptionalProperty {
    param($Object, [string]$Name, $Default = $null)
    if ($null -ne $Object -and $Object.PSObject.Properties.Name -contains $Name -and
        $null -ne $Object.$Name -and "$($Object.$Name)" -ne '') {
        return $Object.$Name
    }
    return $Default
}

function Find-AccessDeckConfig {
    <#
        Same search as the cockpit: explicit path, $env:ACCESSDECK_CONFIG, accessdeck.json (then pim-config.json) in the
        current directory, the scripts folder or a parent of either, then accessdeck.json in the AccessDeck home folder.
        Returns $null when nothing is found (an explicit path that does not exist throws).
    #>
    param([string]$Path)
    if (-not $Path) { $Path = $env:ACCESSDECK_CONFIG }
    if ($Path) {
        if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Config file not found: $Path" }
        return (Resolve-Path -LiteralPath $Path).ProviderPath
    }
    foreach ($start in @((Get-Location).ProviderPath, $PSScriptRoot)) {
        for ($dir = [IO.DirectoryInfo]$start; $dir; $dir = $dir.Parent) {
            foreach ($name in 'accessdeck.json', 'pim-config.json') {
                $candidate = Join-Path $dir.FullName $name
                if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
            }
        }
    }
    $homeDir = if ($env:ACCESSDECK_HOME) { $env:ACCESSDECK_HOME }
               elseif ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'AccessDeck' }
               else { Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AccessDeck' }
    $user = Join-Path $homeDir 'accessdeck.json'
    if (Test-Path -LiteralPath $user -PathType Leaf) { return $user }
    return $null
}

function Read-AccessDeckConfig {
    <# Loads the config found by Find-AccessDeckConfig (empty object when none). ACCESSDECK_TENANT / ACCESSDECK_ACCOUNT override it. #>
    param([string]$Path)
    $found = Find-AccessDeckConfig $Path
    $config = if ($found) {
        Write-Verbose "Using config $found"
        Get-Content -LiteralPath $found -Raw | ConvertFrom-Json
    } else { [pscustomobject]@{} }
    foreach ($pair in @(@('tenantId', $env:ACCESSDECK_TENANT), @('userPrincipalName', $env:ACCESSDECK_ACCOUNT))) {
        if ($pair[1]) { $config | Add-Member -NotePropertyName $pair[0] -NotePropertyValue $pair[1] -Force }
    }
    $config | Add-Member -NotePropertyName '__path' -NotePropertyValue $found -Force
    return $config
}

function Get-JwtClaims {
    param([string]$Token)
    $p = $Token.Split('.')[1].Replace('-', '+').Replace('_', '/')
    while ($p.Length % 4) { $p += '=' }
    [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($p)) | ConvertFrom-Json
}

function Test-IdentityMatch {
    # Matches a configured UPN against signed-in identities, including the B2B guest form (user_domain#EXT#@tenant).
    param([string]$Expected, [string[]]$Actual)
    $guestPrefix = ($Expected -replace '@', '_') + '#EXT#@'
    foreach ($a in $Actual | Where-Object { $_ }) {
        if ($a -eq $Expected -or $a -like "*#$Expected" -or $a.StartsWith($guestPrefix, 'OrdinalIgnoreCase')) { return $true }
    }
    return $false
}

function Set-AccessDeckHttpClient {
    # Overrides the HttpClient used for API calls (custom proxy/handler, tests).
    param([System.Net.Http.HttpClient]$Client)
    $script:HttpClient = $Client
}

#region Authentication

function Connect-AccessDeckGraph {
    <#
        Ensures a Graph PowerShell session for the tenant with the given scopes, then captures the session's bearer
        token for concurrent requests. Returns the signed-in user (/me) or $null when it cannot be read.
    #>
    param(
        [Parameter(Mandatory)][string]$TenantId,
        [Parameter(Mandatory)][string[]]$Scopes,
        [string]$ExpectedUpn
    )
    if (-not (Get-Command Get-MgContext -ErrorAction SilentlyContinue)) {
        Import-Module Microsoft.Graph.Authentication -ErrorAction Stop
    }
    $ctx = Get-MgContext
    if (-not $ctx -or $ctx.TenantId -ne $TenantId -or @($Scopes | Where-Object { $_ -notin $ctx.Scopes }).Count) {
        # Keep scopes already granted in this tenant so the other AccessDeck scripts don't re-prompt.
        $request = @($Scopes) + @(if ($ctx -and $ctx.TenantId -eq $TenantId) { $ctx.Scopes }) |
            Where-Object { $_ -and $_ -notin 'openid', 'profile', 'offline_access', 'email' } | Select-Object -Unique
        Write-Host "Signing in to Microsoft Graph (tenant $TenantId)..." -ForegroundColor Cyan
        Connect-MgGraph -TenantId $TenantId -Scopes $request -NoWelcome
    }

    # The SDK attaches its bearer token to the outgoing request; reuse it for the concurrent HttpClient calls.
    $resp = Invoke-MgGraphRequest -Method GET -Uri '/v1.0/me?$select=id,userPrincipalName,mail,otherMails' `
        -OutputType HttpResponseMessage -SkipHttpErrorCheck
    $token = $resp.RequestMessage.Headers.Authorization.Parameter
    if (-not $token) { throw 'Could not obtain a Microsoft Graph access token from the Graph PowerShell session.' }
    $script:Tokens.Graph = $token

    $me = if ($resp.IsSuccessStatusCode) { $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json }
    if ($ExpectedUpn) {
        if (-not $me) {
            Write-Warning "Could not read /me to verify the signed-in account (HTTP $([int]$resp.StatusCode)); skipping identity check."
        }
        elseif (-not (Test-IdentityMatch $ExpectedUpn (@($me.userPrincipalName, $me.mail) + @($me.otherMails)))) {
            throw "Microsoft Graph is signed in as '$($me.userPrincipalName)' but config expects '$ExpectedUpn'. Run Disconnect-MgGraph and retry."
        }
    }
    return $me
}

function Start-ArmTokenRequest {
    # Starts 'az account get-access-token' in the background so it overlaps other work (e.g. Graph sign-in).
    param([Parameter(Mandatory)][string]$TenantId)
    $az = Get-Command az -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $az) { throw 'Azure CLI (az) is required for Azure resource roles.' }
    $psi = [System.Diagnostics.ProcessStartInfo]::new($az.Source)
    foreach ($a in 'account', 'get-access-token', '--tenant', $TenantId, '--resource', 'https://management.azure.com/',
        '--query', 'accessToken', '-o', 'tsv', '--only-show-errors') { $psi.ArgumentList.Add($a) }
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $proc = [System.Diagnostics.Process]::Start($psi)
    [pscustomobject]@{
        TenantId = $TenantId
        Process  = $proc
        Stdout   = $proc.StandardOutput.ReadToEndAsync()
        Stderr   = $proc.StandardError.ReadToEndAsync()
    }
}

function Complete-ArmTokenRequest {
    # Waits for Start-ArmTokenRequest; falls back to an interactive 'az login'. Returns the token claims.
    param([Parameter(Mandatory)]$Request)
    $Request.Process.WaitForExit()
    $token = "$($Request.Stdout.GetAwaiter().GetResult())".Trim()
    if ($Request.Process.ExitCode -ne 0 -or -not $token) {
        Write-Verbose "az get-access-token failed: $($Request.Stderr.GetAwaiter().GetResult())"
        Write-Host "Signing in to Azure CLI (tenant $($Request.TenantId))..." -ForegroundColor Cyan
        az login --tenant $Request.TenantId --only-show-errors --output none
        if ($LASTEXITCODE -ne 0) { throw 'az login failed.' }
        $token = az account get-access-token --tenant $Request.TenantId --resource 'https://management.azure.com/' --query accessToken -o tsv
        if (-not $token) { throw 'Unable to obtain an ARM access token from Azure CLI.' }
    }
    $script:Tokens.Arm = $token
    return Get-JwtClaims $token
}

#endregion

#region Concurrent REST engine

function New-ApiRequest {
    <#
        Describes a Graph/ARM call for Invoke-ApiRequests. Uri may be relative to the API base or absolute.
        After Invoke-ApiRequests, .Response holds { Ok, StatusCode, Body, ErrorCode, ErrorMessage }
        (Body is the item array for -Paged requests).
    #>
    param(
        [Parameter(Mandatory)][ValidateSet('Graph', 'Arm')][string]$Api,
        [Parameter(Mandatory)][string]$Uri,
        [ValidateSet('GET', 'POST', 'PUT', 'PATCH', 'DELETE')][string]$Method = 'GET',
        $Body,
        [switch]$Paged
    )
    [pscustomobject]@{ Api = $Api; Method = $Method; Uri = $Uri; Body = $Body; Paged = [bool]$Paged; Response = $null }
}

function Invoke-ApiRequests {
    <#
        Sends all requests concurrently (up to ThrottleLimit in flight) and fills each request's .Response.
        Paged requests follow @odata.nextLink / nextLink. 429 is retried for any method; 5xx only for
        idempotent methods. Retry-After is honored (capped at 30s).
    #>
    param(
        [object[]]$Requests,
        [ValidateRange(1, 64)][int]$ThrottleLimit = 16,
        [int]$MaxRetries = 4
    )
    $Requests = @($Requests | Where-Object { $_ })
    if (-not $Requests) { return }
    if (-not $script:HttpClient) {
        $script:HttpClient = [System.Net.Http.HttpClient]::new()
        $script:HttpClient.Timeout = [TimeSpan]::FromSeconds(100)
    }

    $queue = [System.Collections.Generic.Queue[object]]::new()
    foreach ($r in $Requests) {
        $r.Response = $null
        $queue.Enqueue([pscustomobject]@{ Request = $r; Uri = $r.Uri; Attempt = 0; Items = [System.Collections.Generic.List[object]]::new(); Task = $null })
    }

    while ($queue.Count) {
        $batch = [System.Collections.Generic.List[object]]::new()
        while ($queue.Count -and $batch.Count -lt $ThrottleLimit) { $batch.Add($queue.Dequeue()) }

        foreach ($w in $batch) {
            $r = $w.Request
            $w.Task = $null
            try {
                $uri = if ($w.Uri -match '^https?://') { $w.Uri } else { $script:BaseUris[$r.Api] + $w.Uri }
                $msg = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::new($r.Method), $uri)
                if ($script:Tokens[$r.Api]) {
                    $msg.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $script:Tokens[$r.Api])
                }
                if ($null -ne $r.Body) {
                    $msg.Content = [System.Net.Http.StringContent]::new(($r.Body | ConvertTo-Json -Depth 20 -Compress), [Text.Encoding]::UTF8, 'application/json')
                }
                $w.Task = $script:HttpClient.SendAsync($msg)
            }
            catch { $w.Task = [System.Threading.Tasks.Task]::FromException[System.Net.Http.HttpResponseMessage]($_.Exception) }
        }

        $retryDelay = 0.0
        foreach ($w in $batch) {
            $r = $w.Request
            try {
                $resp = $w.Task.GetAwaiter().GetResult()
                $text = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            }
            catch {
                $ex = $_.Exception; while ($ex.InnerException) { $ex = $ex.InnerException }
                $r.Response = [pscustomobject]@{ Ok = $false; StatusCode = 0; Body = $null; ErrorCode = 'RequestFailed'; ErrorMessage = $ex.Message }
                continue
            }
            $status = [int]$resp.StatusCode
            $json = if ($text) { try { $text | ConvertFrom-Json } catch { $null } }

            $retryable = $status -eq 429 -or ($status -in 500, 502, 503, 504 -and $r.Method -in 'GET', 'PUT', 'DELETE')
            if ($retryable -and $w.Attempt -lt $MaxRetries) {
                $after = $resp.Headers.RetryAfter
                $delay = if ($after -and $after.Delta) { $after.Delta.Value.TotalSeconds }
                elseif ($after -and $after.Date) { ($after.Date.Value - [DateTimeOffset]::UtcNow).TotalSeconds }
                else { [math]::Pow(2, $w.Attempt) }
                $retryDelay = [math]::Max($retryDelay, [math]::Min([math]::Max($delay, 0.5), 30))
                $w.Attempt++
                $queue.Enqueue($w)
                continue
            }

            if (-not $resp.IsSuccessStatusCode) {
                $err = Get-OptionalProperty $json 'error'
                $r.Response = [pscustomobject]@{
                    Ok           = $false
                    StatusCode   = $status
                    Body         = $json
                    ErrorCode    = Get-OptionalProperty $err 'code' "HTTP$status"
                    ErrorMessage = Get-OptionalProperty $err 'message' $(if ($text) { $text } else { $resp.ReasonPhrase })
                }
                continue
            }

            if ($r.Paged) {
                if ($json -and $json.PSObject.Properties.Name -contains 'value') { $w.Items.AddRange([object[]]@($json.value)) }
                $next = Get-OptionalProperty $json '@odata.nextLink' (Get-OptionalProperty $json 'nextLink')
                if ($next) { $w.Uri = $next; $w.Attempt = 0; $queue.Enqueue($w); continue }
                $body = $w.Items.ToArray()
            }
            else { $body = $json }
            $r.Response = [pscustomobject]@{ Ok = $true; StatusCode = $status; Body = $body; ErrorCode = $null; ErrorMessage = $null }
        }

        if ($retryDelay -gt 0) { Start-Sleep -Milliseconds ([int]($retryDelay * 1000)) }
    }
}

#endregion

Export-ModuleMember -Function Get-OptionalProperty, Find-AccessDeckConfig, Read-AccessDeckConfig, Get-JwtClaims, Test-IdentityMatch,
    Set-AccessDeckHttpClient, Connect-AccessDeckGraph, Start-ArmTokenRequest, Complete-ArmTokenRequest, New-ApiRequest, Invoke-ApiRequests
