# Changelog

Versions without a date are unreleased.

## [1.1.4] - 2026-12-27

- In narrow windows, Mods keeps names, selection counts and game controls visible. Open a mod’s … menu to remove it.
- Molly now asks before removing a single mod and shows the mod and profile names. Cancel is the default for both single and bulk removal.
- Compare profiles gives profile names more room and puts both profiles’ details below each mod in narrow windows.
- Browse mod.io shows how many mods have loaded. If loading more fails, Retry appears beside the error and leaves the results visible.
- Settings explains when to reapply lobby changes. Dialogs have consistent rounded corners, and keyboard users can scroll mod details and update notes.

## [1.1.3] - 2026-12-26

- On new installs, Molly now shows your mod.io list when you host a [MODDED] Steam lobby and looks up mod names when you browse lobbies. You can turn either option off in Settings.
- Molly still disables DRG’s built-in mod manager by default when you apply mods. Upgrades preserve your choices for all three settings, including those saved in older profiles.

## [1.1.2] - 2026-12-26

- What’s new opens inside Molly after each update. Read older releases or choose when it opens under Settings → Molly updates.
- Molly moves your Steam path, game patch and lobby preferences into app settings. Changing profiles leaves these choices alone.
- Cache cleanup keeps archives your saved profiles need, even if your latest edits fail to save.
- Molly respects the enabled version of a dependency when copying mods between profiles. You can remove a spare copy while another stays enabled.
- Update and dependency checks now follow smaller pages of mod.io results and reject inconsistent pages before caching them.
- Updated YARA-X Interop to 2.0.0 and WinApp build tools to 0.9.0.

## [1.1.1] - 2026-12-19

- If Steam replaces the patched game files, Molly can repair the patch and restart DRG once so you can load your regular saves.
- To install the startup check when upgrading from 1.1.0 or earlier, close DRG and select Apply mods once.

## [1.1.0] - 2026-12-12

- Lobby sharing and mod name lookups now run inside DRG through UE4SS. Molly installs it automatically when you apply mods with either option enabled.
- Uninstall Molly from Settings or Windows Installed apps to restore DRG and keep your profiles, downloads and saves.
- Copy Molly’s version and Git commit from Settings → Molly updates for bug reports.

## [1.0.9] - 2026-12-12

- Launch DRG now starts the game directly through Steam with your last applied profile.
- Molly keeps your in-game lobby name when restoring the modded prefix and checks for a missing prefix at startup.

## [1.0.8] - 2026-12-12

- Compare two saved profiles side by side to spot missing mods, different versions and changes in enabled status.
- Look up mod names by hovering over a server in DRG. You can share your own lobby’s mod list separately.
- Applying mods now disables DRG’s built-in mod manager by default on supported Steam builds. You can reverse the patch in Settings.
- Color-coded badges identify Verified, Approved and Sandbox mods across profiles, search results and mod details.
- Search for up to 50 exact mod IDs at once in Browse mod.io.

## [1.0.7] - 2026-12-12

- Canceling a download or encountering a locked file now leaves the previous cached archive and its checksum intact.
- Molly rejects incomplete dependency lists and invalid checksums.
- Late search results no longer overwrite newer mod details.

## [1.0.6] - 2026-12-12

- Browse now shows when a mod is already in your profile, even if it’s disabled or pinned to an older version.
- Molly groups mod.io requests and retries automatically when the service asks it to wait.
- Fixed support for Unicode file and folder names in PAKs.

## [1.0.5] - 2026-12-12

- Added a setting to disable DRG’s built-in mod manager for launches from Molly without changing your saved Steam launch options.

## [1.0.4] - 2026-12-11

- Rename, duplicate or delete profiles from the Mods page. Duplicates keep your load order, enabled mods and pinned versions.
- Check storage usage and clear unused downloads in Settings. Molly keeps files other profiles still need.

## [1.0.3] - 2026-12-11

- Search the active profile with Ctrl+F and remove several selected mods at once.
- Applying a profile with no enabled mods removes Molly’s PAK and restores DRG’s original Modding tab.
- If Molly can’t read your profiles, it pauses editing and lets you retry so your saved library stays intact.
- Retry a failed mod.io search without losing your query or filters. Update checks now use the Windows release.
- Molly checks cached local archives against their saved hashes before reusing them on import.

## [1.0.2] - 2026-12-11

- Read release notes before installing a Molly update and track the download as it runs.

## [1.0.1] - 2026-12-11

- Added the MIT license and automated checks for code and dependency changes.

## [1.0.0] - 2026-12-11

- Released Molly as a portable mod manager for the Steam edition of Deep Rock Galactic on Windows x64.
- Browse mod.io, paste Mint lists or import local PAK and ZIP files.
- Create and share profiles with their own load order, dependencies and pinned mod versions.
- Apply a profile, launch DRG through Steam and update Molly from the app.
