# AGENTS.md

AccessDeck is a .NET 10 [Terminal.Gui](https://github.com/gui-cs/Terminal.Gui) cockpit, shipped as a single-file Windows
exe, for Microsoft Entra PIM role activation (Entra ID roles via Microsoft Graph, Azure roles via ARM), Temporary
Access Passes and tenant-wide admin consent for enterprise apps. It also includes PowerShell 7 scripts that do the same without a UI.

## Start here

- Read [CODEMAP.md](CODEMAP.md) before exploring. It has the component graph, key symbols, main flows, change recipes
  and gotchas. Open the files it points to instead of scanning the tree.
- User-facing behaviour is documented in `docs/` (entry: `README.md`).

## Commands

```powershell
dotnet build AccessDeck.slnx -warnaserror       # must stay warning-free
dotnet test AccessDeck.slnx                     # xUnit v3, includes a headless UI test
dotnet run --project src/AccessDeck -- --demo   # cockpit on simulated backends, no tenant needed
pwsh .github/scripts/Test-CodeMap.ps1           # CODEMAP.md still matches the tree
```

Scripts must parse and pass PSScriptAnalyzer at Error severity (see the `scripts` job in `.github/workflows/ci.yml`).

## Rules

- Delegated permissions only. Never log, persist or put in test output any token or TAP code.
- Use `contoso.com`-style placeholders everywhere. Never commit real tenant ids or accounts. `accessdeck.json`,
  `pim-config.json` and `*.lnk` are personal files and are git-ignored.
- Every change to `IPimBackend`, `ITapBackend` or `IConsentBackend` must also update the demo backends, because `--demo` and the UI test run
  on them.
- Add focused tests to the existing files: `CoreTests.cs` for logic, `CockpitUiTests.cs` for UI flows.
- More rules are in [CONTRIBUTING.md](CONTRIBUTING.md).

## Keeping shared knowledge current

`AGENTS.md` and `CODEMAP.md` are the repo's shared memory for every agent and harness. Maintain them like code, in the
same change as the code:

- **Structure changed?** If you add, remove, rename or move a file, a public type, an interface member, a flow or a
  dependency edge, update `CODEMAP.md`.
- **Workflow changed?** If you change a command, rule or convention, update this file.
- **Learned something the hard way?** Add one line under *Gotchas* in `CODEMAP.md` for any non-obvious coupling or pitfall
  that cost you time.
- **Stay terse.** Describe purpose and relationships, not implementation details. Edit or delete stale lines rather than
  appending. No change logs, dates or session notes.
- Run `pwsh .github/scripts/Test-CodeMap.ps1` before finishing. It reports unmapped `src/` files, stale paths and key
  symbols that no longer exist. It never blocks merging: on PRs touching `src/`, the `Code map sync` workflow
  (`.github/workflows/codemap-sync.md`) fixes drift on the same branch. After editing that workflow, run
  `gh aw compile codemap-sync` and commit the `.lock.yml` with it.
