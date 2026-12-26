<p align="center">
  <img src="src/Molly/Assets/Square150x150Logo.scale-200.png" width="96" alt="Molly app icon">
</p>

<h1 align="center">Molly</h1>

<p align="center">
  <strong>Mod manager for Deep Rock Galactic</strong><br>
  Windows x64 · Steam
</p>

<p align="center">
  <a href="https://github.com/ShadowNineX/Molly/releases">Releases</a> ·
  <a href="CHANGELOG.md">Changelog</a> ·
  <a href="docs/user-guide.md">User guide</a> ·
  <a href="docs/development.md">Build from source</a> ·
  <a href="https://github.com/ShadowNineX/Molly/issues">Issues</a> ·
  <a href="LICENSE">MIT license</a>
</p>

## Features

- Browse mod.io and import local PAK or ZIP mods.
- Create, duplicate, rename, delete, and share profiles with their own load order.
- Compare two profiles side by side and see missing mods, version differences, and enabled states.
- See color-coded Verified, Approved, and Sandbox labels for mod.io mods.
- See cache usage and clear unused mod downloads.
- Resolve dependencies and pin mod versions.
- Apply a profile, close Molly, and play from Steam. Optionally show your mod list in the server browser.
- Disable DRG’s built-in mod manager with a [reversible game patch](docs/user-guide.md#drgs-built-in-mod-manager). Enabled by default for applied profiles on supported Steam builds.

## Screenshots

![Molly Mods page showing a populated profile and a mod dependency](docs/screenshots/mods.png)

![Molly Browse mod.io page showing popular Deep Rock Galactic mods](docs/screenshots/browse-mods.png)

## Installation

Download `Molly-win-x64.exe` from [GitHub Releases](https://github.com/ShadowNineX/Molly/releases/latest) and run it from a folder you can write to. The executable is unsigned, so Windows may show a publisher warning.

To [uninstall Molly](docs/user-guide.md#uninstall-molly) and restore DRG, close the game and use **Settings → Uninstall Molly** or **Installed apps** in Windows. Deleting the launcher yourself skips game cleanup.
