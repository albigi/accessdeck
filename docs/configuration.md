# Configuration

[← README](../README.md)

Every setting can come from a **config file**, **environment variables** or the **command line**. Precedence: **command line > environment > config file > built-in default**. Favourite roles and tracked TAP users from options are *added* to those in the file.

## Config file

AccessDeck uses the first file it finds:

1. `--config <path>` or `ACCESSDECK_CONFIG` (an error if it does not exist);
2. `accessdeck.json`, then `pim-config.json` (legacy name), in the current directory, next to the executable, or in a parent folder of either;
3. `%LOCALAPPDATA%\AccessDeck\accessdeck.json` (the per-user config).

`--no-config` ignores config files entirely. Comments and trailing commas are allowed. The PowerShell scripts use the same file and search order. A complete example is [`accessdeck.example.json`](../accessdeck.example.json); [`accessdeck.schema.json`](../accessdeck.schema.json) gives editors validation and IntelliSense through `"$schema"`.

```jsonc
{
  "$schema": "https://raw.githubusercontent.com/albigi/accessdeck/main/accessdeck.schema.json",
  "tenantId": "contoso.onmicrosoft.com",      // GUID or verified domain
  "userPrincipalName": "admin@contoso.com",   // optional: refuse sign-in as any other account (B2B guest UPNs match)
  "auth": "broker",                           // broker | browser | devicecode
  "azure": true,                              // false: directory roles and TAPs only, no Azure Resource Manager
  "startTab": "pim",                          // pim | tap | consent
  "updateCheck": true,                        // false: never check GitHub for a newer release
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
| `updateCheck` | `true` | Check GitHub for a newer release and offer it (cockpit, see [Updates](usage.md#updates)). |
| `defaults.justification` | `PIM activation via AccessDeck` | Justification sent with activations. |
| `defaults.durationHours` | `8` | Requested activation duration (clamped to policy). |
| `defaults.ticketNumber` / `ticketSystem` | – | Ticket information, when roles require it. |
| `entraRoles[]` | – | Favourite directory roles (★, **F4** checks them). A string or `{ role, directoryScopeId?, enabled? }`. The scripts activate exactly this list. |
| `azureRoles[]` | – | Favourite Azure roles: `{ role, subscription (name or id) \| scope, enabled? }`. |
| `tap.lifetimeHours` / `tap.usableOnce` | `8` / `false` | Defaults of the *Issue TAP* dialog. |
| `tap.users[]` | – | Users tracked on the TAP tab: UPN strings or `{ userPrincipalName, displayName?, id? }`. Written by *Save to config* (**F9**). |

## Command line and environment variables

Each option (except `--home`, `--exit-after`, `--sign-out`, `--tap-reusable`, `--version` and `--help`) can also be set as `ACCESSDECK_<OPTION>`, with dashes turned into underscores. Repeatable options take `;` or `,` separated lists in the environment, and a repeatable option given on the command line replaces the environment list.

| Option | Environment | Meaning |
|---|---|---|
| `-c`, `--config <path>` | `ACCESSDECK_CONFIG` | Config file. |
| `--no-config` | `ACCESSDECK_NO_CONFIG=1` | Ignore config files. |
| `-t`, `--tenant <id\|domain>` | `ACCESSDECK_TENANT` | Tenant. |
| `-u`, `--account <upn>` | `ACCESSDECK_ACCOUNT` | Expected account. |
| `--auth broker\|browser\|devicecode` | `ACCESSDECK_AUTH` | Sign-in method. |
| `--no-azure` | `ACCESSDECK_NO_AZURE=1` | Skip Azure Resource Manager. |
| `--no-update-check` | `ACCESSDECK_NO_UPDATE_CHECK=1` | Don't check for a newer release. |
| `-j`, `--justification <text>` | `ACCESSDECK_JUSTIFICATION` | Activation justification. |
| `-d`, `--duration <hours>` | `ACCESSDECK_DURATION` | Activation duration. |
| `--ticket <n>`, `--ticket-system <name>` | `ACCESSDECK_TICKET`, `ACCESSDECK_TICKET_SYSTEM` | Ticket information. |
| `-r`, `--role <name>` *(repeatable)* | `ACCESSDECK_ROLE` | Favourite directory role. |
| `-a`, `--azure-role <role@scope>` *(repeatable)* | `ACCESSDECK_AZURE_ROLE` | Favourite Azure role; scope is a subscription name/id or a scope starting with `/`, e.g. `Owner@My Subscription`. |
| `--tap-lifetime <hours>` | `ACCESSDECK_TAP_LIFETIME` | Default TAP lifetime. |
| `--tap-once` / `--tap-reusable` | `ACCESSDECK_TAP_ONCE=1` | Default TAP usage. |
| `--tap-user <upn>` *(repeatable)* | `ACCESSDECK_TAP_USER` | Track a user on the TAP tab. |
| `--tab pim\|tap\|consent` | `ACCESSDECK_TAB` | Start tab. |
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

## Local state

The home folder (`%LOCALAPPDATA%\AccessDeck`, or `--home` / `ACCESSDECK_HOME`) holds the per-user config, the remembered account per tenant, the tracked TAP users and App consent apps per tenant, and the result of the last update check (`update-check.json`). Tokens are cached by MSAL in the operating system's protected token cache (DPAPI on Windows), never in plain files.

