# Molly

Molly is a .NET 11 WinUI mod manager for Deep Rock Galactic on Windows Steam.
It brings mod.io search, pasted mod links, and local PAK or ZIP imports into
ordered profiles. You can switch profiles or copy and move mods between them
with their required dependencies. Search the installed list or sort it by name
or enabled state. The **Load order** view is where you change which mod wins an
asset conflict.

New mod.io installs default to the current Windows release. Select a mod and use
**Change version** in its download options to pin another release, including a downgrade, or use **Mod updates**
to review available versions and select which ones to download. Use **Apply mods**
to install the selected loadout. **Launch DRG** checks the applied archive and turns off
DRG's built-in modding for that Steam launch while Molly mods are installed.
When any enabled mod lacks Verified approval, DRG advertises the **Game Server
Name** with a `[MODDED]` prefix. The in-game field shows just the editable name
and preserves the prefix when you rename the server. Applying a Verified-only
profile or disabling Molly’s PAK removes Molly’s prefix and keeps your latest
server name. Molly uses the approval category published on mod.io for this
check. These are game settings, separate from player saves.
Keep Molly open while hosting a tagged lobby to report the applied profile’s
mod.io entries through Steam. DRG’s existing server-browser tooltip resolves
those IDs. Verified-only lobbies omit the mod list. Local archives have no
mod.io ID for the stock tooltip to look up.
The in-game **Modding** tab shows the applied profile in DRG's original
scrollable row style, with thumbnails, source labels, and available versions.
Molly caches artwork when you add a mod.io mod or pick a version. Local
archives and mods without cached artwork use a stock thumbnail. Manage the
loadout in Molly and restart DRG after applying changes.
**Disable Molly mods** restores the original Modding tab and subsequent Molly
launches use your Steam launch options. Steam's Safe Mode keeps built-in modding
off independently. **Launch DRG** switches to
**Stop game** while the game is running and requests a normal close when clicked.
Molly builds its own priority PAK with
UAssetAPI and verifies the result with CUE4Parse. It works with cooked assets
supplied by the game and the selected mods. New mod assets use the stock
capitalization of any existing parent directories.

## Share mods and profiles

Open **Profile files** next to **New profile**.

- **Profile** exports a JSON snapshot with the profile name, saved load order,
  enabled state, pinned mod.io releases, and dependency references. Importing it
  creates a new profile.
- **Mod list** exports ordered text references. Importing appends new entries to
  the current profile and keeps the existing entries and their order. Plain DRG
  mod.io links use the current release. Mint links with an explicit file pin
  preserve that selection.

Both formats refer to local PAK and ZIP files by filename and, when available, a
content hash. Molly reuses matching local cache entries or asks for the archive.

## Browse mod.io

Browse prompts for an API key before loading the live mod.io catalog. Molly
validates the key and resumes the search that opened the prompt. You can also
use a read-only OAuth token from Settings. The grid fits the window, starts
with the most downloaded mods, and supports other sorts and DRG approval
filters. More results load as you scroll. Cards show the author, download count,
popularity rank, and percentage of positive ratings when mod.io supplies them.
Select a card to read the description and browse its screenshots and media links,
or select **Download** to add the latest Windows version directly to your profile.

If a download requires OAuth, Molly saves the mod selection and the versions
it has resolved. Add the token and select **Apply mods** to finish downloading
the loadout and its missing dependencies.

Molly downloads up to three mods at once and retries interrupted or corrupt
transfers. It waits and retries when mod.io rate-limits a request. Apply checks
cached archives and fetches damaged mod.io files again. If a pinned download
still fails, **Retry download** appears on its mod row. In Browse, the same
action replaces **Download** on the failed card and retries the selected file.

## App updates

Signed installations check [Molly’s GitHub Releases](https://github.com/ShadowNineX/Molly/releases)
at startup. You can also check from **Settings → Molly updates**. **Update now**
downloads and verifies the MSIX, stages it through Windows, and requests a Molly
restart. Windows can finish registration when Molly reopens.

For a release, match a GitHub tag such as `v1.1.0` to the MSIX manifest version
`1.1.0.0`. Publish `Molly-win-x64.msix` as a stable release asset with GitHub’s
SHA-256 digest. The asset must be a signed, self-contained MSIX with the same
package name and signing publisher as the installed release. Sign with a
certificate already trusted by the target Windows installation.

Build the unsigned x64 release package locally with WinApp CLI before signing.

```powershell
$packageDir = Join-Path (Get-Location) 'artifacts/release-verification'
New-Item -ItemType Directory -Force -Path $packageDir | Out-Null
winapp package ./src/Molly/Molly.csproj -c Release --arch x64 --self-contained --property SelfContained=true --no-sign --output (Join-Path $packageDir 'Molly-win-x64.msix')
```

## Project layout

- `src/Molly` contains the WinUI navigation shell, separate Mods, Browse, and Settings views, and Windows credential storage.
- `src/Molly.Core` contains mod.io access, Steam discovery, PAK integration, and deployment.
- `src/Molly.Core.Tests` contains xUnit v3 tests for profiles, mod.io, Steam launch arguments, and PAK deployment recovery.
- `src/Molly.Smoke` contains the read-only stock-archive and disposable deployment check.

## Build and verify

```powershell
dotnet build Molly.slnx -p:Platform=x64
dotnet test --project src/Molly.Core.Tests/Molly.Core.Tests.csproj -p:Platform=x64
dotnet run --project src/Molly/Molly.csproj -p:Platform=x64
dotnet run --project src/Molly.Smoke/Molly.Smoke.csproj -p:Platform=x64 -- "C:\path\to\FSD-WindowsNoEditor.pak"
```

The smoke check opens the supplied stock PAK read-only, checks the native
tooltip's Blueprint wiring, and tests applying and removing a generated PAK in
a temporary game directory. It verifies the Steam report uses the enabled mod.io
entries from the deployed PAK. Add `--blueprints` after the stock PAK path to build
a Blueprint probe and verify its patched controller and both Asset Registry
entries. The optional probe leaves its generated PAK in the smoke output
directory.

Steam launched Windows build `27284476` with disposable game user directories.
The game displayed a title-screen localization replacement from a Molly-built
PAK. The Space Rig and the single-player tutorial cave each ran their matching
Blueprint initializer, which wrote a distinct probe save in its test directory.
The read-only Modding tab rendered a 36-mod profile through the last row,
including artwork from the generated PAK and DRG's fallback thumbnail.
Unit tests cover lobby ownership checks and publication to Steam's mod-list
field. The stock-asset smoke test checks how DRG uses that field to populate
the server tooltip.

A second run on build `27284476` mounted a Molly-built PAK from the disposable
user directory, rendered the Modding tab, ran the cave initializer, and saved
the edited server name with its `[MODDED]` prefix. Molly detected and stopped
the Steam game. The stock PAK and 23 existing save files matched their
before-run SHA-256 checksums.

### Inspect a Steam lobby

```powershell
dotnet run --project src/Molly.Smoke/Molly.Smoke.csproj -p:Platform=x64 -- --inspect-steam-lobby
```

The inspector uses your current DRG lobby. Append a numeric Steam lobby ID to
inspect a specific lobby that Steam makes visible to your account. It reads
the server name and `Mods_s` even when your account hasn't joined the lobby. The
preview shows the first five entries and any additional count, matching one
group in DRG's native tooltip for a viewer without the listed mods. Set
`MOLLY_MODIO_API_KEY` or `MOLLY_MODIO_OAUTH_TOKEN` in the environment to
resolve display names. The inspector otherwise shows mod.io IDs.

On Steam build `27284476`, Molly published Brighter Objects 2.0 to an isolated
Friends Only lobby. A separate inspector process read back the mod ID, version,
and category through the same Steam account. The stock tooltip's native query
includes informational category 3. Its widget groups entries by the viewer's
installed mods, looks up mod.io names, and displays up to five entries per group.
In a second Friends Only test, the inspector read back the original, untagged
server name with a Verified-only PAK applied. After removing that PAK, the stock
PAK and 23 existing save files matched their original hashes. The smoke check
also verifies that Verified-only profiles omit the Steam mod list.
