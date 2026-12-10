# Molly

Molly is a .NET 11 WinUI mod manager for Deep Rock Galactic on Windows Steam.
It brings mod.io search, pasted mod links, and local PAK or ZIP imports into
ordered profiles. You can switch profiles or copy and move mods between them
with their required dependencies. Select a mod.io entry and use **Change selected
mod version** to choose a different Windows release. Use **Apply mods** to install
the selected loadout. **Launch DRG** checks the applied archive and turns off
DRG's built-in modding for that Steam launch while Molly mods are installed.
When Molly mods are applied, DRG advertises the **Game Server Name** with a
`[MODDED]` prefix. The in-game field shows just the editable name and preserves
the prefix when you rename the server. Disabling Molly’s PAK removes its
prefix and keeps your latest server name. These are game settings, separate
from player saves.
Keep Molly open while hosting to report the applied profile’s mod.io entries
through Steam. DRG’s existing server-browser tooltip resolves those mod.io IDs.
Local archives have no mod.io ID for the stock tooltip to look up.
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
supplied by the game and the selected mods.

## Project layout

- `src/Molly` contains the WinUI app, profile actions, and Windows credential storage.
- `src/Molly.Core` contains mod.io access, Steam discovery, PAK integration, and deployment.
- `src/Molly.Core.Tests` contains the xUnit v3 profile and dependency tests.
- `src/Molly.Smoke` contains the read-only stock-archive and disposable deployment check.

## Build and verify

```powershell
dotnet build Molly.slnx -p:Platform=x64
dotnet test --project src/Molly.Core.Tests/Molly.Core.Tests.csproj -p:Platform=x64
dotnet run --project src/Molly/Molly.csproj -p:Platform=x64
dotnet run --project src/Molly.Smoke/Molly.Smoke.csproj -p:Platform=x64 -- "C:\path\to\FSD-WindowsNoEditor.pak"
```

The smoke check opens the supplied stock PAK read-only and tests applying and
removing a generated PAK in a temporary game directory. Add `--blueprints` after
the stock PAK path to build a Blueprint probe and verify its patched controller
and both Asset Registry entries. The optional probe leaves its generated PAK in
the smoke output directory.

Steam launched Windows build `27284476` with disposable game user directories.
The game displayed a title-screen localization replacement from a Molly-built
PAK. The Space Rig and the single-player tutorial cave each ran their matching
Blueprint initializer, which wrote a distinct probe save in its test directory.
The read-only Modding tab rendered a 36-mod profile through the last row,
including artwork from the generated PAK and DRG's fallback thumbnail.
Mint-style native behavior remains a release check.
