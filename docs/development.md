# Development

[Back to Molly](../README.md)

## Build and run

Build on Windows with the .NET 11 SDK selected by [global.json](../global.json).

```powershell
dotnet build Molly.slnx -p:Platform=x64
dotnet test --solution Molly.slnx -p:Platform=x64
dotnet package list --project Molly.slnx --vulnerable --include-transitive --no-restore
dotnet run --project src/Molly/Molly.csproj -p:Platform=x64
```

| Project | Purpose |
| --- | --- |
| [Molly](../src/Molly) | WinUI 3 app, profile management, and Windows credential storage |
| [Molly.Core](../src/Molly.Core) | Steam integration, mod.io client, local title server, and deployment |
| [Molly.Unreal](../src/Molly.Unreal) | Cooked Blueprint edits, PAK building, Asset Registry updates, and lobby title resolution |
| [Molly.Runtime](../src/Molly.Runtime) | UE4SS NativeAOT module, Steam publication and public title lookup |
| [Molly.Core.Tests](../src/Molly.Core.Tests) | Profiles, mod.io, updates, Steam, deployment, and the local title server |
| [Molly.Runtime.Tests](../src/Molly.Runtime.Tests) | Lua export and startup outside DRG |
| [Molly.Unreal.Tests](../src/Molly.Unreal.Tests) | PAKs, cooked Blueprints, DRG patches, the Asset Registry, and lobby title resolution |
| [Molly.Smoke](../src/Molly.Smoke) | Stock PAK, Blueprint, and Steam lobby verification |

Keep xUnit v3 tests in the matching project and mirror the source folders. For example, tests for `Molly.Unreal/Drg` go in `Molly.Unreal.Tests/Drg`. Run one suite with `dotnet test --project src/Molly.Unreal.Tests/Molly.Unreal.Tests.csproj -p:Platform=x64`. The runtime tests call the Lua entry point outside DRG. The Core tests use simulated GitHub and mod.io responses. No .NET test suite requires a DRG installation. With Lua 5.4 installed, run `lua src/Molly.Core.Tests/Steam/MollyLuaTests.lua` from the repository root to exercise the widget callbacks with test doubles.

Molly's external PAK workflow is inspired by Mint. It builds packages with UAssetAPI and verifies them with CUE4Parse. [Mint](https://github.com/trumank/mint) · [UAssetAPI](https://github.com/atenfyr/UAssetAPI) · [CUE4Parse](https://github.com/FabianFG/CUE4Parse)

## Continuous integration

Pushes to `main` and pull requests run the Windows build, xUnit tests, and Sonda's quality gate for changed code. The run summary shows the gate results, and the `sonda-report` artifact contains the full analysis. Dependabot checks for NuGet, .NET 11 SDK, and GitHub Actions updates weekly and opens security update pull requests as needed.

## Composing C# operations

Use `Molly.Core.ModIo` and `Molly.Core.Profiles` for catalog and profile operations. A catalog query holds only the filters. Reuse it for another page or derive a second query without changing the first.

```csharp
var query = ModIoCatalogQuery.Search("Shout Framework")
    .InCategory(ModIoApprovalCategory.Verified)
    .SortBy(ModIoCatalogSort.RecentlyUpdated);

var first = await query.FetchAsync(client, cancellationToken: token);
if (first.NextOffset is int offset)
    await query.FetchAsync(client, offset, token);
```

`WithModEnabled`, `MoveMod` and `WithoutMods` return a profile without modifying the source. Filtering and sorting change only the displayed order. Save the returned collection to commit the edits.

```csharp
var edited = profiles.BuildProfile()
    .WithModEnabled(modId, true)
    .MoveMod(modId, -1);
var visible = edited.Mods.MatchingName("shout").SortBy(ProfileModSort.EnabledFirst).ToArray();
var review = await edited.CheckForUpdatesAsync(client, token);
var copy = profiles.WithBuildProfile(edited).CopyModsTo(destinationId, [modId]);
await store.SaveAsync(copy.Collection, token);
```

`CopyModsTo` and `MoveModsTo` use the same dependency checks as `ProfileTransfer.Transfer`. Only the move removes the selection from the source. Download planning calls `EnableKnownDependenciesFor` on a staged list. It edits that list in place and visits each required ID once, even when several mods share a dependency. In older profiles with several versions of a dependency, Molly prefers the first enabled copy in load order. A spare copy can be disabled, moved or removed while another enabled copy remains.

`ProfileStore` keeps a separate snapshot of the last loaded or saved library. Unsaved edits to profile lists, mod lists and dependency IDs cannot release cached files or change the profiles that survive a deletion. Keep operations that write files, install updates or launch DRG explicit.

Load `AppSettingsStore` before `ProfileStore` on startup, uninstall and launch repair. If `settings.json` is missing, it imports global preferences from the root of `profiles.json`, falling back to `profile.json` for single-profile installs. The original library stays intact until its next normal save. The applied profile retains the path it was deployed to so cleanup can still find a previous Steam installation. Credentials remain in Windows-protected storage.

In the Unreal patchers, `asset.ImportPackage("/Script/Engine").Class("KismetStringLibrary").Function("Trim")` finds or creates each import on that asset. Preserve import order and use `function.RequireImports(...)` to record serialization dependencies once.

## Smoke tests and Steam verification

For UI regression checks, use a disposable profile folder. Confirm that an unreadable library blocks editing, retrying leaves its bytes unchanged, and restoring a valid copy enables **Try again** to reopen the library. Filter a profile, select visible rows, then switch profiles and check that selection and search reset. With a simulated catalog, fail a new query and verify that **Retry search** reruns it without showing the previous query’s cards.

Resize the same window from 960 to 360 effective pixels wide and back with two mods selected. Check that mod names, selection count, retry and game actions remain visible. Cancel both single and bulk removal and verify the profile stays unchanged. In **Compare profiles**, swap the profiles and filter the results at both widths. In **Browse mod.io**, simulate a failed second page and check that **Retry** stays beside the error without covering a card.

In the disposable library, use **Manage profile** to rename and duplicate a profile. Verify that canceling deletion leaves the library and cache unchanged. Delete the duplicate, then the original, checking that another profile still has its shared dependencies and disabled mods. Deleting the final profile should leave an empty default profile. Under **Settings → Mod storage**, check that clearing an unused download updates the displayed size and preserves files still in use.

`App.CreateMainWindow` wires the profile store, deployment service, credentials, mod.io client factory and GitHub updater through constructor injection. Use the same `ModIoClientFactory` for the lifetime of the app. Each operation opens a disposable client with current credentials. Both services use separate HTTP pools with automatic redirects and cookies disabled. Build filters and pagination with `ModIoQuery` and add credentials only when sending a request.

The mod.io client limits each JSON response to 16 MiB and allows 45 seconds for the body after the headers arrive. Archive downloads stream separately. The tests use simulated responses and a manual clock.

Molly follows [mod.io’s rate limits](https://docs.mod.io/restapi/rate-limiting/) for personal API keys (60 reads per minute) and OAuth tokens (120). All clients in the process share rolling budgets with an initial burst of six. HTTP 429 responses honor `Retry-After` and use 60 seconds when it is absent or zero. Error 11009 pauses the matching route across mod IDs. Other API throttles pause all requests.

Profile metadata uses [ID filters](https://docs.mod.io/restapi/filtering) in groups of up to 50. Update and approval checks read fresh metadata. Canceling a batch reader leaves other readers free to finish or retry the canceled request together.

The 30-second in-memory cache shares successful browse, mod and file-list results within one credential, with a limit of 256 entries and a text budget. Concurrent refreshes of the same search share one request. A successful refresh replaces the page and its mod details. A failed refresh leaves the previous page available until it expires. When different searches return the same mod, an older request cannot overwrite newer cached details.

Dependency lists and signed download URLs stay outside this cache. An empty dependency array is valid. Missing data or invalid dependency IDs stop resolution. Molly checks page offsets and row counts when supplied and follows smaller server page limits even when the total is missing. Dependency, version and batch lookups reject inconsistent totals and premature empty pages. A failed lookup cannot publish a partial list.

Downloads check the format of a supplied checksum before opening the binary URL. Archive publication and cleanup take the same per-archive lock. Publication restores the previous checksum if the archive cannot be replaced. A version pin protects both ZIP and PAK copies, including their checksums and thumbnails, until the last profile releases that version.

The native PAK bindings need a [UTF-8 process code page](https://learn.microsoft.com/windows/apps/design/globalizing/use-utf8-code-page) for non-ASCII paths. Keep the executable, package and PAK tool manifests aligned. Use the generated executable when testing the manifest, since running a DLL through another host uses that host’s code page.

```powershell
dotnet run --project src/Molly.Smoke/Molly.Smoke.csproj -p:Platform=x64 -- "C:\path\to\FSD-WindowsNoEditor.pak" --blueprints
```

This reads the stock archive, verifies tooltip wiring, and applies and removes a generated PAK in a temporary game directory. `--blueprints` also checks the patched player controller and Asset Registry entries for new Blueprint packages. The probe prints the generated PAK's location.

With DRG closed and the original Steam executable installed, append `--with-ue4ss <path-to-published-Molly.Runtime.dll>` to exercise the real GitHub download and both lobby options. Use the NativeAOT DLL under the matching WinUI build’s `MollyRuntime` intermediate directory. The probe holds the installed executable open read-only, applies the patch to a temporary copy, compares the runtime’s lobby list and session with the deployed tooltip and PAK, then disables the profile and checks the restored SHA-256. It uses a dummy credential and never starts DRG or contacts Steam or mod.io.

```powershell
dotnet run --project src/Molly.Smoke/Molly.Smoke.csproj -p:Platform=x64 -- --inspect-steam-lobby
```

The inspector reads the server name and `Mods_s` for your current lobby. Append a numeric lobby ID to inspect a lobby that Steam makes visible to your account. The preview shows up to five mod entries and the overflow count. Set `MOLLY_MODIO_API_KEY` or `MOLLY_MODIO_OAUTH_TOKEN` in your environment to resolve names, or use the mod IDs shown by default.

[DrgModdingCheck](../src/Molly.Core/Steam/DrgModdingCheck.cs) runs a single embedded [YARA-X hex pattern](https://virustotal.github.io/yara-x/docs/writing_rules/hex-patterns/) against the on-disk executable. It recognizes both startup layouts used by [MintFixed](https://github.com/Wasserkleber/mintfixed/blob/aa9108fc9ecd29782eae3d091b4e5e02881927f4/hook_resolvers/src/lib.rs#L99-L110). The Windows x64 runtime ships with Molly. There is no scanner service or external rule feed. The rule must match exactly once. Molly validates the PE sections, call destinations and referenced option string before accepting the match.

[DrgModdingPatch](../src/Molly.Core/Steam/DrgModdingPatch.cs) computes SHA-256 for the original and expected output on each new build. With DRG closed, it verifies a staged copy and captures the original beside the game as `FSD-Win64-Shipping.exe.molly-<original SHA-256>.original`. Restoration requires the backup to match its digest and reproduce the installed patched image exactly. Test changes with the synthetic PE fixtures and a copy of the current game. Confirm that Steam verification triggers one repair, then disable mods and compare the restored digest.

To check direct Steam launches, enable **Show mods in Steam lobbies**, apply a mixed profile and close Molly. Start DRG from Steam and host a Friends Only lobby. Check the inspector output against the enabled mod.io IDs and versions. With built-in modding enabled, DRG may also advertise its own `mods_P;h` record. Keep that record intact. Open Molly, exit the game and check that Steam returns to **Play** while the manager stays open.

[Ue4ssDeployment](../src/Molly.Core/Steam/Ue4ssDeployment.cs) manages [UE4SS 4.0.0](https://github.com/UE4SS-RE/RE-UE4SS/releases/tag/v4.0.0). Debug uses `zDEV-UE4SS_v4.0.0.zip` with symbols. Release uses `UE4SS_v4.0.0.zip`. Each has a separate cache entry, fixed size and SHA-256. The installer extracts an explicit file list and disables sample mods, developer windows and hot reload. The application embeds a self-contained win-x64 NativeAOT DLL.

[DrgRuntimeDeployment](../src/Molly.Core/Steam/DrgRuntimeDeployment.cs) installs the DLL and protected configuration in `ue4ss/Mods/Molly`. It also removes a previous Molly audio proxy only when its journal matches the files. [Molly.lua](../src/Molly.Core/Steam/Molly.lua) starts the NativeAOT module through `luaopen_molly`. The library stays loaded until DRG exits.

Map, game state and server name changes schedule `molly_publish_lobby` on the game thread. Each event starts at most seven attempts over 16 seconds and success stops retries. Never call Steam from the title worker or initialize or shut down DRG’s Steamworks session. On [mod unload](https://docs.ue4ss.com/v4.0.0/lua-api/classes/mod.html), Lua blocks callbacks, cancels [delayed actions](https://docs.ue4ss.com/v4.0.0/lua-api/global-functions/delayedactions.html) and unregisters the name hook. `molly_shutdown` drops Steam references and cancels the pipe and HTTP work.

**Launch DRG** checks the applied PAK and synchronizes the enabled game patch before delegating to Steam. Apply sets the prefix, packages the tooltip Blueprint, and installs UE4SS and Molly’s runtime when the game patch or either lobby option is enabled. At startup with DRG closed, Molly checks the installed PAK and repairs the prefix if needed.

For direct Steam launches, [DrgLaunchRepair](../src/Molly.Core/Steam/DrgLaunchRepair.cs) records the verified offset and portable launcher's digest in Molly's per-user Installed apps entry. UE4SS checks the five bytes once per process. A mismatch starts a helper that verifies the process identity, applied profile, runtime, PAK and supported stock build. Only the first 25 seconds permit a normal close request. A two-minute cooldown limits retries. The helper waits for exit, rechecks the setting and PAK, repairs the game and launches it through Steam. Test with mixed separators in the saved Steam path, then hover over **Load** in the Save Menu without loading a save.

The manager checks for external launches when its window activates. Its one-second timer only runs during a pending launch or stop request, for up to 15 seconds. The manager waits for Windows to signal game exit and releases the process handle when the page unloads.

The server row passes `FSDGetModsInstalled` to the tooltip as `ModNames`. Keep DRG's `K2_RequestModMetaData` and `GetCachedModioModMetaData` calls intact. When lookup is enabled, the cooked Blueprint can show up to 256 titles from the applied profile. With a saved API key the builder sets `MollyPendingId` to a session identifier and a canonical positive mod ID only on an unresolved row. Successful stock metadata clears the request.

After an 80 ms delay, Lua checks the visible tooltip entry and sends unresolved numeric IDs to a current-user Windows named pipe. The C# worker waits asynchronously for requests, groups IDs for 150 ms and returns a pending marker, an unavailable marker or a UTF-8 title. `LobbyTitleResolver` coalesces requests and caches up to 256 titles. Lua retries a pending read every 250 ms for up to six seconds, rechecking visibility and row identity on the game thread before each retry and before setting the original label’s `FText`. No idle tooltip timer, HTTP listener or save files are needed.

Run `lua src/Molly.Core.Tests/Steam/MollyLuaTests.lua` with Lua 5.4 to simulate rapid hovers, recycled rows, lobby events and unload. In DRG, test **Stop game** and **Exit to Desktop** separately. Both should return exit code 0, release the title pipe and leave no new UE4SS crash dump.

For an in-game check, enable lookup with a key, apply with built-in modding disabled, and hover a lobby with a public mod outside the profile. Check a known mod and an unavailable ID as well. Expect the remote title, the local title and the original ID respectively. Repeat with lookup off and check for zero title requests.

On Steam build `27284476`, live checks verified a localization replacement, both Blueprint startup hooks, a 36-row Modding tab, lobby name editing, and Steam launch and stop. The stock PAK and 23 existing save files matched their original SHA-256 hashes after the checks. Friends Only tests confirmed that Steam returned the advertised Brighter Objects entry for a tagged profile and the original server name for a Verified-only profile. These tests used one Steam account.

## Verify uninstall

The portable release registers its own quoted path with `--uninstall` in the current user’s [Windows uninstall entry](https://learn.microsoft.com/windows/win32/msi/uninstall-registry-key). The development MSIX uses Windows package registration. The portable command opens the same confirmation as **Settings → Uninstall Molly** and skips normal startup repairs and update checks.

[GameCleanup](../src/Molly.Core/Steam/GameCleanup.cs) finds deployments using recorded game paths, known installations and the last applied profile. Each uses the same ownership checks as **Disable Molly mods**. Run the stock-copy smoke test with `--with-ue4ss` to check two consecutive uninstalls and byte-for-byte restoration. In a disposable Windows account, check that Cancel leaves the launcher in place, a modified managed file prevents removal and a successful uninstall removes the matching launcher and registration after exit. Preserve profiles, downloads, credentials, saves and files owned by other tools.

## Package a release

Keep the development version in `src/Molly/Molly.csproj` and `src/Molly/Package.appxmanifest` in sync. The release tag sets the portable version. The .NET SDK includes the checked-out Git commit in the informational version. The release script verifies both values and **Settings → Molly updates** shows the version and full commit.

Before tagging, update [CHANGELOG.md](../CHANGELOG.md). Keep the newest release first, use a heading such as `## [1.1.1] - 2026-12-19` and write one plain `- ` bullet per change. Leave the date off a pending release until it ships. The in-app **What’s new** dialog fetches this file at the executable’s full Git commit and falls back to the embedded copy. It opens at the installed version and reveals earlier sections on request. The pre-install update prompt still uses GitHub release notes.

Push a stable tag such as `v1.1.4` to start the [Molly release workflow](../.github/workflows/release.yml). It runs the .NET 11 tests and builds the unsigned, self-contained Windows x64 executable. A tag build uploads `Molly-win-x64.exe` to a draft and publishes it after GitHub reports the expected size and SHA-256 digest. To build without publishing, use **Actions → Molly release → Run workflow** and enter a version tag.

To run the same release build locally:

```powershell
./.github/scripts/Build-Release.ps1 -Tag v1.1.4 -OutputPath ./artifacts/release/Molly-win-x64.exe
```

The portable build checks GitHub Releases at startup and under **Settings → Molly updates**. **Update now** verifies the asset size and SHA-256 digest against the release on GitHub before replacing Molly and reopening it. If the replacement fails to start, Molly restores and reopens the previous executable. Windows may show a publisher warning because the executable is unsigned.

## Reporting a bug

Include the Molly version, Steam game build, affected mods, and the steps to reproduce the problem. [Open an issue](https://github.com/ShadowNineX/Molly/issues)
