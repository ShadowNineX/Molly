# Using Molly

[Back to Molly](../README.md)

## Getting started

Molly targets the Steam edition of Deep Rock Galactic on Windows x64.

1. Open Molly with DRG closed. If Molly does not detect Steam automatically, select `FSD-WindowsNoEditor.pak` under **Settings → Steam installation**.
2. Select **New profile**, then open **Add mods** to browse mod.io, paste links, or import a PAK or ZIP.
3. Enable the mods you want. Check **Requires** for dependencies. Right-click a mod or open its **…** menu to change its version or priority. Reordering is available in **Load order** with the search cleared.
4. Select **Apply mods**, then **Launch DRG**. Steam starts the game with the applied profile. **Stop game** requests a normal close.

On **Mods**, press **Ctrl+F** to search the current profile and **Esc** in the search box to clear the filter. **Select visible** selects only matching rows. Switching profiles clears the filter and selection.

## Recover a profile library

If Molly can’t load your profiles, it pauses editing and shows the profile folder. Close any program locking the file and select **Try again**. If the file is damaged, copy it somewhere safe before repairing it or restoring a backup. Molly reads `profiles.json` first and only uses the older `profile.json` when `profiles.json` is missing.

## mod.io credentials

Browse and search accept a mod.io API key or a read-only OAuth token. Some downloads require OAuth. Molly saves the selected versions so you can add a token in **Settings** and finish with **Apply mods**. Local imports work without mod.io credentials.

If a search fails, **Retry search** keeps your query and filters. When mod.io publishes different releases for each platform, Molly uses the Windows file ID for update checks.

## Share mods and profiles

Open **Profile files** next to **New profile**.

| Format | What it contains | What importing does |
| --- | --- | --- |
| Profile | Name, load order, enabled state, pinned versions, and dependency references | Creates a new profile |
| Mod list | Ordered links and archive references | Appends new mods to the current profile |

To import a Mint list, select the destination profile and paste the list into **Add mods**, one link per line. Then select **Add links**. You can also import a UTF-8 `.txt` list through **Profile files → Import mod list into this profile…**. Keep the `#modId` suffix to select the current Windows release, or `#modId/fileId` to select a specific release.

Both Molly formats reference local archives by filename and, when available, a content hash. Molly verifies the SHA-256 hash before reusing a matching local archive. If a cached copy is missing or damaged, choose the original PAK or ZIP when prompted.

## The in-game Modding tab

When Molly launches DRG with an applied profile, the built-in mod manager is disabled for that Steam launch. The in-game **Modding** tab shows the applied profile and its thumbnails. Make changes in Molly with the game closed. Use the trash button to remove one mod from the profile, or check rows and choose **Remove selected**. Applying a profile with no enabled mods removes Molly’s PAK and restores the original Modding tab. **Disable Molly mods** does the same while keeping your profile selections.

## Multiplayer

An enabled mod without Verified approval adds `[MODDED]` to the advertised server name. Your lobby name remains editable in DRG, and Molly preserves the prefix when you rename it. A Verified-only profile leaves the lobby name untagged and omits the mod list.

Keep Molly open while hosting to advertise the applied profile’s mod.io entries in DRG’s server-browser tooltip. The list is informational. Guests install any required client mods themselves. Local PAKs have no mod.io ID for the stock tooltip to resolve.
