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
| [Molly.Core](../src/Molly.Core) | Steam integration, mod.io client, PAK building, and deployment |
| [Molly.Core.Tests](../src/Molly.Core.Tests) | xUnit v3 tests |
| [Molly.Smoke](../src/Molly.Smoke) | Stock PAK, Blueprint, and Steam lobby verification |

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

`CopyModsTo` and `MoveModsTo` use the same dependency checks as `ProfileTransfer.Transfer`. Only the move removes the selection from the source. Download planning calls `EnableKnownDependenciesFor` on a staged list. It edits that list in place and visits each required ID once, even when several mods share a dependency. Keep operations that write files, install updates or launch DRG explicit.

In the Unreal patchers, `asset.ImportPackage("/Script/Engine").Class("KismetStringLibrary").Function("Trim")` finds or creates each import on that asset. Preserve import order and use `function.RequireImports(...)` to record serialization dependencies once.

## Smoke tests and Steam verification

For UI regression checks, use a disposable profile folder. Confirm that an unreadable library blocks editing, retrying leaves its bytes unchanged, and restoring a valid copy enables **Try again** to reopen the library. Filter a profile, select visible rows, then switch profiles and check that selection and search reset. With a simulated catalog, fail a new query and verify that **Retry search** reruns it without showing the previous query’s cards.

In the disposable library, use **Manage profile** to rename and duplicate a profile. Verify that canceling deletion leaves the library and cache unchanged. Delete the duplicate, then the original, checking that another profile still has its shared dependencies and disabled mods. Deleting the final profile should leave an empty default profile. Under **Settings → Mod storage**, check that clearing an unused download updates the displayed size and preserves files still in use.

`App.CreateMainWindow` wires the profile store, deployment service, credentials, mod.io client factory and GitHub updater through constructor injection. Use the same `ModIoClientFactory` for the lifetime of the app. Each operation opens a disposable client with current credentials. Both services use separate HTTP pools with automatic redirects and cookies disabled. Build filters and pagination with `ModIoQuery` and add credentials only when sending a request.

The mod.io client limits each JSON response to 16 MiB and allows 45 seconds for the body after the headers arrive. Archive downloads stream separately. The tests use simulated responses and a manual clock.

Molly follows [mod.io’s rate limits](https://docs.mod.io/restapi/rate-limiting/) for personal API keys (60 reads per minute) and OAuth tokens (120). All clients in the process share rolling budgets with an initial burst of six. HTTP 429 responses honor `Retry-After` and use 60 seconds when it is absent or zero. Error 11009 pauses the matching route across mod IDs. Other API throttles pause all requests.

Profile metadata uses [ID filters](https://docs.mod.io/restapi/filtering) in groups of up to 50. Update and approval checks read fresh metadata. Canceling a batch reader leaves other readers free to finish or retry the canceled request together.

The 30-second in-memory cache shares successful browse, mod and file-list results within one credential, with a limit of 256 entries and a text budget. Concurrent refreshes of the same search share one request. A successful refresh replaces the page and its mod details. A failed refresh leaves the previous page available until it expires. When different searches return the same mod, an older request cannot overwrite newer cached details.

Dependency lists and signed download URLs stay outside this cache. An empty dependency array is valid. Missing data, invalid dependency IDs and pagination that stops before the reported total cause resolution to fail so an incomplete list cannot be saved.

Downloads check the format of a supplied checksum before opening the binary URL. Archive publication and cleanup take the same per-archive lock. Publication restores the previous checksum if the archive cannot be replaced. A version pin protects both ZIP and PAK copies, including their checksums and thumbnails, until the last profile releases that version.

The native PAK bindings need a [UTF-8 process code page](https://learn.microsoft.com/windows/apps/design/globalizing/use-utf8-code-page) for non-ASCII paths. Keep the executable, package and PAK tool manifests aligned. Use the generated executable when testing the manifest, since running a DLL through another host uses that host’s code page.

```powershell
dotnet run --project src/Molly.Smoke/Molly.Smoke.csproj -p:Platform=x64 -- "C:\path\to\FSD-WindowsNoEditor.pak" --blueprints
```

This reads the stock archive, verifies tooltip wiring, and applies and removes a generated PAK in a temporary game directory. `--blueprints` also checks the patched player controller and Asset Registry entries for new Blueprint packages. The probe prints the generated PAK's location.

```powershell
dotnet run --project src/Molly.Smoke/Molly.Smoke.csproj -p:Platform=x64 -- --inspect-steam-lobby
```

The inspector reads the server name and `Mods_s` for your current lobby. Append a numeric lobby ID to inspect a lobby that Steam makes visible to your account. The preview shows up to five mod entries and the overflow count. Set `MOLLY_MODIO_API_KEY` or `MOLLY_MODIO_OAUTH_TOKEN` in your environment to resolve names, or use the mod IDs shown by default.

[DrgModdingCheck](../src/Molly.Core/Steam/DrgModdingCheck.cs) runs a single embedded [YARA-X hex pattern](https://virustotal.github.io/yara-x/docs/writing_rules/hex-patterns/) against the on-disk executable. It recognizes both startup layouts used by [MintFixed](https://github.com/Wasserkleber/mintfixed/blob/aa9108fc9ecd29782eae3d091b4e5e02881927f4/hook_resolvers/src/lib.rs#L99-L110). The Windows x64 runtime ships with Molly. There is no scanner service or external rule feed. The rule must match exactly once. Molly validates the PE sections, call destinations and referenced option string before accepting the match.

[DrgModdingPatch](../src/Molly.Core/Steam/DrgModdingPatch.cs) computes SHA-256 for the original and expected output on each new build. With DRG closed, it verifies a staged copy and captures the original beside the game as `FSD-Win64-Shipping.exe.molly-<original SHA-256>.original`. Restoration requires the backup to match its digest and reproduce the installed patched image exactly. Test changes with the synthetic PE fixtures and a copy of the current game. Confirm that Steam verification triggers one repair, then disable mods and compare the restored digest.

To check direct Steam launches, enable **Show mods in Steam lobbies**, apply a mixed profile and close Molly. Start DRG from Steam and host a Friends Only lobby. Check the inspector output against the enabled mod.io IDs and versions. With built-in modding enabled, DRG may also advertise its own `mods_P;h` record. Keep that record intact. Open Molly, exit the game and check that Steam returns to **Play** while the manager stays open.

The generated `BP_GameInstance.ReceiveInit` requests only `molly-drg://lobby/`. The packaged app declares this protocol in its manifest. Portable builds register it when the user opts in. Windows starts a separate, windowless instance of `Molly.exe`. [LobbyActivation](../src/Molly/Presentation/LobbyActivation.cs) handles the request before the manager window is created. [SteamModListReporter](../src/Molly.Core/Steam/SteamModListReporter.cs) checks the setting, the matching game process, PAK ownership and the startup Blueprint before opening Steamworks. Only one helper can report per running game.

**Launch DRG** delegates to Steam. Keep deployment checks, lobby name changes and game patching out of the launch path. Apply sets the prefix and packages the in-game name editor. At startup with DRG closed, Molly checks the installed PAK and repairs the prefix if needed. These steps work with both helper options off.

The manager checks whether DRG is running to update its buttons. It never starts a reporter, even if an old PAK lacks the startup trigger. Reapply the profile to generate the trigger. Keep Steamworks initialization out of the manager process, since Steam can continue tracking it after `SteamAPI_Shutdown`.

The server row passes `FSDGetModsInstalled` to the tooltip as `ModNames`. For each entry, DRG calls `K2_RequestModMetaData` and reads `GetCachedModioModMetaData`. [DrgLobbyTooltipPatch](../src/Molly.Core/Integration/DrgLobbyTooltipPatch.cs) changes only the missing-metadata branch. With live lookup enabled, [DrgLobbyLookup](../src/Molly.Core/Integration/DrgLobbyLookup.cs) accepts canonical positive numeric IDs and queues a temporary slot. A bounded timer refreshes the label while the tooltip is open.

[LobbyModLookup](../src/Molly.Core/Steam/LobbyModLookup.cs) watches only the dedicated `SaveGames/MollyLobby` directory. It groups new IDs for 150 ms, uses the existing rate-limited mod.io client, and atomically publishes a one-string UE4.27 reply. The helper reads no character saves. Test with an empty helper directory, check that a hover produces matching request and reply IDs, then confirm the folder is empty after exit. The stock smoke test verifies the cooked branch targets and the lookup-only PAK independently of Steam publication.

On Steam build `27284476`, live checks verified a localization replacement, both Blueprint startup hooks, a 36-row Modding tab, lobby name editing, and Steam launch and stop. The stock PAK and 23 existing save files matched their original SHA-256 hashes after the checks. Friends Only tests confirmed that Steam returned the advertised Brighter Objects entry for a tagged profile and the original server name for a Verified-only profile. These tests used one Steam account.

## Package a release

Push a stable tag such as `v1.1.0` to start the [Molly release workflow](../.github/workflows/release.yml). It runs the .NET 11 tests and builds the unsigned, self-contained Windows x64 executable. A tag build uploads `Molly-win-x64.exe` to a draft and publishes it after GitHub reports the expected size and SHA-256 digest. To build without publishing, use **Actions → Molly release → Run workflow** and enter a version tag.

To run the same release build locally:

```powershell
./.github/scripts/Build-Release.ps1 -Tag v1.1.0 -OutputPath ./artifacts/release/Molly-win-x64.exe
```

The portable build checks GitHub Releases at startup and under **Settings → Molly updates**. **Update now** verifies the asset size and SHA-256 digest against the release on GitHub before replacing Molly and reopening it. If the replacement fails to start, Molly restores and reopens the previous executable. Windows may show a publisher warning because the executable is unsigned.

## Reporting a bug

Include the Molly version, Steam game build, affected mods, and the steps to reproduce the problem. [Open an issue](https://github.com/ShadowNineX/Molly/issues)
