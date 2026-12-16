# Code map

Navigation index of AccessDeck for people and coding agents: what each component does, what it depends on, and where to
make a given change. Paths are repo-relative. Upkeep rules are in [AGENTS.md](AGENTS.md#keeping-shared-knowledge-current);
`pwsh .github/scripts/Test-CodeMap.ps1` checks that every code file under `src/` is mapped, every path named here exists
and every key symbol in the components table still exists under `src/`. The check is advisory: on a PR that touches
`src/`, the `Code map sync` agentic workflow fixes any drift by pushing to the same PR branch.

## Graph

`A ─> B` means A uses B. The .NET app and the PowerShell scripts are independent; they share only the config file format
and the Graph/ARM endpoints.

```
Program ─┬─> Options ─> AppConfig ─> AppState            (settings: CLI > ACCESSDECK_* env > accessdeck.json > defaults)
         ├─> TokenProvider ◁─ ITokenProvider ◁─ RestClient  (auth: Graph + ARM tokens, MSAL cache, Azure CLI reuse)
         ├─> PimService ─> RestClient                    (implements IPimBackend: Graph directory roles, ARM Azure roles)
         ├─> TapService ─> RestClient                    (implements ITapBackend: Graph TAP methods, user search)
         ├─> ConsentService ─> RestClient                (implements IConsentBackend: Graph admin consent grants)
         ├─> DemoPimBackend, DemoTapBackend, DemoConsentBackend (--demo: same interfaces, simulated data, no network)
         ├─> UpdateService ◁─ IUpdater                   (self-update from GitHub releases; Relaunch after the UI closes)
         └─> CockpitWindow ─┬─> IPimBackend, ITapBackend, IConsentBackend, IUpdater, AppConfig, AppState
                            └─> Dialogs                   (modal forms, results, help)
PimService, TapService, ConsentService, CockpitWindow ─> Format, Identity, JsonExtensions (shared helpers)

scripts/*.ps1 ─> scripts/AccessDeck.Common.psm1         (config lookup, Graph/ARM auth, concurrent REST engine)
```

## Components

| Path | Responsibility | Key symbols |
|---|---|---|
| `src/AccessDeck/Program.cs` | Entry point: parse options, resolve config, sign in (`/me`, identity check), probe ARM, build `CockpitContext` (real or demo, with the updater), run the UI, then relaunch into an installed update. | top-level statements, `ProbeArmAsync` |
| `src/AccessDeck/Config/Options.cs` | Command-line and `ACCESSDECK_*` env parsing from one table of option definitions; help text; version. | `Options.Parse`, `Defs`, `EnvName`, `HelpText`, `AppVersion`, `StartTab` |
| `src/AccessDeck/Config/AppConfig.cs` | `accessdeck.json` (or legacy `pim-config.json`) discovery, loading, merging options on top, saving tracked TAP users. | `AppConfig.Resolve/Find/Load/Apply/SaveTapUsers`, `RoleDefaults`, `TapDefaults`, `FavoriteRole` |
| `src/AccessDeck/Config/AppState.cs` | Per-user state folder (`%LOCALAPPDATA%\AccessDeck` or `ACCESSDECK_HOME`): tracked TAP users and App consent apps per tenant, sign-in records. Never tokens or TAP codes. | `AppState.Directory/Load/Track/Save`, `TrackedUser`, `TrackedApp` |
| `src/AccessDeck/Auth/TokenProvider.cs` | Tokens for Graph (Microsoft Graph Command Line Tools client id, so script consent is reused) and ARM (Azure CLI session first, then interactive). WAM broker, browser or device code; claims (step-up) requests; persisted `AuthenticationRecord`. | `GetTokenAsync`, `GraphScopes`, `ConsentScopes`, `UseInteractiveArm`, `ReadClaims`, `SignOut`, `AuthMode` |
| `src/AccessDeck/Http/RestClient.cs` | Graph/ARM REST: bounded concurrency, paging, 429/5xx retries with Retry-After, one automatic retry on a claims challenge, `ConsistencyLevel: eventual` on Graph advanced queries. | `RestClient.GetAsync/GetAllAsync/SendAsync`, `ClaimsChallenge` event, `ApiResponse`, `ITokenProvider`, `Api` |
| `src/AccessDeck/Http/JsonExtensions.cs` | Null-tolerant `JsonNode` path accessors used by all parsers. | `At`, `Str`, `Bool`, `Int`, `Date`, `Items`, `Strings` |
| `src/AccessDeck/Pim/PimModels.cs` | PIM domain model and the backend contract. | `IPimBackend`, `EligibleRole`, `ActiveRole`, `RoleBase.Key`, `RolePolicy`, `PimSnapshot`, `ActivationRequest`, `ActionResult` |
| `src/AccessDeck/Pim/PimService.cs` | Lists eligible/active roles (Graph `filterByCurrentUser`, ARM tenant-wide `asTarget()` with per-subscription fallback), merges and marks favourites, reads policies, activates/deactivates concurrently with duration clamping. | `LoadAsync`, `Finalize`, `LoadAzureAsync`, `LoadPoliciesAsync`, `ParsePolicy`, `ActivateAsync`, `DeactivateAsync`, `ErrorHint` |
| `src/AccessDeck/Tap/TapModels.cs` | TAP model, state machine and backend contract. | `ITapBackend`, `TapInfo.StateAt/IsStale`, `TapState`, `TapUserRow`, `TapRequest`, `TapIssueResult` |
| `src/AccessDeck/Tap/TapService.cs` | Per-user TAP list, issue (deletes the existing TAP first), delete, user search, discovery via the auth-methods registration report. | `LoadAsync`, `SearchUsersAsync`, `DiscoverAsync`, `IssueAsync`, `DeleteAsync`, `ErrorHint` |
| `src/AccessDeck/Consent/ConsentModels.cs` | App consent model and backend contract. | `IConsentBackend`, `ConsentRow`, `ServicePrincipal`, `ApiCatalog`, `ApiPermission`, `PermissionKind` |
| `src/AccessDeck/Consent/ConsentService.cs` | Tenant-wide admin consent of tracked enterprise apps: lists AllPrincipals `oauth2PermissionGrants` (delegated) and `appRoleAssignments` (application) per API, searches service principals, reads an API's permission catalog, grants (merging scopes into the existing grant) and revokes (keeping the other scopes). Never creates service principals. | `LoadAsync`, `SearchAsync`, `GetCatalogAsync`, `GrantAsync`, `RevokeAsync`, `ErrorHint` |
| `src/AccessDeck/Demo/DemoBackends.cs` | In-memory implementations with simulated latency for `--demo` and the UI test. | `DemoPimBackend`, `DemoTapBackend`, `DemoConsentBackend`, `SeedUsers`, `SeedApps`, `Latency` |
| `src/AccessDeck/Update/UpdateModels.cs` | Self-update contract and results; SemVer parsing and precedence. | `IUpdater`, `UpdateCheckResult`, `UpdateOffer`, `RestartRequest`, `UpdateException`, `SemVersion.TryParse/TryParseTag` |
| `src/AccessDeck/Update/UpdateService.cs` | Self-update from this repo's GitHub releases (compile-time constant source): throttled check cached in `update-check.json`, download with size cap and SHA-256 (asset digest or `SHA256SUMS.txt`), version-resource check, MOTW removal, in-place `File.Replace` swap keeping `<exe>.<ver>.old`, install lock, cleanup of old builds, relaunch in the same console. | `UpdateService.ForThisProcess/CheckAsync/PrepareAsync/Cleanup/Relaunch`, `ParseRelease`, `TryLock`, `ReadVersion`, `Unblock`, `Feed` |
| `src/AccessDeck/Ui/CockpitWindow.cs` | Terminal.Gui main window: PIM tab (eligible + active tables), TAP tab, App consent tab (tracked apps above the selected app's grants), activity log, F-keys dispatched per tab, tab strip, auto-refresh, update offer (Ctrl+U). Regions: layout, tables, background work, update, PIM actions, TAP actions, App consent actions. | `CockpitContext`, `RefreshPim`, `ApplySnapshot`, `ActivatePim`, `DeactivatePim`, `RefreshTap`, `IssueTap`, `DeleteTap`, `RefreshConsent`, `GrantConsent`, `RevokeConsent`, `Dispatch`, `CheckForUpdate`, `UpdateNow`, `Restart`, `RunBackground`, `RunAction`, `Ui`, `Log` |
| `src/AccessDeck/Ui/Dialogs.cs` | Modal dialogs: activation form, TAP form, search-and-pick (users, apps), permission picker, results, confirm, wait spinner (optionally Esc-cancellable), help; clipboard. | `Dialogs.Activate/IssueTap/AddUsers/AddApps/GrantPermissions/Results/TapResults/Confirm/Wait/Help`, `Pick`, `ParseHours`, `ParseStart`, `Clip` |
| `src/AccessDeck/Format.cs` | Durations, remaining time, local times. | `Format.Duration/Remaining/Local/Hours` |
| `src/AccessDeck/Identity.cs` | Expected-account check incl. B2B guest UPN form (`user_domain#EXT#@tenant`). | `Identity.Matches` |
| `src/AccessDeck/AccessDeck.csproj` | App project; single-file self-contained publish when a runtime id is given (stamps the `AccessDeck.SingleFile` marker that enables self-update); `InternalsVisibleTo` tests. | |
| `tests/AccessDeck.Tests/CoreTests.cs` | Unit tests: options/config precedence, policy parsing, scope matching, TAP state, date parsing, claims extraction, `RestClient` paging/retry/step-up, `TapService` and `ConsentService` with a fake handler, `UpdateService` check/verify/swap/cleanup. | |
| `tests/AccessDeck.Tests/CockpitUiTests.cs` | Headless end-to-end UI runs on the demo backends (activate favourites, issue TAP, grant/revoke app consent; update offer with a fake `IUpdater`) asserting on rendered screens. | |
| `tests/AccessDeck.Tests/AccessDeck.Tests.csproj` | xUnit v3 test project (also an executable). | |
| `scripts/AccessDeck.Common.psm1` | Shared script module: config discovery, Graph sign-in and token capture from the Graph SDK session, background `az` token, concurrent `HttpClient` engine with paging and retries. | `Connect-AccessDeckGraph`, `Start-/Complete-ArmTokenRequest`, `New-ApiRequest`, `Invoke-ApiRequests`, `Set-AccessDeckHttpClient` (test hook) |
| `scripts/Invoke-PimActivation.ps1` | Non-interactive activation/deactivation of configured roles in dependency-ordered concurrent rounds. | `New-WorkItem`, `Limit-Duration`, `Get-PolicyMaxDuration` |
| `scripts/New-ReusableTap.ps1` | Bulk TAP creation; replaces expired TAPs, live ones only with `-Force`. | `Test-TapStale`, `Get-UserLookupUri` |
| `scripts/Grant-AccessDeckConsent.ps1` | One-time tenant-wide admin consent for the Graph scopes (`-IncludeAppConsent` adds the App consent tab's). | |
| `scripts/Grant-AppConsent.ps1` | Grant or `-Revoke` admin consent (delegated `-Scope` / application `-AppRole`) for any existing enterprise app and API. | |

Repo plumbing: `AccessDeck.slnx` (solution), `Directory.Build.props` (version, optional git-ignored `Directory.Build.local.props`),
`Directory.Packages.props` (central package versions), `global.json` (`dotnet test` runs in Microsoft.Testing.Platform
mode), `nuget.config`, `accessdeck.schema.json` / `accessdeck.example.json`
(config schema and example; the example is loaded by a test), `.github/workflows/ci.yml` (build/test on Windows + Linux,
single-file publish smoke test, script parse + PSScriptAnalyzer, hook syntax), `.github/workflows/codemap-sync.md`
(gh-aw, non-blocking: a `drift` job runs the code map check on PRs that touch `src/`, and only on drift an agent pushes a
`CODEMAP.md` fix to the same PR branch; compiled to `.github/workflows/codemap-sync.lock.yml`, needs the
`COPILOT_GITHUB_TOKEN` secret), `.githooks/pre-commit` (opt-in, warn-only local check), `.github/workflows/release.yml`
(tag `v*` → exes, scripts zip, checksums), `docs/` (user documentation, linked from `README.md`).

## Flows

- **Startup**: `Program` → `Options.Parse` → `AppConfig.Resolve` → `TokenProvider` + `RestClient` → `GET /me` + `Identity.Matches` → `ProbeArmAsync` (ARM token `oid` must equal the Graph user, else switch to interactive or disable Azure) → `CockpitWindow`.
- **PIM refresh**: `CockpitWindow.RefreshPim` → `RunBackground` → `IPimBackend.LoadAsync` (Graph + ARM in parallel, `Finalize` dedupes and sorts) → `ApplySnapshot` keeps checks and loaded policies → `LoadPoliciesAsync` fills the Policy column later.
- **Activate**: `ActivatePim` → `Dialogs.Activate` → `RunAction` → `PimService.ActivateAsync` (policies, clamp to max, Graph POST `roleAssignmentScheduleRequests` / ARM PUT) → `LogResults` → refresh.
- **Step-up (MFA / auth context)**: failed response → `RestClient.ExtractClaims` → `ClaimsChallenge` event (logged) → `TokenProvider.GetTokenAsync(claims)` → request retried once.
- **TAP issue**: `IssueTap` → `Dialogs.IssueTap` → `TapService.IssueAsync` (delete existing, POST new) → `Dialogs.TapResults` (code shown once, copy to clipboard).
- **App consent grant**: `GrantConsent` → `Dialogs.GrantPermissions` (`GetCatalogAsync`, marks) → `Dialogs.Confirm` → `RunAction` → `ConsentService.GrantAsync` (delegated: PATCH the AllPrincipals grant with merged scopes or POST one; application: POST `appRoleAssignedTo`, skipping assigned roles) → `LogResults` → `RefreshConsent`.
- **Self-update**: `CheckForUpdate` (10 s after start, then on the 30 s tick, throttled to 6 h) → `UpdateService.CheckAsync` (`/releases/latest`) → status-bar Ctrl+U → `UpdateNow` → `Dialogs.Confirm` → `RunAction` → `PrepareAsync` (re-read release by tag, `TryLock`, download, verify, stage `<exe>.new`, `File.Replace`) → `Restart` set, window stops → `Program` → `Relaunch` (same args, `ACCESSDECK_UPDATED_FROM`, parent waits) → new process logs the update and `Cleanup` deletes old builds.

## Change recipes

- **New setting**: `Options.Defs` (+ property) → `AppConfig` property, `Load`, `Apply` → `accessdeck.schema.json` → `docs/configuration.md` → test in `CoreTests.cs`.
- **New backend operation**: interface in `PimModels.cs` / `TapModels.cs` / `ConsentModels.cs` → the matching service → `DemoBackends.cs` → `CockpitWindow` action, shortcut and `Dialogs.Help` → `docs/usage.md`.
- **New Graph scope**: `TokenProvider.GraphScopes` (or a per-call scope as in `DiscoverAsync`) → `scripts/Grant-AccessDeckConsent.ps1` → scope list and consent URL in `docs/tenant-setup.md` → the script's own scope list if a script needs it.
- **New PIM error hint**: `PimService.ErrorHint` / `TapService.ErrorHint` / `ConsentService.ErrorHint` and `Get-ErrorHint` in the matching script.

## Gotchas

- `System.Text.Json` is referenced directly to override the older version pulled in by `Terminal.Gui` via `Microsoft.Extensions.Configuration.Json`.
- xUnit v3 4.x (MTP v2) fails `dotnet test` in VSTest mode on the .NET 10 SDK, hence `global.json`; VSTest options such as `--logger` are rejected, use MTP ones (`--output detailed`, `--filter-method`).
- Graph and ARM use different casing for the same field: `afterDuration` (Graph) vs `AfterDuration` (ARM), and ARM also needs `endDateTime: null`.
- `RoleAssignmentExists` means the role is already active: report success, not failure.
- Tenant-wide ARM `asTarget()` can fail for some accounts; `LoadAzureAsync` falls back to per-subscription queries.
- UI state changes only on the UI thread: wrap them in `Ui(...)` from background work; user actions go through `RunAction` (one at a time, modal), refreshes through `RunBackground`.
- PowerShell: `-like` treats `?` as a wildcard (bad for URL matching); `ForEach-Object <Method>` honours `-WhatIf`; `ConvertFrom-Json` turns ISO strings into `DateTime`.
- Self-update: a running exe can be renamed (that's what `File.Replace` does to it) but not deleted, so the `.old` backup is removed by a later start; `File.Replace` carries the Zone.Identifier stream over, so `Unblock` runs after the swap too.
- Unknown command-line options are fatal, so the restarted process learns it was updated from the `ACCESSDECK_UPDATED_FROM` env var, not a flag; the parent stays alive (ignoring Ctrl+C) until the child exits so the console isn't handed back to the shell.
- An `oauth2PermissionGrant` PATCH replaces the whole `scope` string: merge on grant, re-read and subtract on revoke, never send only the delta.
- Graph `$search` and `$count` need `ConsistencyLevel: eventual`; `RestClient` adds it when the URI contains either, so a filter like `appOwnerOrganizationId` rides on `$count=true`.
- Terminal.Gui `ListView`: after `SetSource`, `SelectedItem` is null and Space marks nothing; set `SelectedItem = 0` when the list has rows.
- Terminal.Gui `StatusBar`: a hidden `Shortcut` still takes its width, so the update shortcut is inserted only when an update is offered (its Ctrl+U app binding also exists only then).
