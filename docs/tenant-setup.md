# Tenant setup

[← README](../README.md)

These steps are done once per tenant by an administrator. Each links to the Microsoft Learn page with the full procedure.

## 1. Make users eligible for roles (PIM)

- **Directory roles**: *Entra admin center → ID Governance → Privileged Identity Management → Microsoft Entra roles → Roles → (role) → Add assignments*, with assignment type **Eligible**. ([Assign Entra roles in PIM](https://learn.microsoft.com/entra/id-governance/privileged-identity-management/pim-how-to-add-role-to-user))
- **Azure resource roles**: *PIM → Azure resources →* (management group, subscription or resource group) *→ Roles → Add assignments → Eligible*. ([Assign Azure resource roles in PIM](https://learn.microsoft.com/entra/id-governance/privileged-identity-management/pim-resource-roles-assign-roles))
- Role-assignable groups (PIM for Groups) are not supported yet.

## 2. Review the role settings

*PIM → (Microsoft Entra roles | Azure resources) → Settings → (role)*. AccessDeck reads and honours these settings ([Configure Entra role settings](https://learn.microsoft.com/entra/id-governance/privileged-identity-management/pim-how-to-change-default-settings)):

| Setting | Effect in AccessDeck |
|---|---|
| Activation maximum duration | Requested durations longer than the maximum are clamped per role. Shown in the *Policy* column. |
| Require MFA / Microsoft Entra authentication context | Triggers a claims challenge; AccessDeck re-authenticates and retries automatically. For authentication contexts, a Conditional Access policy must target the context. |
| Require justification / ticket information | Sent from `defaults.justification` / `ticketNumber` / `ticketSystem` (or `--justification`, `--ticket`, `--ticket-system`). |
| Require approval | Activation is submitted and shown as **◐ awaiting approval** until an approver acts. |

## 3. Grant admin consent for the Graph scopes

AccessDeck and the scripts sign in to Microsoft Graph with the first-party **Microsoft Graph Command Line Tools** public client (`14d82eec-204b-4c2f-b7e8-296a70dab67e`), so **no app registration is needed**. They use these delegated scopes:

| Scope | Used for |
|---|---|
| `RoleEligibilitySchedule.Read.Directory`, `RoleAssignmentSchedule.ReadWrite.Directory`, `RoleManagementPolicy.Read.Directory` | Listing, activating and deactivating directory roles and reading their policies |
| `UserAuthenticationMethod.ReadWrite.All`, `User.ReadBasic.All` | Reading, issuing and deleting TAPs; searching users |
| `AuditLog.Read.All` | TAP *Discover* only (authentication methods registration report) |
| `User.Read` | Signed-in user |

Most of these require admin consent. The *Grant admin consent* button on the Enterprise application only grants the scopes the app declares statically (`User.Read`), so use one of these instead (signed in with an active **Privileged Role Administrator** or **Global Administrator** role):

- **Script (recommended)**: `scripts\Grant-AccessDeckConsent.ps1 -TenantId contoso.onmicrosoft.com`. It adds the missing scopes to the tenant-wide grant and keeps existing ones. `-WhatIf` previews the change. The script is in `accessdeck-scripts.zip` on each release (or the `scripts` folder of the repo) and needs PowerShell 7 with `Install-Module Microsoft.Graph.Authentication`.
- **Browser**: open the admin consent endpoint and accept:
  ```
  https://login.microsoftonline.com/<tenant>/v2.0/adminconsent?client_id=14d82eec-204b-4c2f-b7e8-296a70dab67e&redirect_uri=http://localhost&scope=https://graph.microsoft.com/RoleEligibilitySchedule.Read.Directory https://graph.microsoft.com/RoleAssignmentSchedule.ReadWrite.Directory https://graph.microsoft.com/RoleManagementPolicy.Read.Directory https://graph.microsoft.com/UserAuthenticationMethod.ReadWrite.All https://graph.microsoft.com/User.ReadBasic.All https://graph.microsoft.com/AuditLog.Read.All https://graph.microsoft.com/User.Read
  ```
  The final redirect to `localhost` shows a connection error, which is expected. ([Grant tenant-wide admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent))

Azure resource roles use Azure Resource Manager (`https://management.azure.com/user_impersonation`), which needs no admin consent.

## 4. App consent tab (optional)

The cockpit's *App consent* tab, and the equivalent `scripts\Grant-AppConsent.ps1`, grant or revoke tenant-wide admin
consent for delegated or application permissions of any existing enterprise app, for any API. They need three
additional delegated scopes on the Microsoft Graph Command Line Tools client: `Application.Read.All`,
`DelegatedPermissionGrant.ReadWrite.All` and `AppRoleAssignment.ReadWrite.All`. Grant them with:

```powershell
scripts\Grant-AccessDeckConsent.ps1 -IncludeAppConsent
```

They are opt-in (not part of the default `Grant-AccessDeckConsent.ps1` run) because the client is shared by every
Graph PowerShell user in the tenant; the scopes are still bounded by each user's own directory role, since they are
delegated, not application permissions:

| Role (activate on the PIM tab) | Can grant |
|---|---|
| Cloud Application Administrator, Application Administrator | Delegated permissions for **any** API, Microsoft Graph included; application permissions for any API **except Microsoft Graph** |
| Privileged Role Administrator | Everything, including Microsoft Graph application permissions |

## 5. Enable Temporary Access Pass (for the TAP tab)

*Entra admin center → Protection → Authentication methods → Policies → Temporary Access Pass*: enable it, target the users (or groups) who should be able to receive a TAP, and review the settings: minimum, maximum and default lifetime, length, and **one-time use** (turn it off to allow reusable TAPs). ([Configure Temporary Access Pass](https://learn.microsoft.com/entra/identity/authentication/howto-authentication-temporary-access-pass))

## 6. Roles that operators need (activate them in AccessDeck)

| Task | Minimum role |
|---|---|
| Activate your own eligible roles | Eligible assignment only |
| Issue or delete a TAP for non-admin users | **Authentication Administrator** |
| Issue or delete a TAP for administrators | **Privileged Authentication Administrator** |
| TAP *Discover* (find users that have a TAP) | **Reports Reader**, Security Reader or Global Reader |
| Grant the admin consent (step 3) | Privileged Role Administrator or Global Administrator |
| Grant or revoke app consent (App consent tab, step 4) | **Cloud Application Administrator** or Application Administrator; Privileged Role Administrator for Microsoft Graph application permissions |

A typical workflow: start AccessDeck, activate *Authentication Administrator* on the PIM tab, then switch to the TAP tab with **Tab**.

