# Development

[Back to Molly](../README.md)

## Build and run

Build on Windows with the .NET 11 SDK.

```powershell
dotnet build Molly.slnx -p:Platform=x64
dotnet test --solution Molly.slnx -p:Platform=x64
dotnet run --project src/Molly/Molly.csproj -p:Platform=x64
```

| Project | Purpose |
| --- | --- |
| [Molly](../src/Molly) | WinUI 3 app, profile management, and Windows credential storage |
| [Molly.Core](../src/Molly.Core) | Steam integration, mod.io client, PAK building, and deployment |
| [Molly.Core.Tests](../src/Molly.Core.Tests) | xUnit v3 tests |
| [Molly.Smoke](../src/Molly.Smoke) | Stock PAK, Blueprint, and Steam lobby verification |

Molly's external PAK workflow is inspired by Mint. It builds packages with UAssetAPI and verifies them with CUE4Parse. [Mint](https://github.com/trumank/mint) · [UAssetAPI](https://github.com/atenfyr/UAssetAPI) · [CUE4Parse](https://github.com/FabianFG/CUE4Parse)

## Smoke tests and Steam verification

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

Push a stable tag such as `v1.1.0` to start the [Molly release workflow](../.github/workflows/release.yml). It runs the .NET 11 tests, builds the self-contained x64 MSIX with manifest version `1.1.0.0`, and uploads the package as an Actions artifact. To try the same build without publishing, use **Actions → Molly release → Run workflow** and enter a version tag.

To publish from CI, set the repository Actions variable `MOLLY_RELEASE_PUBLISHER` to the certificate's exact subject and set the Actions secrets `MOLLY_SIGNING_PFX_BASE64` and `MOLLY_SIGNING_PFX_PASSWORD`. Use a signing certificate trusted by target devices and keep the publisher consistent across upgrades. A signed tag build verifies the Windows signature, uploads `Molly-win-x64.msix` to a draft, and publishes it as latest after GitHub reports the matching size and SHA-256 digest. Without signing credentials, the workflow uploads an unsigned artifact only.

Use the WinApp CLI to produce a self-contained x64 MSIX. [WinApp CLI setup](../AGENTS.md#use-the-winapp-cli)

```powershell
$packageDir = Join-Path (Get-Location) 'artifacts/release-verification'
New-Item -ItemType Directory -Force -Path $packageDir | Out-Null
winapp package ./src/Molly/Molly.csproj -c Release --arch x64 --self-contained --property SelfContained=true --no-sign --output (Join-Path $packageDir 'Molly-win-x64.msix')
```

Sign `Molly-win-x64.msix` with a certificate trusted by the target installation. Keep the package name and signing publisher consistent across upgrades. Match the GitHub tag to the MSIX manifest version, such as `v1.1.0` for `1.1.0.0`, and upload the signed package as a stable release asset with a GitHub SHA-256 digest.

Signed installations check GitHub Releases at startup and under **Settings → Molly updates**. **Update now** verifies the downloaded MSIX and asks Windows to install it and reopen the new version. The updater reads public release assets.

## Reporting a bug

Include the Molly version, Steam game build, affected mods, and the steps to reproduce the problem. [Open an issue](https://github.com/ShadowNineX/Molly/issues)
