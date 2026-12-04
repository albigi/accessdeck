# Using the cockpit

[← README](../README.md)

## Keys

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

## Behaviour

- **Role state and type.** The *State* column shows **● ACTIVE** (with the time left, or *permanent*), **◐ activating… / awaiting approval**, or **○ not active**. The *Type* column distinguishes **Directory** roles (Entra ID) from **Azure** resource roles. Both tables are grouped by type.
- **Actions** (activate, deactivate, issue/delete TAP, discover) run behind a modal *Please wait* dialog. The outcome is shown in a results dialog and in the activity log (e.g. `✔ Activation: 2 of 2 succeeded.`). Background refreshes never block actions.
- **Favourites.** Roles listed in the config or given with `--role` / `--azure-role` are marked ★. AccessDeck warns about favourites you are not eligible for.
- **TAP.** A user can only have one TAP, so issuing replaces the existing one (with a confirmation if it is still valid). Issued codes are shown only in the result dialog (with *Copy*) and are never logged or stored.
- **Tracked users.** *Save to config* (**F9**) writes the tracked users to `tap.users` of the loaded config file (or the per-user config), keeping all other settings. The file is rewritten as plain JSON, so comments are lost. In demo mode it never writes the real config.
- **Refresh.** Remaining times update every 30 s, and data every 5 minutes and shortly after each change.
- **Azure sign-in.** Azure Resource Manager reuses an Azure CLI login of the same account when present, otherwise it signs in interactively. If ARM is unavailable, the cockpit continues with directory roles only.

