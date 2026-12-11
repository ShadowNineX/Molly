# Development

[Back to Molly](../README.md)

## Build and run

Build on Windows with the .NET 11 SDK selected by [global.json](../global.json).

```powershell
dotnet build Molly.slnx -p:Platform=x64
dotnet test --solution Molly.slnx -p:Platform=x64
dotnet package list --project Molly.slnx --vulnerable --include-transitive --no-restore
dotnet run --project src/Molly/Molly.csproj -p:Platform=x64
```

| Project | Purpose |
| --- | --- |
| [Molly](../src/Molly) | WinUI 3 app, profile management, and Windows credential storage |
| [Molly.Core](../src/Molly.Core) | Steam integration, mod.io client, PAK building, and deployment |
| [Molly.Core.Tests](../src/Molly.Core.Tests) | xUnit v3 tests |
| [Molly.Smoke](../src/Molly.Smoke) | Stock PAK, Blueprint, and Steam lobby verification |

Molly's external PAK workflow is inspired by Mint. It builds packages with UAssetAPI and verifies them with CUE4Parse. [Mint](https://github.com/trumank/mint) · [UAssetAPI](https://github.com/atenfyr/UAssetAPI) · [CUE4Parse](https://github.com/FabianFG/CUE4Parse)

## Continuous integration

Pushes to `main` and pull requests run the Windows build, xUnit tests, and Sonda's quality gate for changed code. The run summary shows the gate results, and the `sonda-report` artifact contains the full analysis. Dependabot checks for NuGet, .NET 11 SDK, and GitHub Actions updates weekly and opens security update pull requests as needed.

## Smoke tests and Steam verification

For UI regression checks, use a disposable profile folder. Confirm that an unreadable library blocks editing, retrying leaves its bytes unchanged, and restoring a valid copy enables **Try again** to reopen the library. Filter a profile, select visible rows, then switch profiles and check that selection and search reset. With a simulated catalog, fail a new query and verify that **Retry search** reruns it without showing the previous query’s cards.

In the disposable library, use **Manage profile** to rename and duplicate a profile. Verify that canceling deletion leaves the library and cache unchanged. Delete the duplicate, then the original, checking that another profile still has its shared dependencies and disabled mods. Deleting the final profile should leave an empty default profile. Under **Settings → Mod storage**, check that clearing an unused download updates the displayed size and preserves files still in use.

The mod.io client limits each JSON response to 16 MiB and allows 45 seconds for the body after the headers arrive. Archive downloads stream separately. The tests use simulated responses and a manual clock.

```powershell
dotnet run --project src/Molly.Smoke/Molly.Smoke.csproj -p:Platform=x64 -- "C:\path\to\FSD-WindowsNoEditor.pak" --blueprints
```

This reads the stock archive, verifies tooltip wiring, and applies and removes a generated PAK in a temporary game directory. `--blueprints` also checks the patched player controller and Asset Registry entries for new Blueprint packages. The probe prints the generated PAK's location.

```powershell
dotnet run --project src/Molly.Smoke/Molly.Smoke.csproj -p:Platform=x64 -- --inspect-steam-lobby
```

The inspector reads the server name and `Mods_s` for your current lobby. Append a numeric lobby ID to inspect a lobby that Steam makes visible to your account. The preview shows up to five mod entries and the overflow count. Set `MOLLY_MODIO_API_KEY` or `MOLLY_MODIO_OAUTH_TOKEN` in your environment to resolve names, or use the mod IDs shown by default.

On Steam build `27284476`, live checks verified a localization replacement, both Blueprint startup hooks, a 36-row Modding tab, lobby name editing, and Steam launch and stop. The stock PAK and 23 existing save files matched their original SHA-256 hashes after the checks. Friends Only tests confirmed that Steam returned the advertised Brighter Objects entry for a tagged profile and the original server name for a Verified-only profile. These tests used one Steam account.

## Package a release

Push a stable tag such as `v1.1.0` to start the [Molly release workflow](../.github/workflows/release.yml). It runs the .NET 11 tests and builds the unsigned, self-contained Windows x64 executable. A tag build uploads `Molly-win-x64.exe` to a draft and publishes it after GitHub reports the expected size and SHA-256 digest. To build without publishing, use **Actions → Molly release → Run workflow** and enter a version tag.

To run the same release build locally:

```powershell
./.github/scripts/Build-Release.ps1 -Tag v1.1.0 -OutputPath ./artifacts/release/Molly-win-x64.exe
```

The portable build checks GitHub Releases at startup and under **Settings → Molly updates**. **Update now** verifies the asset size and SHA-256 digest against the release on GitHub before replacing Molly and reopening it. If the replacement fails to start, Molly restores and reopens the previous executable. Windows may show a publisher warning because the executable is unsigned.

## Reporting a bug

Include the Molly version, Steam game build, affected mods, and the steps to reproduce the problem. [Open an issue](https://github.com/ShadowNineX/Molly/issues)
