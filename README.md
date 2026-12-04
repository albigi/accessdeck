# AccessDeck

[![CI](https://github.com/albigi/accessdeck/actions/workflows/ci.yml/badge.svg)](https://github.com/albigi/accessdeck/actions/workflows/ci.yml)

**AccessDeck** is a keyboard-driven terminal cockpit for day-to-day Microsoft Entra privileged access:

- **PIM roles**: see every role you are *eligible* for (Entra ID directory roles and Azure resource roles) with its activation policy and whether it is active. Check one or more roles and activate or deactivate them in one go.
- **Temporary Access Pass (TAP)**: track a set of users, see whether each has a TAP and how long it is valid, and issue or delete TAPs for one or more users at once.

It ships with PowerShell scripts that do the same work non-interactively (for automation) and grant the required admin consent.

> AccessDeck is a community project. It is **not** an official Microsoft product and is not supported by Microsoft.

```
┌┤AccessDeck├────────────────────────────────────────────────────────────────────────────────────────────────────────┐
│ you@contoso.com │ Graph ● ARM ● │ refreshed 10:41:54                                                               │
│ ▸ PIM roles   Temporary Access Pass   Tab ⇄ switch tab                                                             │
│╭┤Eligible roles (7: 5 directory, 2 Azure) · ● 1 active · ○ 6 not active · 2 checked├──────────────────────────────╮│
││    State                  ★ Type      Role                          Scope             Policy                     ││
││[x] ○ not active           ★ Directory Application Administrator     Tenant            max 4h, justif.            ││
││[ ] ● ACTIVE · 3h 11m left ★ Directory User Administrator            Tenant            max 8h, justif.            ││
││[ ] ◐ awaiting approval      Directory Privileged Role Administrator Tenant            max 2h, approval, justif.  ││
││[x] ○ not active           ★ Azure     Owner                         Contoso-Dev (sub) max 8h, justif.            ││
││⟦ Activate ⟧  ⟦ ★ Favorites ⟧  ⟦ Clear checks ⟧  ⟦ Refresh ⟧ Directory  Azure  ● active  ◐ requested  ○ not active││
│╰──────────────────────────────────────────────────────────────────────────────────────────────────────────────────╯│
│╭┤Active roles (2: 2 directory, 0 Azure) · 1 PIM activation(s), 1 permanent├───────────────────────────────────────╮│
││[ ] Directory User Administrator Tenant PIM activation    Thu 21:41  Fri 01:53  3h 11m                            ││
││⟦ Deactivate ⟧  ⟦ Refresh ⟧                                                                                       ││
│╭┤Activity├────────────────────────────────────────────────────────────────────────────────────────────────────────╮│
││10:41:54  ✔ Activation: 2 of 2 succeeded.                                                                         ││
│ F1 Help │ Ctrl+Q Quit │ F5 Refresh │ F2 Activate │ F3 Deactivate │ F4 Favorites │ F6 Clear │                       │
```

Try it without a tenant: `accessdeck --demo`.

## Contents

- [Prerequisites](#prerequisites)
- [Directory (tenant) setup](#directory-tenant-setup)
- [Install and run](#install-and-run)
- [Configuration](#configuration)
- [Using the cockpit](#using-the-cockpit)
- [PowerShell scripts](#powershell-scripts)
- [Build from source](#build-from-source)
- [Security notes](#security-notes)

## Prerequisites

| What | Why |
|---|---|
| Windows 10/11 (x64 or Arm64), Windows Terminal recommended, window of at least 120×30 | The released binaries target Windows. The code is cross-platform .NET (Terminal.Gui) and builds on Linux/macOS, where sign-in falls back to the browser; those platforms are not regularly tested. |
| A Microsoft Entra ID tenant with **Microsoft Entra ID P2** or **Microsoft Entra ID Governance** licenses | Required for Privileged Identity Management. TAP itself has no license requirement. |
| An account with **eligible** PIM assignments | AccessDeck activates eligibilities; it does not create them. |
| Tenant-wide admin consent for the Graph scopes listed below | A one-time task for an administrator, see [Grant admin consent](#3-grant-admin-consent-for-the-graph-scopes). |
| *Optional:* [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) | Reused for Azure Resource Manager tokens when you are already signed in with the same account (avoids a second prompt). Required by `Invoke-PimActivation.ps1` for Azure roles. |
| *For the scripts:* PowerShell 7+ and the `Microsoft.Graph.Authentication` module | `Install-Module Microsoft.Graph.Authentication -Scope CurrentUser` |
| *To build:* [.NET 10 SDK](https://dotnet.microsoft.com/download) | See [Build from source](#build-from-source). |

## Directory (tenant) setup

These steps are done once per tenant by an administrator. Each links to the Microsoft Learn page with the full procedure.

### 1. Make users eligible for roles (PIM)

- **Directory roles**: *Entra admin center → ID Governance → Privileged Identity Management → Microsoft Entra roles → Roles → (role) → Add assignments*, with assignment type **Eligible**. ([Assign Entra roles in PIM](https://learn.microsoft.com/entra/id-governance/privileged-identity-management/pim-how-to-add-role-to-user))
- **Azure resource roles**: *PIM → Azure resources →* (management group, subscription or resource group) *→ Roles → Add assignments → Eligible*. ([Assign Azure resource roles in PIM](https://learn.microsoft.com/entra/id-governance/privileged-identity-management/pim-resource-roles-assign-roles))
- Role-assignable groups (PIM for Groups) are not supported yet.

### 2. Review the role settings

*PIM → (Microsoft Entra roles | Azure resources) → Settings → (role)*. AccessDeck reads and honours these settings ([Configure Entra role settings](https://learn.microsoft.com/entra/id-governance/privileged-identity-management/pim-how-to-change-default-settings)):

| Setting | Effect in AccessDeck |
|---|---|
| Activation maximum duration | Requested durations longer than the maximum are clamped per role. Shown in the *Policy* column. |
| Require MFA / Microsoft Entra authentication context | Triggers a claims challenge; AccessDeck re-authenticates and retries automatically. For authentication contexts, a Conditional Access policy must target the context. |
| Require justification / ticket information | Sent from `defaults.justification` / `ticketNumber` / `ticketSystem` (or `--justification`, `--ticket`, `--ticket-system`). |
| Require approval | Activation is submitted and shown as **◐ awaiting approval** until an approver acts. |

### 3. Grant admin consent for the Graph scopes

AccessDeck and the scripts sign in to Microsoft Graph with the first-party **Microsoft Graph Command Line Tools** public client (`14d82eec-204b-4c2f-b7e8-296a70dab67e`), so **no app registration is needed**. They use these delegated scopes:

| Scope | Used for |
|---|---|
| `RoleEligibilitySchedule.Read.Directory`, `RoleAssignmentSchedule.ReadWrite.Directory`, `RoleManagementPolicy.Read.Directory` | Listing, activating and deactivating directory roles and reading their policies |
| `UserAuthenticationMethod.ReadWrite.All`, `User.ReadBasic.All` | Reading, issuing and deleting TAPs; searching users |
| `AuditLog.Read.All` | TAP *Discover* only (authentication methods registration report) |
| `User.Read` | Signed-in user |

Most of these require admin consent. The *Grant admin consent* button on the Enterprise application only grants the scopes the app declares statically (`User.Read`), so use one of these instead (signed in with an active **Privileged Role Administrator** or **Global Administrator** role):

- **Script (recommended)**: `scripts\Grant-AccessDeckConsent.ps1 -TenantId contoso.onmicrosoft.com`. It adds the missing scopes to the tenant-wide grant and keeps existing ones. `-WhatIf` previews the change.
- **Browser**: open the admin consent endpoint and accept:
  ```
  https://login.microsoftonline.com/<tenant>/v2.0/adminconsent?client_id=14d82eec-204b-4c2f-b7e8-296a70dab67e&redirect_uri=http://localhost&scope=https://graph.microsoft.com/RoleEligibilitySchedule.Read.Directory https://graph.microsoft.com/RoleAssignmentSchedule.ReadWrite.Directory https://graph.microsoft.com/RoleManagementPolicy.Read.Directory https://graph.microsoft.com/UserAuthenticationMethod.ReadWrite.All https://graph.microsoft.com/User.ReadBasic.All https://graph.microsoft.com/AuditLog.Read.All https://graph.microsoft.com/User.Read
  ```
  The final redirect to `localhost` shows a connection error, which is expected. ([Grant tenant-wide admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent))

Azure resource roles use Azure Resource Manager (`https://management.azure.com/user_impersonation`), which needs no admin consent.

### 4. Enable Temporary Access Pass (for the TAP tab)

*Entra admin center → Protection → Authentication methods → Policies → Temporary Access Pass*: enable it, target the users (or groups) who should be able to receive a TAP, and review the settings: minimum, maximum and default lifetime, length, and **one-time use** (turn it off to allow reusable TAPs). ([Configure Temporary Access Pass](https://learn.microsoft.com/entra/identity/authentication/howto-authentication-temporary-access-pass))

### 5. Roles that operators need (activate them in AccessDeck)

| Task | Minimum role |
|---|---|
| Activate your own eligible roles | Eligible assignment only |
| Issue or delete a TAP for non-admin users | **Authentication Administrator** |
| Issue or delete a TAP for administrators | **Privileged Authentication Administrator** |
| TAP *Discover* (find users that have a TAP) | **Reports Reader**, Security Reader or Global Reader |
| Grant the admin consent (step 3) | Privileged Role Administrator or Global Administrator |

A typical workflow: start AccessDeck, activate *Authentication Administrator* on the PIM tab, then switch to the TAP tab with **Tab**.

## Install and run

Download `accessdeck-<version>-win-x64.zip` or `-win-arm64.zip` from [Releases](https://github.com/albigi/accessdeck/releases), extract it and run:

```powershell
accessdeck --demo                                     # simulated tenant: explore the UI, nothing is sent anywhere
accessdeck --tenant contoso.onmicrosoft.com           # real tenant, no config file needed
accessdeck                                            # uses accessdeck.json (see Configuration)
accessdeck --help
```

The releases are self-contained (no .NET runtime needed). On first use Windows may show a SmartScreen warning because the binaries are not code-signed.

Sign-in uses the Windows account manager (WAM) by default, so it supports Windows Hello, FIDO2 keys and device-bound tokens. Use `--auth browser` or `--auth devicecode` if needed. The account is remembered per tenant; `accessdeck --sign-out` forgets it.

## Configuration

Every setting can come from a **config file**, **environment variables** or the **command line**. Precedence: **command line > environment > config file > built-in default**. Favourite roles and tracked TAP users from options are *added* to those in the file.

### Config file

AccessDeck uses the first file it finds:

1. `--config <path>` or `ACCESSDECK_CONFIG` (an error if it does not exist);
2. `accessdeck.json`, then `pim-config.json` (legacy name), in the current directory, next to the executable, or in a parent folder of either;
3. `%LOCALAPPDATA%\AccessDeck\accessdeck.json` (the per-user config).

`--no-config` ignores config files entirely. Comments and trailing commas are allowed. The PowerShell scripts use the same file and search order. A complete example is [`accessdeck.example.json`](accessdeck.example.json); [`accessdeck.schema.json`](accessdeck.schema.json) gives editors validation and IntelliSense through `"$schema"`.

```jsonc
{
  "$schema": "https://raw.githubusercontent.com/albigi/accessdeck/main/accessdeck.schema.json",
  "tenantId": "contoso.onmicrosoft.com",      // GUID or verified domain
  "userPrincipalName": "admin@contoso.com",   // optional: refuse sign-in as any other account (B2B guest UPNs match)
  "auth": "broker",                           // broker | browser | devicecode
  "azure": true,                              // false: directory roles and TAPs only, no Azure Resource Manager
  "startTab": "pim",                          // pim | tap
  "defaults": { "justification": "Routine administration", "durationHours": 8, "ticketNumber": "", "ticketSystem": "" },
  "entraRoles": [ "User Administrator", { "role": "Groups Administrator", "directoryScopeId": "/administrativeUnits/<id>" } ],
  "azureRoles": [ { "role": "Contributor", "subscription": "My Subscription" }, { "role": "Reader", "scope": "/subscriptions/<id>/resourceGroups/rg" } ],
  "tap": { "lifetimeHours": 8, "usableOnce": false, "users": [ "adele.vance@contoso.com" ] }
}
```

| Key | Default | Meaning |
|---|---|---|
| `tenantId` | *(required)* | Tenant to sign in to. |
| `userPrincipalName` | – | Expected account. |
| `auth` | `broker` | Sign-in method (cockpit). |
| `azure` | `true` | Include Azure resource roles. |
| `startTab` | `pim` | Tab shown at start (cockpit). |
| `defaults.justification` | `PIM activation via AccessDeck` | Justification sent with activations. |
| `defaults.durationHours` | `8` | Requested activation duration (clamped to policy). |
| `defaults.ticketNumber` / `ticketSystem` | – | Ticket information, when roles require it. |
| `entraRoles[]` | – | Favourite directory roles (★, **F4** checks them). A string or `{ role, directoryScopeId?, enabled? }`. The scripts activate exactly this list. |
| `azureRoles[]` | – | Favourite Azure roles: `{ role, subscription (name or id) \| scope, enabled? }`. |
| `tap.lifetimeHours` / `tap.usableOnce` | `8` / `false` | Defaults of the *Issue TAP* dialog. |
| `tap.users[]` | – | Users tracked on the TAP tab: UPN strings or `{ userPrincipalName, displayName?, id? }`. Written by *Save to config* (**F9**). |

### Command line and environment variables

Each option (except `--home`, `--exit-after`, `--sign-out`, `--tap-reusable`, `--version` and `--help`) can also be set as `ACCESSDECK_<OPTION>`, with dashes turned into underscores. Repeatable options take `;` or `,` separated lists in the environment, and a repeatable option given on the command line replaces the environment list.

| Option | Environment | Meaning |
|---|---|---|
| `-c`, `--config <path>` | `ACCESSDECK_CONFIG` | Config file. |
| `--no-config` | `ACCESSDECK_NO_CONFIG=1` | Ignore config files. |
| `-t`, `--tenant <id\|domain>` | `ACCESSDECK_TENANT` | Tenant. |
| `-u`, `--account <upn>` | `ACCESSDECK_ACCOUNT` | Expected account. |
| `--auth broker\|browser\|devicecode` | `ACCESSDECK_AUTH` | Sign-in method. |
| `--no-azure` | `ACCESSDECK_NO_AZURE=1` | Skip Azure Resource Manager. |
| `-j`, `--justification <text>` | `ACCESSDECK_JUSTIFICATION` | Activation justification. |
| `-d`, `--duration <hours>` | `ACCESSDECK_DURATION` | Activation duration. |
| `--ticket <n>`, `--ticket-system <name>` | `ACCESSDECK_TICKET`, `ACCESSDECK_TICKET_SYSTEM` | Ticket information. |
| `-r`, `--role <name>` *(repeatable)* | `ACCESSDECK_ROLE` | Favourite directory role. |
| `-a`, `--azure-role <role@scope>` *(repeatable)* | `ACCESSDECK_AZURE_ROLE` | Favourite Azure role; scope is a subscription name/id or a scope starting with `/`, e.g. `Owner@My Subscription`. |
| `--tap-lifetime <hours>` | `ACCESSDECK_TAP_LIFETIME` | Default TAP lifetime. |
| `--tap-once` / `--tap-reusable` | `ACCESSDECK_TAP_ONCE=1` | Default TAP usage. |
| `--tap-user <upn>` *(repeatable)* | `ACCESSDECK_TAP_USER` | Track a user on the TAP tab. |
| `--tab pim\|tap` | `ACCESSDECK_TAB` | Start tab. |
| `--home <dir>` | `ACCESSDECK_HOME` | Folder for local state and the per-user config (default `%LOCALAPPDATA%\AccessDeck`). |
| `--demo` | `ACCESSDECK_DEMO=1` | Simulated tenant. |
| `--sign-out` | – | Forget remembered accounts and exit. |
| `-v`, `--version` / `-h`, `--help` | – | Version / help. |
| `--driver <name>`, `--exit-after <s>` | `ACCESSDECK_DRIVER` | Diagnostics (Terminal.Gui driver, auto-quit). |

Examples:

```powershell
accessdeck -t contoso.onmicrosoft.com -r "User Administrator" -r "Authentication Administrator" --no-azure
accessdeck --tab tap --tap-user adele.vance@contoso.com --tap-user alex.wilber@contoso.com --tap-lifetime 4
$env:ACCESSDECK_TENANT = 'contoso.onmicrosoft.com'; $env:ACCESSDECK_JUSTIFICATION = 'On-call'; accessdeck
```

### Local state

The home folder (`%LOCALAPPDATA%\AccessDeck`, or `--home` / `ACCESSDECK_HOME`) holds the per-user config, the remembered account per tenant, and the tracked TAP users per tenant. Tokens are cached by MSAL in the operating system's protected token cache (DPAPI on Windows), never in plain files.

## Using the cockpit

### Keys

The cockpit has two tabs. **Tab / Shift+Tab** switch between them (or click a tab name); the tab names never take focus, so the arrow keys always stay inside the current tab. There the **arrow keys** move through the table rows and, past the first or last row, into the button bar below the table (← / → move along the buttons, Enter or Space presses one) and on to the next table. Every action is available both as a button and as an F-key.

| Key | PIM roles tab | Temporary Access Pass tab |
|---|---|---|
| Space / Enter | check / uncheck row | check / uncheck row |
| Ctrl+A | check / uncheck all rows | check / uncheck all rows |
| F2 | activate checked eligible roles (*Activate*) | issue a TAP for checked users (*Issue TAP*) |
| F3 | deactivate checked active roles (*Deactivate*) | delete the TAP of checked users (*Delete TAP*) |
| F4 | check favorite roles ★ (*★ Favorites*) | add users to track — directory search (*Add users…*) |
| F6 | clear checks (*Clear checks*) | discover users with a registered TAP (*Discover*) |
| F7 | – | stop tracking checked users (*Untrack*) |
| F9 | – | save tracked users to the config (*Save to config…*) |
| F5 | refresh (*Refresh*) | refresh (*Refresh*) |
| Tab, Shift+Tab, F8, Ctrl+PgUp/PgDn, click | switch tab | switch tab |
| F1 / Ctrl+Q | help / quit | help / quit |

If nothing is checked, actions apply to the current row of the table whose frame has focus.

Focus never changes the background: the current tab, the focused frame title and buttons are shown in bright bold text, and the cursor row of the focused table in bold underlined text (keeping its state colour). Tables without focus show no cursor.

### Behaviour

- **Role state and type.** The *State* column shows **● ACTIVE** (with the time left, or *permanent*), **◐ activating… / awaiting approval**, or **○ not active**. The *Type* column distinguishes **Directory** roles (Entra ID) from **Azure** resource roles. Both tables are grouped by type.
- **Actions** (activate, deactivate, issue/delete TAP, discover) run behind a modal *Please wait* dialog. The outcome is shown in a results dialog and in the activity log (e.g. `✔ Activation: 2 of 2 succeeded.`). Background refreshes never block actions.
- **Favourites.** Roles listed in the config or given with `--role` / `--azure-role` are marked ★. AccessDeck warns about favourites you are not eligible for.
- **TAP.** A user can only have one TAP, so issuing replaces the existing one (with a confirmation if it is still valid). Issued codes are shown only in the result dialog (with *Copy*) and are never logged or stored.
- **Tracked users.** *Save to config* (**F9**) writes the tracked users to `tap.users` of the loaded config file (or the per-user config), keeping all other settings. The file is rewritten as plain JSON, so comments are lost. In demo mode it never writes the real config.
- **Refresh.** Remaining times update every 30 s, and data every 5 minutes and shortly after each change.
- **Azure sign-in.** Azure Resource Manager reuses an Azure CLI login of the same account when present, otherwise it signs in interactively. If ARM is unavailable, the cockpit continues with directory roles only.

## PowerShell scripts

The [`scripts`](scripts) folder contains PowerShell 7 scripts that share the config file with the cockpit:

| Script | Purpose |
|---|---|
| `Invoke-PimActivation.ps1` | Activates (or `-Deactivate`s) every enabled role in `entraRoles` / `azureRoles` concurrently. Supports `-Target Entra\|Azure`, `-DurationHours`, `-Justification`, `-WhatIf`, `-PassThru`. Azure roles need the Azure CLI. |
| `New-ReusableTap.ps1` | Creates TAPs for users given by display name, UPN, mail or object id: `.\New-ReusableTap.ps1 'Adele Vance', alex.wilber@contoso.com -LifetimeHours 4`. Supports `-StartDateTime`, `-EndDateTime`, `-Force`, `-PassThru`, pipeline input. |
| `Grant-AccessDeckConsent.ps1` | One-time tenant-wide admin consent, see [step 3](#3-grant-admin-consent-for-the-graph-scopes). |

`-TenantId` defaults to `tenantId` from the config. `ACCESSDECK_CONFIG`, `ACCESSDECK_TENANT` and `ACCESSDECK_ACCOUNT` work as in the cockpit. `Get-Help .\scripts\<script>.ps1 -Full` shows all parameters.

## Build from source

```powershell
git clone https://github.com/albigi/accessdeck && cd accessdeck
dotnet build AccessDeck.slnx
dotnet test AccessDeck.slnx
dotnet run --project src/AccessDeck -- --demo
dotnet publish src/AccessDeck -c Release -r win-arm64 --self-contained -o dist   # or win-x64; produces dist\accessdeck.exe
```

- Packages are restored from nuget.org (`nuget.config`). Behind a corporate feed, create a git-ignored `Directory.Build.local.props` next to `Directory.Build.props`:
  ```xml
  <Project>
    <PropertyGroup>
      <RestoreSources>https://your-feed/nuget/v3/index.json</RestoreSources>
    </PropertyGroup>
  </Project>
  ```
- Package versions are managed centrally in `Directory.Packages.props`. The version is set in `Directory.Build.props` (releases override it from the tag).
- The tests are xUnit v3 and include a headless UI run of the demo cockpit. The test project is also an executable (`tests\AccessDeck.Tests\bin\Debug\net10.0\AccessDeck.Tests.exe`).
- **CI** (`.github/workflows/ci.yml`) builds and tests on Windows and Linux, publishes and smoke-tests the Windows binary, and parses and lints the scripts with PSScriptAnalyzer. Pushing a `v*` tag runs `release.yml`, which publishes self-contained `win-x64` and `win-arm64` zips with SHA-256 checksums to a GitHub release.

## Security notes

- AccessDeck only uses delegated permissions: it can never do more than the signed-in user is allowed to do, and role activation is governed by your PIM policies (MFA, approval, justification).
- No secrets, tokens or TAP codes are written to disk or logs by AccessDeck. Config files contain only tenant, account and role names, but are git-ignored by default: do not commit them.
- See [SECURITY.md](SECURITY.md) to report a vulnerability.

## Contributing and license

See [CONTRIBUTING.md](CONTRIBUTING.md). Licensed under the [MIT License](LICENSE).
