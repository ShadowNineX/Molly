# Using Molly

[Back to Molly](../README.md)

## Getting started

Molly targets the Steam edition of Deep Rock Galactic on Windows x64.

1. Open Molly with DRG closed. If Molly does not detect Steam automatically, select `FSD-WindowsNoEditor.pak` under **Settings → Steam installation**.
2. Select **New profile**, then open **Add mods** to browse mod.io, paste links, or import a PAK or ZIP.
3. Enable the mods you want. Check **Requires** for dependencies. Right-click a mod or open its **…** menu to change its version or priority. Reordering is available in **Load order** with the search cleared.
4. Select **Apply mods**. You can close Molly and press **Play** in Steam, or use **Launch DRG** in Molly. Both start DRG through Steam with the last applied profile. **Launch DRG** leaves your mods, lobby name and game files untouched. **Stop game** requests a normal close.

On **Mods**, press **Ctrl+F** to search the current profile and **Esc** in the search box to clear the filter. **Select visible** selects only matching rows. Switching profiles clears the filter and selection.

The category badge uses blue for **Verified**, green for **Approved**, and yellow for **Sandbox**. Molly shows these labels on the Mods page, in Browse, and in mod details. A local archive or a mod without a known category has no badge.

## Manage profiles

On **Mods**, select a profile and open **Manage profile**.

- **Rename profile** changes the name without changing the mod list.
- **Duplicate profile** creates and selects an independent copy with the same load order, enabled mods, pinned versions, and dependencies. You can edit the suggested name before saving.
- **Compare profiles** shows two saved profiles side by side without changing the active profile or applying anything to DRG.
- **Delete profile** asks for confirmation. Molly selects a neighboring profile or creates an empty default if you delete the last one.

After saving the deletion, Molly removes that profile’s unused cached archives, checksums, and thumbnails. It keeps files needed by other profiles, including disabled mods and shared dependencies. Your original imports stay where they are. Exported profiles contain references, so keep the original files for future imports.

Renaming or deleting a profile leaves the mods already applied to DRG in place. Select **Apply mods** to replace them or **Disable Molly mods** to remove them.

### Compare profiles

Open **Mods → Manage profile → Compare profiles** and choose a profile above each column. Each column shows how many mods the profile contains and how many it lacks compared with the other profile. Selecting the profile already in the opposite column swaps the two sides.

**Differences** shows missing mods, different versions, and enabled or disabled changes. Use **Only in** to list mods unique to either profile, **In both** to see shared mods, or **All mods** for the complete list. Search matches names in either profile. Disabled mods count as present.

Comparison works offline. Molly matches mod.io entries by mod ID and compares their pinned file IDs when available. It matches local imports by their cached content hash or, for older imports, by archive path. Load order is ignored.

## Keep mod storage small

Open **Settings → Mod storage** to see how much space Molly uses and how much you can reclaim. **Clear unused files** asks for confirmation before removing unused downloads, cached copies of local imports, checksums, and thumbnails. If a file is locked, close the app using it and try again.

When you remove or update a mod, Molly drops the old cached version once no profile needs it. When a profile’s archive list changes, Molly also checks for abandoned mod.io downloads and partial files older than 24 hours. If dependencies are unresolved, Molly keeps potentially needed downloads during this wider cleanup. Fresh partial downloads, unrelated files, and original imports stay in place.

## Recover a profile library

If Molly can’t load your profiles, it pauses editing and shows the profile folder. Close any program locking the file and select **Try again**. If the file is damaged, copy it somewhere safe before repairing it or restoring a backup. Molly reads `profiles.json` first and only uses the older `profile.json` when `profiles.json` is missing.

## mod.io credentials

Browse and search accept a mod.io API key or a read-only OAuth token. Some downloads require OAuth. Molly saves the selected versions so you can add a token in **Settings** and finish with **Apply mods**. Local imports work without mod.io credentials.

To look up a numeric mod ID, type `id:123` in **Browse mod.io**. Paste up to 50 IDs at once, such as `id:123,456`. Use **All** approval categories to see every available match. Searching does not add mods to your profile.

**In profile** means the active profile already contains the mod, even if it is disabled or pinned to an older version. Manage it on the **Mods** page. Switch to another profile to add the same mod there. Molly reuses matching cached files and keeps each profile’s enabled state separate.

Molly groups requests and briefly reuses recent search results to stay within [mod.io’s request limits](https://docs.mod.io/restapi/rate-limiting/). If mod.io asks Molly to wait, a retry happens automatically. A limit on a specific endpoint still allows other endpoints to work.

If a search fails, **Retry search** keeps your query and filters. When mod.io publishes different releases for each platform, Molly uses the Windows file ID for update checks.

## Share mods and profiles

Open **Manage profile** next to the profile selector.

| Format | What it contains | What importing does |
| --- | --- | --- |
| Profile | Name, load order, enabled state, pinned versions, and dependency references | Creates a new profile |
| Mod list | Ordered links and archive references | Appends new mods to the current profile |

To import a Mint list, select the destination profile and paste the list into **Add mods**, one link per line. Then select **Add links**. You can also import a UTF-8 `.txt` list through **Manage profile → Import mod list into this profile…**. Keep the `#modId` suffix to select the current Windows release, or `#modId/fileId` to select a specific release.

Both Molly formats reference local archives by filename and, when available, a content hash. Molly verifies the SHA-256 hash before reusing a matching local archive. If a cached copy is missing or damaged, choose the original PAK or ZIP when prompted.

## DRG’s built-in mod manager

**Apply mods** disables DRG’s built-in mod manager by default. Molly backs up the supported Steam executable and changes the game’s mod manager startup check. The **Game patched** check mark beside the applied profile confirms the change. Close Molly and launch directly from Steam. Molly never adds a launch flag or changes Steam’s saved options.

**After Steam updates or verifies DRG**, open Molly once with the game closed. If your profile is still applied, Molly checks the new executable and reapplies the patch when it finds exactly one compatible startup check. The scanner runs inside Molly. You can close Molly as soon as **Game patched** appears.

If Molly cannot verify the check, it leaves the executable alone. To apply mods without the patch, turn off **Settings → Disable DRG’s built-in mod manager**. This choice applies across profiles.

Turning the switch off, selecting **Disable Molly mods**, or applying a profile with no enabled mods restores the original executable. Disable Molly mods before uninstalling Molly. If the backup is missing or damaged, verify DRG’s game files in Steam. This feature leaves your mod.io subscriptions and saved games alone.

## The in-game Modding tab

The in-game **Modding** tab shows the applied profile and its thumbnails. Make changes in Molly with the game closed. Use the trash button to remove one mod from the profile, or check rows and choose **Remove selected**. Applying a profile with no enabled mods removes Molly’s PAK and restores the original Modding tab. **Disable Molly mods** does the same while keeping your profile selections.

## Multiplayer

### See other players’ mods

With DRG closed, save your mod.io connection in **Settings**, enable **Look up lobby mod names**, and select **Apply mods**. Close Molly and launch DRG directly from Steam. Hover over a modded lobby to see the names. This works independently of sharing your own list, including with a Verified-only profile.

When DRG can’t resolve a name, its tooltip shows the host’s ID while the game-started helper asks mod.io for the title. The helper batches numeric IDs and reuses up to 256 replies for the running game. It sends no player or lobby identifiers, downloads no mods and makes no subscription changes. Private, unavailable or timed-out entries can still show an ID.

The helper uses a dedicated `MollyLobby` subfolder in the standard Steam `FSD/Saved/SaveGames` directory for temporary requests and replies. It cleans them up when the game exits. Custom save directories may prevent live lookup.

### Share your own mod list

**Apply mods** adds `[MODDED]` to the server name if any enabled mod lacks Verified approval. The applied PAK keeps the prefix when you rename your lobby in DRG, even with Molly closed and both lobby options off. Opening Molly with DRG closed repairs a missing prefix. Applying a Verified-only profile removes Molly’s prefix and omits the mod list.

To show the applied profile’s mod.io entries in the server-browser tooltip, close DRG, enable **Settings → Show mods in Steam lobbies**, and select **Apply mods**. You can then close Molly and start DRG directly from Steam. Reapply after changing the setting or moving the portable executable.

When DRG loads an eligible PAK, it opens a local Windows link that starts one windowless Molly helper. The helper exits with DRG. It publishes only to a tagged lobby you host and preserves DRG’s own PAK entry. Verified-only and local-only profiles skip publication. They can still use the helper to look up other players’ mods. A mod that replaces DRG’s game instance takes priority and Molly warns you when applying.

The list is informational. Guests install any required client mods themselves. Local PAKs have no mod.io ID for the stock tooltip to resolve.
