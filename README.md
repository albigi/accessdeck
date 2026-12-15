# AccessDeck

[![CI](https://github.com/albigi/accessdeck/actions/workflows/ci.yml/badge.svg)](https://github.com/albigi/accessdeck/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/albigi/accessdeck?include_prereleases&sort=semver)](https://github.com/albigi/accessdeck/releases)

**A Windows terminal app featuring a cockpit for Microsoft Entra ID privileged access.**

- **PIM roles**: see every directory (Entra ID) and Azure role you are eligible for, which ones are active and for how long, and activate or deactivate several at once.
- **Temporary Access Passes**: track users, see whether each has a TAP and until when, and issue or delete TAPs in bulk.
- **App consent**: track enterprise apps, see their tenant-wide admin consent, and grant or revoke delegated or application permissions for any API (for example Policy.Read.All on Microsoft Graph Command Line Tools, which the portal can't add).

![AccessDeck in demo mode showing eligible and active PIM roles](docs/assets/demo.png)


> Community project, not an official Microsoft product.

## Get it

Each [release](https://github.com/albigi/accessdeck/releases) has a single self-contained executable per architecture. It needs no .NET runtime and no installer: download it and run it.

| Your PC | Asset |
|---|---|
| Intel / AMD (x64) | `accessdeck-win-x64.exe` |
| Arm64 (Snapdragon / Surface Pro X / Copilot+ PCs) | `accessdeck-win-arm64.exe` |

Pin a specific version, or take the latest:

```powershell
$arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }

gh release download v0.1.0 -R albigi/accessdeck -p "accessdeck-win-$arch.exe" -p SHA256SUMS.txt   # pinned
gh release download        -R albigi/accessdeck -p "accessdeck-win-$arch.exe" -p SHA256SUMS.txt   # latest

# optional: verify the checksum
(Get-FileHash "accessdeck-win-$arch.exe").Hash -eq ((Select-String "accessdeck-win-$arch.exe" SHA256SUMS.txt).Line -split ' ')[0]

.\accessdeck-win-$arch.exe --demo
```

Downloading from the browser works too. The binaries aren't code-signed, so Windows SmartScreen may ask for confirmation the first time; `Unblock-File` on the file avoids that. Rename the file to `accessdeck.exe` and put it on your `PATH` if you like. `accessdeck --version` shows which version you have.

Releases after v0.1.1 keep themselves up to date: when a newer release is out, the status bar offers **Ctrl+U** to update and restart, keeping the file name and folder (see [Updates](docs/usage.md#updates)).

## Quick start

1. **Try it without a tenant**: `accessdeck --demo` (simulated data, nothing is sent anywhere).
2. **One-time tenant setup** (an admin): grant consent for the Graph permissions AccessDeck uses, and enable TAP if you want the TAP tab. See [Tenant setup](docs/tenant-setup.md); the consent is a single script, `scripts\Grant-AccessDeckConsent.ps1`.
3. **Run it** against your tenant:
   ```powershell
   accessdeck --tenant contoso.onmicrosoft.com
   ```
   Sign in, check roles with **Space**, and press **F2** (or the *Activate* button). **Tab** switches to the TAP tab. **F1** shows all keys.

To avoid typing options every time, save them in `accessdeck.json` next to the exe or in `%LOCALAPPDATA%\AccessDeck`:

```jsonc
{
  "tenantId": "contoso.onmicrosoft.com",
  "defaults": { "justification": "Routine administration", "durationHours": 4 },
  "entraRoles": [ "User Administrator", "Authentication Administrator" ],   // favourites ★, F4 checks them all
  "azureRoles": [ { "role": "Contributor", "subscription": "My Subscription" } ],
  "tap": { "users": [ "adele.vance@contoso.com" ] }
}
```

Every setting can also be an `ACCESSDECK_*` environment variable or a command-line option (`accessdeck --help`).

## Requirements

- Windows 10 or 11 (x64 or Arm64). Windows Terminal is recommended, with a window of at least 120×30.
- Microsoft Entra ID P2 or Entra ID Governance (for PIM), and roles assigned to you as **eligible**.
- Tenant-wide admin consent for the Graph scopes (once per tenant, see [Tenant setup](docs/tenant-setup.md#3-grant-admin-consent-for-the-graph-scopes)).
- For the TAP tab: an active **Authentication Administrator** role (or **Privileged Authentication Administrator** for admin users). Activate it on the PIM tab first.
- For the App consent tab: an active **Cloud Application Administrator** or **Application Administrator** role (**Privileged Role Administrator** for Microsoft Graph application permissions) and the optional app-consent scopes (see [Tenant setup](docs/tenant-setup.md#4-app-consent-tab-optional)).
- Optional: [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli). If you are already signed in with the same account, AccessDeck reuses that sign-in for Azure roles.

## Documentation

| | |
|---|---|
| [Tenant setup](docs/tenant-setup.md) | PIM eligibility and role settings, admin consent, app consent scopes, TAP policy, roles operators need |
| [Configuration](docs/configuration.md) | Config file, environment variables, command-line options, precedence |
| [Using the cockpit](docs/usage.md) | Keys, role states, actions, favourites, tracked users, app consent, updates |
| [PowerShell scripts](docs/scripts.md) | Non-interactive activation, TAP and app consent scripts, for automation |
| [Building and releasing](docs/building.md) | Build, test, publish, cut a release |

## Security

AccessDeck uses only **delegated** permissions, so it can never do more than the signed-in user can, and every activation goes through your PIM policies (MFA, approval, justification). Tokens are kept in the OS-protected MSAL cache. TAP codes are shown once and never logged or stored. Report vulnerabilities privately as described in [SECURITY.md](SECURITY.md).

## Contributing and license

See [CONTRIBUTING.md](CONTRIBUTING.md). [MIT License](LICENSE).
