# Building from source

[← README](../README.md)

```powershell
git clone https://github.com/albigi/accessdeck && cd accessdeck
dotnet build AccessDeck.slnx
dotnet test AccessDeck.slnx
dotnet run --project src/AccessDeck -- --demo
dotnet publish src/AccessDeck -c Release -r win-arm64 -o dist   # or win-x64: one self-contained dist\accessdeck.exe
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
- Publishing for a runtime identifier produces a single, self-contained, compressed `accessdeck.exe` (about 40 MB): no .NET runtime, no other files. Native libraries (the WAM broker) are extracted to a per-user temp folder on first run.
- **CI** (`.github/workflows/ci.yml`) builds and tests on Windows and Linux, publishes and smoke-tests the single-file Windows binary, and parses and lints the scripts with PSScriptAnalyzer. `.github/workflows/codemap.yml` checks that [CODEMAP.md](../CODEMAP.md) is current whenever `src/` changes, and the *Code map sync* agentic workflow (`codemap-sync.md`, compiled with `gh aw compile`) opens a PR to fix drift after pushes to `main`. It needs a `COPILOT_GITHUB_TOKEN` repository secret.

## Releasing

Versions are [semantic](https://semver.org) and come from git tags:

```powershell
git tag v0.2.0          # or v0.2.0-beta.1 for a pre-release
git push origin v0.2.0
```

`.github/workflows/release.yml` runs the tests, publishes `win-x64` and `win-arm64` with that version stamped in (`accessdeck --version`), and creates the GitHub release with:

| Asset | Contents |
|---|---|
| `accessdeck-win-x64.exe`, `accessdeck-win-arm64.exe` | The portable cockpit. |
| `accessdeck-scripts.zip` | PowerShell scripts, example config and schema. |
| `SHA256SUMS.txt` | Checksums of the assets above. |

Asset names carry no version, so each release has stable download URLs: `releases/download/v0.2.0/accessdeck-win-x64.exe` pins a version and `releases/latest/download/accessdeck-win-x64.exe` follows the latest one. Tags containing `-` are published as pre-releases (never "latest").

