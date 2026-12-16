# PowerShell scripts

[← README](../README.md)

The [`scripts`](../scripts) folder contains PowerShell 7 scripts that share the config file with the cockpit:

| Script | Purpose |
|---|---|
| `Invoke-PimActivation.ps1` | Activates (or `-Deactivate`s) every enabled role in `entraRoles` / `azureRoles` concurrently. Supports `-Target Entra\|Azure`, `-DurationHours`, `-Justification`, `-WhatIf`, `-PassThru`. Azure roles need the Azure CLI. |
| `New-ReusableTap.ps1` | Creates TAPs for users given by display name, UPN, mail or object id: `.\New-ReusableTap.ps1 'Adele Vance', alex.wilber@contoso.com -LifetimeHours 4`. Supports `-StartDateTime`, `-EndDateTime`, `-Force`, `-PassThru`, pipeline input. |
| `Grant-AccessDeckConsent.ps1` | One-time tenant-wide admin consent, see [step 3](tenant-setup.md#3-grant-admin-consent-for-the-graph-scopes). `-IncludeAppConsent` also grants the three scopes `Grant-AppConsent.ps1` needs (see [below](#grant-appconsentps1)). |
| `Grant-AppConsent.ps1` | Grants or revokes tenant-wide admin consent for delegated or application permissions of any existing enterprise app, for any API. See [below](#grant-appconsentps1). |

`-TenantId` defaults to `tenantId` from the config. `ACCESSDECK_CONFIG`, `ACCESSDECK_TENANT` and `ACCESSDECK_ACCOUNT` work as in the cockpit. `Get-Help .\scripts\<script>.ps1 -Full` shows all parameters.

## Grant-AppConsent.ps1

Generalizes `Grant-AccessDeckConsent.ps1` to any enterprise app and any API — the PowerShell equivalent of the cockpit's
*App consent* tab. It merges requested permissions into the client's existing tenant-wide grant (or creates one),
keeping other permissions; `-Revoke` removes them instead. `-App` and `-Api` each accept an application (client) id,
a service principal object id, or an exact display name. AccessDeck never creates service principals: if the app or
the API has no enterprise application in the tenant, the script throws instead of provisioning one.

```powershell
# Add Policy.Read.All (delegated) to Microsoft Graph Command Line Tools, keeping its existing scopes.
.\Grant-AppConsent.ps1 -App 14d82eec-204b-4c2f-b7e8-296a70dab67e -Scope Policy.Read.All

# Grant an application permission (app role) on Microsoft Graph to an in-tenant enterprise app.
.\Grant-AppConsent.ps1 -App 'Contoso HR Sync' -AppRole User.Read.All

# A delegated permission on a different API.
.\Grant-AppConsent.ps1 -App 'Contoso HR Sync' -Api 'Contoso API' -Scope access_as_user

# Revoke it again.
.\Grant-AppConsent.ps1 -App 'Contoso HR Sync' -AppRole User.Read.All -Revoke
```

Needs an active **Cloud Application Administrator** or **Application Administrator** role for any API, except
Microsoft Graph application permissions, which need **Privileged Role Administrator**. The sign-in asks for
`Application.Read.All`, `DelegatedPermissionGrant.ReadWrite.All` and `AppRoleAssignment.ReadWrite.All`.

