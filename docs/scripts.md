# PowerShell scripts

[← README](../README.md)

The [`scripts`](../scripts) folder contains PowerShell 7 scripts that share the config file with the cockpit:

| Script | Purpose |
|---|---|
| `Invoke-PimActivation.ps1` | Activates (or `-Deactivate`s) every enabled role in `entraRoles` / `azureRoles` concurrently. Supports `-Target Entra\|Azure`, `-DurationHours`, `-Justification`, `-WhatIf`, `-PassThru`. Azure roles need the Azure CLI. |
| `New-ReusableTap.ps1` | Creates TAPs for users given by display name, UPN, mail or object id: `.\New-ReusableTap.ps1 'Adele Vance', alex.wilber@contoso.com -LifetimeHours 4`. Supports `-StartDateTime`, `-EndDateTime`, `-Force`, `-PassThru`, pipeline input. |
| `Grant-AccessDeckConsent.ps1` | One-time tenant-wide admin consent, see [step 3](tenant-setup.md#3-grant-admin-consent-for-the-graph-scopes). |

`-TenantId` defaults to `tenantId` from the config. `ACCESSDECK_CONFIG`, `ACCESSDECK_TENANT` and `ACCESSDECK_ACCOUNT` work as in the cockpit. `Get-Help .\scripts\<script>.ps1 -Full` shows all parameters.

