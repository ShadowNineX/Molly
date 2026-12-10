# Molly

Molly is a .NET 11 WinUI mod manager for Deep Rock Galactic on Windows Steam.
It brings mod.io search, pasted mod links, and local PAK or ZIP imports into one
ordered profile. Molly builds its own priority PAK with UAssetAPI and verifies
the result with CUE4Parse. It works with cooked assets supplied by the game and
the selected mods.

## Project layout

- `src/Molly` contains the WinUI app, profile actions, and Windows credential storage.
- `src/Molly.Core` contains mod.io access, Steam discovery, PAK integration, and deployment.
- `src/Molly.Smoke` contains the read-only stock-archive and disposable deployment check.

## Build and verify

```powershell
dotnet build Molly.slnx -p:Platform=x64
dotnet run --project src/Molly/Molly.csproj -p:Platform=x64
dotnet run --project src/Molly.Smoke/Molly.Smoke.csproj -p:Platform=x64 -- "C:\path\to\FSD-WindowsNoEditor.pak"
```

The smoke check opens the supplied stock PAK read-only and tests applying and
removing a generated PAK in a temporary game directory. Live Steam loading and
the Mint-style in-game native features remain release work.
