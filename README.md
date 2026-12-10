# Molly

Molly is a .NET 11 WinUI mod manager for Deep Rock Galactic on Windows Steam.
It brings mod.io search, pasted mod links, and local PAK or ZIP imports into
ordered profiles. You can switch profiles or copy and move mods between them
with their required dependencies. Select a mod.io entry and use **Change selected
mod version** to choose a different Windows release. Use **Apply mods** to install
the selected loadout. **Launch DRG** switches to **Stop game** while the game is running and
requests a normal close when clicked. Molly builds its own priority PAK with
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
removing a generated PAK in a temporary game directory. Steam launched Windows
build `27284476` with a disposable game user directory. The game displayed a
title-screen localization replacement from a Molly-built PAK in that directory.
Blueprint startup in a Steam session and Mint-style native behavior remain
release checks.
