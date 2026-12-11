<p align="center">
  <img src="src/Molly/Assets/Square150x150Logo.scale-200.png" width="104" alt="Molly app icon">
</p>

<h1 align="center">Molly</h1>

<p align="center">A Windows mod manager for the Steam edition of <strong>Deep Rock Galactic</strong>.</p>

<p align="center">
  <a href="#getting-started">Getting started</a> ·
  <a href="#multiplayer">Multiplayer</a> ·
  <a href="#development">Development</a> ·
  <a href="https://github.com/ShadowNineX/Molly/releases">Releases</a>
</p>

## Features

- Browse mod.io by popularity or approval category, preview screenshots, and install from the catalog or a pasted link.
- Import local PAKs and ZIPs containing a PAK. Molly resolves mod.io dependencies, validates cached archives, and retries interrupted downloads.
- Switch between profiles, copy or move mods with their dependencies, and set which mod wins a file conflict in **Load order**.
- Install the latest Windows mod file by default, pin a specific version, or review updates before applying them.
- Apply a profile and launch through Steam. Molly builds a separate priority PAK and preserves the stock game archive.

## Getting started

Molly targets the Steam edition of Deep Rock Galactic on Windows x64. The first signed installer is pending. To try the current version, [build from source](#development).

1. Open Molly with DRG closed. If Molly does not detect Steam automatically, select `FSD-WindowsNoEditor.pak` under **Settings → Steam installation**.
2. Select **New profile**, then add mods from **Browse mod.io**, a pasted mod.io link, or **Import PAK / ZIP**.
3. Enable the mods you want. Use **Load order** to set priority and **Change version** when you need a specific mod.io file.
4. Select **Apply mods**, then **Launch DRG**. Steam starts the game with the applied profile. **Stop game** requests a normal close.

Browse and search accept a mod.io API key or a read-only OAuth token. Some downloads require OAuth. Molly saves the selected versions so you can add a token in **Settings** and finish with **Apply mods**. Local imports work without mod.io credentials.

When Molly launches DRG with an applied profile, the built-in mod manager is disabled for that Steam launch. The in-game **Modding** tab shows the applied profile and its thumbnails. Make changes in Molly with the game closed. **Disable Molly mods** removes the managed PAK and restores the original Modding tab.

### Share mods and profiles

Open **Profile files** next to **New profile**.

| Format | What it contains | What importing does |
| --- | --- | --- |
| Profile | Name, load order, enabled state, pinned versions, and dependency references | Creates a new profile |
| Mod list | Ordered links and archive references | Appends new mods to the current profile |

Plain mod.io links resolve to the current Windows release. Mint links with an explicit file pin keep that selection. Both formats reference local archives by filename and, when available, a content hash. Molly reuses matching cached files or asks you to locate them.

## Multiplayer

An enabled mod without Verified approval adds `[MODDED]` to the advertised server name. Your lobby name remains editable in DRG, and Molly preserves the prefix when you rename it. A Verified-only profile leaves the lobby name untagged and omits the mod list.

Keep Molly open while hosting to advertise the applied profile’s mod.io entries in DRG’s server-browser tooltip. The list is informational. Guests install any required client mods themselves. Local PAKs have no mod.io ID for the stock tooltip to resolve.

## Development

Build on Windows with the .NET 11 SDK.

```powershell
dotnet build Molly.slnx -p:Platform=x64
dotnet test --solution Molly.slnx -p:Platform=x64
dotnet run --project src/Molly/Molly.csproj -p:Platform=x64
```

| Project | Purpose |
| --- | --- |
| [Molly](src/Molly) | WinUI 3 app, profile management, and Windows credential storage |
| [Molly.Core](src/Molly.Core) | Steam integration, mod.io client, PAK building, and deployment |
| [Molly.Core.Tests](src/Molly.Core.Tests) | xUnit v3 tests |
| [Molly.Smoke](src/Molly.Smoke) | Stock PAK, Blueprint, and Steam lobby verification |

Molly's external PAK workflow is inspired by Mint. It builds packages with UAssetAPI and verifies them with CUE4Parse. [Mint](https://github.com/trumank/mint) · [UAssetAPI](https://github.com/atenfyr/UAssetAPI) · [CUE4Parse](https://github.com/FabianFG/CUE4Parse)

<details>
<summary>Smoke tests and Steam verification</summary>

```powershell
dotnet run --project src/Molly.Smoke/Molly.Smoke.csproj -p:Platform=x64 -- "C:\path\to\FSD-WindowsNoEditor.pak" --blueprints
```

This reads the stock archive, verifies tooltip wiring, and applies and removes a generated PAK in a temporary game directory. `--blueprints` also checks the patched player controller and Asset Registry entries for new Blueprint packages. The probe prints the generated PAK's location.

```powershell
dotnet run --project src/Molly.Smoke/Molly.Smoke.csproj -p:Platform=x64 -- --inspect-steam-lobby
```

The inspector reads the server name and `Mods_s` for your current lobby. Append a numeric lobby ID to inspect a lobby that Steam makes visible to your account. The preview shows five mod entries and the overflow count. Set `MOLLY_MODIO_API_KEY` or `MOLLY_MODIO_OAUTH_TOKEN` in your environment to resolve names, or use the mod IDs shown by default.

On Steam build `27284476`, live checks verified a localization replacement, both Blueprint startup hooks, a 36-row Modding tab, lobby name editing, and Steam launch and stop. The stock PAK and 23 existing save files matched their original SHA-256 hashes after the checks. Friends Only tests confirmed that Steam returned the advertised Brighter Objects entry for a tagged profile and the original server name for a Verified-only profile. These tests used one Steam account.

</details>

<details>
<summary>Package a release</summary>

Use the WinApp CLI to produce a self-contained x64 MSIX. [WinApp CLI setup](AGENTS.md#use-the-winapp-cli)

```powershell
$packageDir = Join-Path (Get-Location) 'artifacts/release-verification'
New-Item -ItemType Directory -Force -Path $packageDir | Out-Null
winapp package ./src/Molly/Molly.csproj -c Release --arch x64 --self-contained --property SelfContained=true --no-sign --output (Join-Path $packageDir 'Molly-win-x64.msix')
```

Sign `Molly-win-x64.msix` with a certificate trusted by the target installation. Keep the package name and signing publisher consistent across upgrades. Match the GitHub tag to the MSIX manifest version, such as `v1.1.0` for `1.1.0.0`, and upload the signed package as a stable release asset with a GitHub SHA-256 digest.

Signed installations check GitHub Releases at startup and under **Settings → Molly updates**. **Update now** verifies the downloaded MSIX, stages it through Windows, and restarts Molly. The updater reads public release assets.

</details>

## Feedback

For a bug report, include the Molly version, Steam game build, affected mods, and the steps to reproduce it. [Open an issue](https://github.com/ShadowNineX/Molly/issues)
