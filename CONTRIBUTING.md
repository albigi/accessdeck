# Contributing to AccessDeck

Issues and pull requests are welcome.

## Development

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download) and PowerShell 7.
2. `dotnet build AccessDeck.slnx` and `dotnet test AccessDeck.slnx`. Behind a corporate NuGet feed, see [docs/building.md](docs/building.md).
3. Use `dotnet run --project src/AccessDeck -- --demo` to exercise the UI without a tenant. The demo backends live in `src/AccessDeck/Demo`.

## Layout

| Path | Contents |
|---|---|
| `src/AccessDeck/Config` | Command-line/environment options (`Options.cs`), config file loading and merging (`AppConfig.cs`), local state |
| `src/AccessDeck/Auth` | Sign-in (WAM broker, browser, device code), Azure CLI reuse, claims challenges |
| `src/AccessDeck/Pim`, `src/AccessDeck/Tap` | Microsoft Graph and Azure Resource Manager calls |
| `src/AccessDeck/Ui` | Terminal.Gui cockpit and dialogs |
| `tests/AccessDeck.Tests` | xUnit v3 tests, including a headless UI test of the demo cockpit |
| `scripts` | PowerShell 7 scripts and their shared module |

## Guidelines

- Keep changes focused and add tests for new behaviour. `dotnet build -warnaserror` must stay clean.
- New settings should work in all three places: config file key, `ACCESSDECK_*` environment variable and command-line option (see `Options.cs`, `AppConfig.Apply`), and be documented in [docs/configuration.md](docs/configuration.md) and `accessdeck.schema.json`.
- Never log tokens or TAP codes. Use `contoso.com`-style placeholders in tests, examples and screenshots; never real tenant ids or accounts.
- Scripts must parse and pass PSScriptAnalyzer (Error severity) as run in CI.
