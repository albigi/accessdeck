# Contributing to AccessDeck

Issues and pull requests are welcome.

## Development

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download) and PowerShell 7.
2. `dotnet build AccessDeck.slnx` and `dotnet test AccessDeck.slnx`. Behind a corporate NuGet feed, see [docs/building.md](docs/building.md).
3. Use `dotnet run --project src/AccessDeck -- --demo` to exercise the UI without a tenant. The demo backends live in `src/AccessDeck/Demo`.

## Layout

[CODEMAP.md](CODEMAP.md) maps every component, its dependencies, the main flows and change recipes. When you add, move, rename or remove a file under `src/`, update it in the same change. `pwsh .github/scripts/Test-CodeMap.ps1` reports unmapped `src/` files, stale paths and missing key symbols. The check never blocks: run `git config core.hooksPath .githooks` for a warn-only pre-commit reminder, and on PRs that touch `src/` the *Code map sync* agentic workflow pushes any needed `CODEMAP.md` fix to the PR branch. [AGENTS.md](AGENTS.md) holds the working rules for coding agents.

## Guidelines

- Keep changes focused and add tests for new behaviour. `dotnet build -warnaserror` must stay clean.
- New settings should work in all three places: config file key, `ACCESSDECK_*` environment variable and command-line option (see `Options.cs`, `AppConfig.Apply`), and be documented in [docs/configuration.md](docs/configuration.md) and `accessdeck.schema.json`.
- Never log tokens or TAP codes. Use `contoso.com`-style placeholders in tests, examples and screenshots; never real tenant ids or accounts.
- Scripts must parse and pass PSScriptAnalyzer (Error severity) as run in CI.
