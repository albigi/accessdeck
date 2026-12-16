# Using the cockpit

[← README](../README.md)

## Keys

The cockpit has three tabs: *PIM roles*, *Temporary Access Pass* and *App consent*. **Tab / Shift+Tab** cycle through them (or click a tab name); the tab names never take focus, so the arrow keys always stay inside the current tab. There the **arrow keys** move through the table rows and, past the first or last row, into the button bar below the table (← / → move along the buttons, Enter or Space presses one) and on to the next table. Every action is available both as a button and as an F-key.

| Key | PIM roles tab | Temporary Access Pass tab | App consent tab |
|---|---|---|---|
| Space / Enter | check / uncheck row | check / uncheck row | select the app (top) · check / uncheck a permission (bottom) |
| Ctrl+A | check / uncheck all rows | check / uncheck all rows | check / uncheck all permissions of the selected app |
| F2 | activate checked eligible roles (*Activate*) | issue a TAP for checked users (*Issue TAP*) | grant admin consent to the selected app (*Grant…*) |
| F3 | deactivate checked active roles (*Deactivate*) | delete the TAP of checked users (*Delete TAP*) | revoke the checked permissions of the selected app (*Revoke*) |
| F4 | check favorite roles ★ (*★ Favorites*) | add users to track — directory search (*Add users…*) | add apps to track — enterprise app search (*Add apps…*) |
| F6 | clear checks (*Clear checks*) | discover users with a registered TAP (*Discover*) | clear checks |
| F7 | – | stop tracking checked users (*Untrack*) | stop tracking the selected app (*Untrack*) |
| F9 | – | save tracked users to the config (*Save to config…*) | – |
| F5 | refresh (*Refresh*) | refresh (*Refresh*) | refresh (*Refresh*) |
| Tab, Shift+Tab, F8, Ctrl+PgUp/PgDn, click | switch tab | switch tab | switch tab |
| Ctrl+U | update and restart, when the status bar offers a newer release | same | same |
| F1 / Ctrl+Q | help / quit | help / quit | help / quit |

If nothing is checked, actions apply to the current row of the table whose frame has focus.

Focus never changes the background: the current tab, the focused frame title and buttons are shown in bright bold text, and the cursor row of the focused table in bold underlined text (keeping its state colour). Tables without focus show no cursor.

## Behaviour

- **Role state and type.** The *State* column shows **● ACTIVE** (with the time left, or *permanent*), **◐ activating… / awaiting approval**, or **○ not active**. The *Type* column distinguishes **Directory** roles (Entra ID) from **Azure** resource roles. Both tables are grouped by type.
- **Actions** (activate, deactivate, issue/delete TAP, discover, grant/revoke consent) run behind a modal *Please wait* dialog. The outcome is shown in a results dialog and in the activity log (e.g. `✔ Activation: 2 of 2 succeeded.`). Background refreshes never block actions.
- **Favourites.** Roles listed in the config or given with `--role` / `--azure-role` are marked ★. AccessDeck warns about favourites you are not eligible for.
- **TAP.** A user can only have one TAP, so issuing replaces the existing one (with a confirmation if it is still valid). Issued codes are shown only in the result dialog (with *Copy*) and are never logged or stored.
- **App consent.** The top panel lists the tracked enterprise apps, one row each with a summary of their tenant-wide admin consent; **Space** or **Enter** selects one (•). The bottom panel shows the selected app's admin-consented permissions per API: delegated (granted for all users) and application. *Add apps* searches enterprise apps by name or app ID; *Only apps registered in my tenant* hides multi-tenant apps from other publishers. *Grant* picks an API (Microsoft Graph by default; type a name or app ID and press Enter), then delegated or application permissions, showing which are already granted. It updates existing grants instead of replacing them, so it is how you add, for example, `Policy.Read.All` to *Microsoft Graph Command Line Tools*. *Revoke* removes only the checked permissions and keeps the rest of the grant. The tab never creates service principals: an app needs an enterprise app in the tenant first. It needs Cloud Application Administrator or Application Administrator (Privileged Role Administrator for Microsoft Graph application permissions) and AccessDeck's optional app-consent permissions (see [Tenant setup](tenant-setup.md#4-app-consent-tab-optional)). Tracked apps are kept in the local state, per tenant.
- **Tracked users.** *Save to config* (**F9**) writes the tracked users to `tap.users` of the loaded config file (or the per-user config), keeping all other settings. The file is rewritten as plain JSON, so comments are lost. In demo mode it never writes the real config.
- **Refresh.** Remaining times update every 30 s, and data every 5 minutes and shortly after each change.
- **Azure sign-in.** Azure Resource Manager reuses an Azure CLI login of the same account when present, otherwise it signs in interactively. If ARM is unavailable, the cockpit continues with directory roles only.

## Updates

The released executable keeps itself up to date from this repository's [GitHub releases](https://github.com/albigi/accessdeck/releases).

- **Check.** Shortly after start, and then at most every 6 hours, AccessDeck asks GitHub for the latest release (drafts and pre-releases are ignored). When it is newer, the status bar shows **Ctrl+U Update to v*x.y.z*** and the activity log says so. A failed check is logged once and retried later; it never interrupts you.
- **Update and restart (Ctrl+U).** After you confirm, AccessDeck downloads the release asset for your PC's architecture (an x64 build running on Arm64 moves to the Arm64 build), checks its SHA-256 against the release (the asset digest, or `SHA256SUMS.txt`) and that it is an AccessDeck build of the offered version, removes the *downloaded from the internet* mark (as `Unblock-File` does, so SmartScreen doesn't stop it), and swaps it in place of the running exe. File name and folder stay the same, so `PATH` entries, aliases and shortcuts keep working. The cockpit then closes and the new version starts in the same terminal with the same options. **Esc** cancels the download; nothing changes until the download is verified.
- **Previous version.** The replaced exe is kept next to the new one as `<exe>.<version>.old` (e.g. `accessdeck.exe.0.2.0.old`) until a later start removes it. To go back, close AccessDeck and run `Move-Item -Force accessdeck.exe.0.2.0.old accessdeck.exe` in its folder.
- **Several windows.** Only one AccessDeck installs at a time. A window that finds the new version already installed by another one skips the download and just restarts.
- **Scope.** Only the released single-file executable updates itself, and not in demo mode; builds run from source never do. The source is fixed in the code: release information from `api.github.com/repos/albigi/accessdeck`, downloads from `github.com/albigi/accessdeck/releases/download/` (which redirects to GitHub's download host). Requests use the system proxy with your Windows credentials.
- **Turn it off** with `"updateCheck": false` in the config, `--no-update-check`, or `ACCESSDECK_NO_UPDATE_CHECK=1`.
- **v0.1.1 and earlier** predate self-update: replace them once by hand with a newer release ([Get it](../README.md#get-it)).

