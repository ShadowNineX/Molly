using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Molly.Core;
using Molly.Core.Integration;
using Molly.Core.ModIo;
using Molly.Core.Profiles;
using Molly.Core.Steam;
using Molly.Unreal;

namespace Molly.Presentation;

public sealed partial class MainPageViewModel : INotifyPropertyChanged
{
    internal static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Molly");
    private static readonly string CacheDirectory = Path.Combine(DataDirectory, "Archives");
    private readonly CredentialStore _credentials;
    private readonly ModIoClientFactory _modIo;
    private readonly AppSettingsStore _settingsStore;
    private AppSettings _settings = new();
    private readonly ProfileStore _profiles;
    private readonly ModDeployment _deployment;
    private readonly DrgRuntimeDeployment _runtime;
    private readonly Ue4ssDeployment _ue4ss;
    private readonly GameCleanup _cleanup;
    private readonly ConcurrentDictionary<(long Mod, long File), byte> _failedDownloads = new();
    private int _downloadFailureVersion;
    private ModProfileCollection _collection = ModProfileCollection.CreateDefault();
    private SteamInstallation? _installation;
    private bool _isApplied;
    private bool _isGameRunning;
    private CancellationTokenSource? _exitWatch;
    private bool _isGameActionPending;
    private bool _pendingGameState;
    private DateTimeOffset _gameActionDeadline;
    private string _status = "Loading profiles…";
    private bool _isBusy;
    private bool _cacheCleanupIncomplete;

    internal MainPageViewModel(CredentialStore credentials, ModIoClientFactory modIo, AppSettingsStore settingsStore,
        ProfileStore profiles, ModDeployment deployment, DrgRuntimeDeployment runtime, Ue4ssDeployment ue4ss)
    {
        _credentials = credentials;
        _modIo = modIo;
        _settingsStore = settingsStore;
        _profiles = profiles;
        _deployment = deployment;
        _runtime = runtime;
        _ue4ss = ue4ss;
        _cleanup = new GameCleanup(DataDirectory, deployment, runtime, ue4ss);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<ProfileMod> ProfileMods { get; } = [];
    public ObservableCollection<ModProfileOption> Profiles { get; } = [];
    public Guid ActiveProfileId => _collection.ActiveProfileId;
    public string ActiveProfileName => _collection.ActiveProfile.Name;
    public string AppliedProfileName => _isApplied && _collection.AppliedProfile is { } applied &&
        string.Equals(InstallationPath, applied.GamePakPath, StringComparison.OrdinalIgnoreCase) ? applied.Name : string.Empty;
    public string InstallationPath => _installation?.GamePakPath ?? string.Empty;
    public bool HasInstallation => _installation is not null;
    public bool DisableBuiltInModding => _settings.DisableBuiltInModdingOnApply;
    public bool IsGamePatched { get; private set; }
    public bool ShowLobbyModList => _settings.ShowLobbyModList;
    public bool LookupLobbyMods => _settings.LookupLobbyMods;
    public WhatsNewFrequency ShowWhatsNew => _settings.ShowWhatsNew;
    internal bool ShowNotesOnStartup { get; private set; }
    internal bool IsInitialized { get; private set; }
    public bool HasOAuthToken => _credentials.Contains(ModIoCredentialKind.OAuthToken);
    public bool HasApiKey => _credentials.Contains(ModIoCredentialKind.ApiKey);
    internal int CredentialVersion { get; private set; }
    public bool IsApplied => _isApplied;
    public bool IsGameRunning => _isGameRunning;
    public bool IsGameActionPending => _isGameActionPending;

    private ModProfile CurrentProfile => _collection.BuildProfile();
    internal int DownloadFailureVersion => Volatile.Read(ref _downloadFailureVersion);

    public string Status
    {
        get => _status;
        private set { _status = value; Notify(); }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set { _isBusy = value; Notify(); }
    }

    public Task InitializeAsync(Version? previousVersion) => RunAsync(async () =>
    {
        if (IsInitialized) return;

        _settings = await _settingsStore.LoadAsync();
        var collection = await _profiles.LoadAsync();
        UpdateCollection(collection);
        Status = "Checking the Steam installation…";
        try
        {
            _installation = await Task.Run(() => File.Exists(_settings.GamePakPath)
                ? SteamInstallation.FromPakPath(_settings.GamePakPath!)
                : SteamInstallation.Discover());
            RefreshGameState();
            if (_installation is { } installation)
            {
                var startup = await Task.Run(() => _deployment.CheckOnStartup(installation, IsGameRunning));
                _isApplied = startup.IsApplied;
                Status = startup.LobbyNamePending
                    ? "Could not update the lobby name. Close DRG and apply mods again."
                    : "Ready.";
            }
            else
            {
                Status = "Choose your Steam game archive in Settings to apply mods.";
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or JsonException or System.Security.SecurityException)
        {
            Status = "Molly could not verify the Steam installation. Check the game folder and select the base PAK in Settings.";
        }

        await CheckGamePatchAsync();
        if (!PortableUpdateWorker.Recovered)
        {
            var (settings, showNotes) = _settings.OnLaunch(AppUpdateInstaller.AppVersion,
                previousVersion, PortableUpdateWorker.Updated || _settingsStore.MigratedLegacySettings);
            try
            {
                if (settings != _settings) await SaveSettingsAsync(settings);
                ShowNotesOnStartup = showNotes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Status += " Molly couldn’t save the startup settings.";
            }
        }
        IsInitialized = true;
    });

    public Task SelectInstallationAsync(string pakPath) => RunAsync(async () =>
    {
        var installation = SteamInstallation.FromPakPath(pakPath);
        Status = "Checking the Steam game archive…";
        var isApplied = await Task.Run(() =>
        {
            using var archive = ModArchive.Open(installation.GamePakPath);
            if (!archive.Contains("FSD/AssetRegistry.bin"))
            {
                throw new InvalidDataException("The selected PAK is missing DRG’s Asset Registry.");
            }

            return _deployment.IsApplied(installation);
        });

        await SaveSettingsAsync(_settings with { GamePakPath = installation.GamePakPath });
        StopWatchingGame();
        _installation = installation;
        _isApplied = isApplied;
        RefreshGameState();
        Status = "Steam installation selected.";
        await CheckGamePatchAsync();
    });

    private async Task CheckGamePatchAsync()
    {
        IsGamePatched = false;
        if (_installation is not { } installation) return;
        try
        {
            IsGamePatched = await Task.Run(() => _deployment.IsGamePatched(installation));
            if (IsGamePatched && !_isApplied && !IsGameRunning &&
                await Task.Run(() => _deployment.RestorePatchForMissingPak(installation)))
            {
                IsGamePatched = false;
                Status = "Molly’s mod PAK was removed. Restored the original game executable.";
            }
            else if (!IsGamePatched && DisableBuiltInModding && _isApplied)
            {
                if (!IsGameRunning)
                {
                    await Task.Run(() => _deployment.SynchronizeGamePatch(installation, true));
                    IsGamePatched = await Task.Run(() => _deployment.IsGamePatched(installation));
                }
                Status = IsGamePatched ? "Game patched. DRG’s built-in mod manager is disabled."
                    : "Game patch pending. Close DRG and apply mods again.";
            }
            if (!IsGameRunning) await UpdateLaunchRepairAsync(installation);
        }
        catch (InvalidOperationException exception)
        {
            Status = exception.Message;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            Status = "Could not verify the DRG patch. Close DRG and check the Steam game folder.";
        }
    }

    private async Task UpdateLaunchRepairAsync(SteamInstallation installation)
    {
        if (AppUpdateInstaller.Executable is not { } launcher) return;
        bool enable = IsGamePatched && _isApplied && DisableBuiltInModding;
        try
        {
            await Task.Run(() => DrgLaunchRepair.Register(launcher, installation, enable));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Status += " Could not register Steam launch repair. Launch DRG through Molly.";
        }
    }

    public Task SetDisableBuiltInModdingAsync(bool disable) => RunAsync(async () =>
    {
        SteamInstallation.EnsureGameClosed();
        var installation = RequireInstallation();
        bool changed = await Task.Run(() => _deployment.SynchronizeGamePatch(installation, disable));
        try
        {
            await SaveSettingsAsync(_settings with { DisableBuiltInModdingOnApply = disable });
        }
        catch
        {
            if (changed) await Task.Run(() => _deployment.SynchronizeGamePatch(installation, !disable));
            throw;
        }
        IsGamePatched = await Task.Run(() => _deployment.IsGamePatched(installation));
        Status = IsGamePatched ? "Game patched. DRG’s built-in mod manager is disabled."
            : disable ? "Molly will patch DRG when you apply mods." : "DRG’s built-in mod manager is available.";
        await UpdateLaunchRepairAsync(installation);
    });

    public Task SetLobbyOptionsAsync(bool publish, bool lookup) => RunAsync(async () =>
    {
        SteamInstallation.EnsureGameClosed();
        await SaveSettingsAsync(_settings with { ShowLobbyModList = publish, LookupLobbyMods = lookup });
        Status = "Apply your profile again to update the lobby features.";
    });

    public Task SetWhatsNewFrequencyAsync(WhatsNewFrequency frequency) => RunAsync(async () =>
    {
        await SaveSettingsAsync(_settings with { ShowWhatsNew = frequency });
        Status = "Saved your preference for what’s new.";
    });

    public Task SelectProfileAsync(Guid profileId) => RunAsync(async () =>
    {
        if (profileId == ActiveProfileId) return;

        await SaveCollectionAsync(_collection.Select(profileId));
        Status = _isApplied ? $"Selected {ActiveProfileName}. Apply to update the game." : $"Selected {ActiveProfileName}.";
    });

    public Task CreateProfileAsync(string name, bool copyCurrent = false) => RunAsync(async () =>
    {
        await SaveCollectionAsync(_collection.Create(name, copyCurrent));
        Status = $"Created and selected {ActiveProfileName}.";
    });

    public Task TransferModsAsync(IReadOnlyCollection<Guid> modIds, Guid destinationId, bool move) => RunAsync(async () =>
    {
        var result = move ? _collection.MoveModsTo(destinationId, modIds) : _collection.CopyModsTo(destinationId, modIds);
        var destination = result.Collection.Profiles.Single(profile => profile.Id == destinationId);
        await SaveCollectionAsync(result.Collection);
        var selection = result.SelectedCount == 1 ? "mod" : $"{result.SelectedCount} mods";
        Status = move switch
        {
            true => $"Moved {selection} to {destination.Name}.",
            false when result.AddedCount == 0 => $"Already present in {destination.Name}.",
            _ => $"Copied {selection} to {destination.Name}.",
        };
    });

    public Task ImportLocalAsync(IEnumerable<string> paths) => RunAsync(async () =>
    {
        var mods = CurrentProfile.Mods.ToList();
        Directory.CreateDirectory(CacheDirectory);
        var added = 0;
        foreach (var path in paths)
        {
            Status = $"Checking {Path.GetFileName(path)}…";
            var cachedPath = await Task.Run(() => CacheLocalArchive(path));
            if (mods.Any(mod => mod.ArchivePath.Equals(cachedPath, StringComparison.OrdinalIgnoreCase))) continue;

            mods.Add(new ProfileMod(Guid.NewGuid(), Path.GetFileNameWithoutExtension(path), cachedPath));
            added++;
        }

        await SaveProfileAsync(CurrentProfile with { Mods = mods });
        var modLabel = added == 1 ? "mod" : "mods";
        Status = added == 0 ? "Those archives are already in the profile." : $"Added {added} local {modLabel}.";
    });

    public Task AddLinkAsync(string url) => RunAsync(async () =>
    {
        using var client = await OpenModIoClientAsync();
        Status = "Resolving mod.io link…";
        await AddSelectionAsync(client, await client.ResolveAsync(url), savePendingDownload: true);
    });

    public async Task<(ModIoMod Mod, IReadOnlyList<ModIoFile> Files)> GetRemoteVersionsAsync(long modId)
    {
        using var client = await OpenModIoClientAsync();
        return (await client.GetModAsync(modId), await client.GetFilesAsync(modId));
    }

    public Task AddRemoteAsync(long modId, long? fileId = null, Action<long?>? onFailure = null) => RunAsync(async () =>
    {
        using var client = await OpenModIoClientAsync();
        Status = "Resolving mod version…";
        try
        {
            var selection = await client.ResolveAsync(modId, fileId);
            fileId = selection.File.Id;
            await AddSelectionAsync(client, selection, savePendingDownload: true,
                onFailure: onFailure is null ? null : () => onFailure(selection.File.Id));
        }
        catch (ModIoException exception) when (exception.StatusCode == HttpStatusCode.TooManyRequests)
        {
            onFailure?.Invoke(fileId);
            throw;
        }
    });

    internal bool CanRetryModDownload(ProfileMod mod) =>
        mod is { ModIoId: long modId, ModIoFileId: long fileId } && _failedDownloads.ContainsKey((modId, fileId));

    public Task RetryModDownloadAsync(Guid modId) => RunAsync(async () =>
    {
        var mod = CurrentProfile.Mods.Single(item => item.Id == modId);
        if (!CanRetryModDownload(mod)) return;

        using var client = await OpenModIoClientAsync();
        Status = $"Downloading {mod.Name} again…";
        var selection = await ResolveProfileDownloadAsync(client, mod);
        var path = RemoteCachePath(selection);
        await CacheDownloadAsync(client, selection, path, force: true, CancellationToken.None);
        if (!string.Equals(path, mod.ArchivePath, StringComparison.OrdinalIgnoreCase))
        {
            var profile = CurrentProfile;
            await SaveProfileAsync(profile with
            {
                Mods = profile.Mods.Select(item => item.Id == modId ? item with { ArchivePath = path } : item).ToList()
            });
        }

        Status = $"Downloaded {mod.Name} again. Apply mods when you’re ready.";
    });

    public Task SetEnabledAsync(Guid modId, bool enabled) =>
        EditModsAsync(profile => profile.WithModEnabled(modId, enabled));

    public Task RemoveAsync(IReadOnlyCollection<Guid> modIds) => RunAsync(async () =>
    {
        var current = CurrentProfile;
        var updated = current.WithoutMods(modIds);
        int removed = current.Mods.Count - updated.Mods.Count;
        if (removed == 0) return;

        await SaveProfileAsync(updated);
        string label = removed == 1 ? "mod" : "mods";
        Status = $"Removed {removed} {label} from the profile. Apply to update the game.";
    });

    public Task MoveAsync(Guid modId, int offset) => EditModsAsync(profile => profile.MoveMod(modId, offset));

    public Task SaveCredentialAsync(ModIoCredentialKind kind, string value, CancellationToken cancellationToken = default) => RunAsync(async () =>
    {
        await _credentials.StoreAsync(kind, value, cancellationToken);
        CredentialVersion++;
        foreach (var id in _profileMetadata.Where(entry => entry.Value is null).Select(entry => entry.Key).ToArray())
        {
            _profileMetadata.Remove(id);
        }
        Status = "mod.io credential saved.";
    });

    public Task RemoveCredentialAsync(ModIoCredentialKind kind) => RunAsync(() =>
    {
        _credentials.Remove(kind);
        CredentialVersion++;
        Status = "mod.io credential removed.";
        return Task.CompletedTask;
    });

    public Task ApplyAsync() => RunAsync(async () =>
    {
        var installation = RequireInstallation();
        if (!CurrentProfile.Mods.Any(mod => mod.Enabled))
        {
            await RemoveAppliedModsAsync(installation);
            return;
        }

        SteamInstallation.EnsureGameClosed();
        await CompletePendingDownloadsAsync();
        var staging = Path.Combine(DataDirectory, "Staging");
        Directory.CreateDirectory(staging);
        var archive = Path.Combine(staging, $"{Guid.NewGuid():N}.pak");
        try
        {
            var snapshot = await RefreshApprovalCategoriesAsync(CurrentProfile);
            Status = "Building and validating the mod PAK…";
            var apiKey = LookupLobbyMods ? await _credentials.ReadValueAsync(ModIoCredentialKind.ApiKey) : null;
            var builder = new DrgPackageBuilder
            {
                ShowLobbyModList = ShowLobbyModList,
                LookupLobbyMods = LookupLobbyMods,
                LookupSession = apiKey is null ? null : Guid.NewGuid()
            };
            var result = await Task.Run(() => builder.Build(installation.GamePakPath, snapshot, archive));
            bool useRuntime = _settings.UsesRuntime;
            bool disableBuiltInModding = DisableBuiltInModding;
            Status = useRuntime ? "Preparing UE4SS 4.0.0 and applying mods…" : "Applying the verified PAK…";
            if (useRuntime) _runtime.EnsureCanApply(installation);
            var runtimeBytes = useRuntime ? DrgRuntimeAsset.Read() : null;
            Task ApplyPakAsync() => _deployment.ApplyAsync(installation, archive, result.VerifiedOnly, disableBuiltInModding);
            await _ue4ss.DeployAsync(installation, useRuntime, () => runtimeBytes is null
                ? _runtime.RemoveAsync(installation, deployProfile: ApplyPakAsync)
                : _runtime.ApplyAsync(installation, runtimeBytes, snapshot.Mods,
                    builder.ShowLobbyModList && !result.VerifiedOnly, builder.LookupLobbyMods,
                    result.LookupSession is null ? null : apiKey, lookupSession: result.LookupSession,
                    deployProfile: ApplyPakAsync));
            _isApplied = true;
            IsGamePatched = DisableBuiltInModding;
            await SaveCollectionAsync(_collection.WithBuildProfile(snapshot) with
            {
                AppliedProfile = new AppliedModProfile(installation.GamePakPath, snapshot.Name)
            });
            var modLabel = result.ModCount == 1 ? "mod" : "mods";
            Status = result.Warnings.Count == 0
                ? $"Applied {result.ModCount} {modLabel} to Steam."
                : $"Applied {result.ModCount} mods. {result.Warnings[0]}";
            await UpdateLaunchRepairAsync(installation);
        }
        finally
        {
            File.Delete(archive);
        }
    });

    public Task DisableAsync() => RunAsync(() => RemoveAppliedModsAsync(RequireInstallation()));

    private async Task RemoveAppliedModsAsync(SteamInstallation installation)
    {
        await _cleanup.RemoveAsync(installation);
        _isApplied = false;
        IsGamePatched = false;
        if (_collection.AppliedProfile is { } applied &&
            applied.GamePakPath.Equals(installation.GamePakPath, StringComparison.OrdinalIgnoreCase))
        {
            await SaveCollectionAsync(_collection with { AppliedProfile = null });
        }

        Status = "Removed Molly mods from DRG.";
        await UpdateLaunchRepairAsync(installation);
    }

    internal Task UninstallAsync() => RunAsync(async () =>
    {
        SteamInstallation.EnsureGameClosed();
        Status = "Restoring Deep Rock Galactic…";
        // An Installed apps launch bypasses normal startup, including patch repair and network checks.
        var settings = IsInitialized ? _settings : await _settingsStore.LoadAsync();
        var collection = IsInitialized ? _collection : await _profiles.LoadAsync();
        var discovered = await Task.Run(SteamInstallation.Discover);
        await _cleanup.UninstallAsync(collection, discovered, selectedGamePakPath: settings.GamePakPath);
        _isApplied = false;
        IsGamePatched = false;
        if (collection.AppliedProfile is not null)
        {
            var cleared = collection with { AppliedProfile = null };
            if (IsInitialized) await SaveCollectionAsync(cleared);
            else await _profiles.SaveAsync(cleared);
        }

        Status = "Restored Deep Rock Galactic.";
    });

    public Task ToggleGameAsync() => RunAsync(async () =>
    {
        var installation = RequireInstallation();
        if (_isGameActionPending) return;

        var stopping = _isGameRunning;
        if (stopping)
        {
            if (!await Task.Run(installation.RequestStop))
            {
                RefreshGameState();
                Status = "DRG has already closed.";
                return;
            }

            Status = "Asked DRG to close.";
        }
        else
        {
            if (await Task.Run(installation.IsRunning))
            {
                RefreshGameState();
                Status = "DRG is already running.";
                return;
            }

            Status = "Checking the DRG patch…";
            IsGamePatched = await Task.Run(() => _deployment.PrepareGameLaunch(installation, DisableBuiltInModding));
            await UpdateLaunchRepairAsync(installation);
            installation.Launch();
            Status = "Asked Steam to launch DRG.";
        }

        _pendingGameState = !stopping;
        _gameActionDeadline = DateTimeOffset.UtcNow.AddSeconds(15);
        _isGameActionPending = true;
        Notify(nameof(IsGameActionPending));
        RefreshGameState();
    });

    public void RefreshGameState()
    {
        bool? running = null;
        try
        {
            running = _installation?.IsRunning() == true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            // Keep the last known state if Windows cannot inspect a process during startup or shutdown.
        }

        if (running is bool current && _isGameRunning != current)
        {
            _isGameRunning = current;
            Notify(nameof(IsGameRunning));
            if (IsInitialized && !IsBusy && !_isGameActionPending)
                Status = GameStatus(current);
        }

        if (running == false) StopWatchingGame();
        else if (running == true && _exitWatch is null && _installation is { } installation)
            _ = WatchGameExitAsync(installation);

        if (!_isGameActionPending) return;

        var reachedTarget = running == _pendingGameState;
        if (reachedTarget || DateTimeOffset.UtcNow >= _gameActionDeadline)
        {
            _isGameActionPending = false;
            Notify(nameof(IsGameActionPending));
            Status = reachedTarget ? GameStatus(_pendingGameState) : _pendingGameState
                ? "Still waiting for Deep Rock Galactic to start. Check Steam."
                : "Deep Rock Galactic is taking longer to close. Check the game window.";
        }

        static string GameStatus(bool active) => active ? "Deep Rock Galactic is running." : "Deep Rock Galactic closed.";
    }

    internal void StopWatchingGame()
    {
        var watch = _exitWatch;
        _exitWatch = null;
        watch?.Cancel();
    }

    private async Task WatchGameExitAsync(SteamInstallation installation)
    {
        using var watch = new CancellationTokenSource();
        _exitWatch = watch;
        try
        {
            await installation.WaitForGameExitAsync(watch.Token);
        }
        catch (OperationCanceledException) when (watch.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Windows can deny access during teardown. Recheck on the next activation.
            return;
        }
        finally
        {
            if (_exitWatch == watch) _exitWatch = null;
        }

        if (!watch.IsCancellationRequested) RefreshGameState();
    }

    private SteamInstallation RequireInstallation() =>
        _installation ?? throw new InvalidOperationException("Choose a Steam installation first.");

    internal static string RateLimitMessage(TimeSpan wait) =>
        $"mod.io request limit reached. Retrying in {Math.Ceiling(wait.TotalSeconds):N0} s…";

    private async Task<ModIoClient> OpenModIoClientAsync(IProgress<TimeSpan>? rateLimitProgress = null)
    {
        rateLimitProgress ??= new Progress<TimeSpan>(wait =>
        {
            if (IsBusy) Status = RateLimitMessage(wait);
        });
        return await _modIo.TryOpenAsync(rateLimitProgress)
            ?? throw new InvalidOperationException("Add a mod.io OAuth token or API key in Settings first.");
    }

    private async Task AddSelectionAsync(ModIoClient client, ModIoResolvedMod selection, bool savePendingDownload,
        Action? onFailure = null)
    {
        var mods = CurrentProfile.Mods.ToList();
        var downloaded = await PrepareSelectionAsync(client, selection, mods, savePendingDownload, onFailure);
        await SaveProfileAsync(CurrentProfile with { Mods = mods });
        Status = downloaded switch
        {
            false => "Selection saved. Add a read-only OAuth token in Settings, then apply the profile.",
            true when string.IsNullOrWhiteSpace(selection.File.Version) => $"{selection.Mod.Name} is in the profile.",
            _ => $"{selection.Mod.Name} {selection.File.Version} is in the profile.",
        };
    }

    private async Task<bool> PrepareSelectionAsync(ModIoClient client, ModIoResolvedMod selection,
        List<ProfileMod> mods, bool savePendingDownload, Action? onFailure = null)
    {
        var downloads = new Dictionary<string, ModIoResolvedMod>(StringComparer.OrdinalIgnoreCase);
        await PlanSelectionAsync(client, selection, mods, downloads);
        try
        {
            return await CacheSelectionsAsync(client, downloads, savePendingDownload);
        }
        catch (Exception exception) when (onFailure is not null &&
            exception is not ModIoException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } &&
            exception is HttpRequestException or IOException or UnauthorizedAccessException or
                TaskCanceledException { InnerException: TimeoutException })
        {
            onFailure();
            throw;
        }
    }

    private async Task PlanSelectionAsync(ModIoClient client, ModIoResolvedMod selection, List<ProfileMod> mods,
        Dictionary<string, ModIoResolvedMod> downloads, bool preserveDisabledDependencies = false)
    {
        var enableSelection = mods.FirstOrDefault(mod => mod.ModIoId == selection.Mod.Id)?.Enabled ?? true;
        var scheduled = new HashSet<long> { selection.Mod.Id };
        var pending = new Queue<ModIoResolvedMod>();
        pending.Enqueue(selection);
        while (pending.TryDequeue(out var resolved))
        {
            var entry = UpdatePlannedMod(resolved, mods, enableSelection, preserveDisabledDependencies);
            downloads.TryAdd(entry.ArchivePath, resolved);

            foreach (var id in resolved.DependencyIds)
            {
                if (!scheduled.Add(id)) continue;
                var dependency = mods.FirstOrDefault(mod => mod.ModIoId == id);
                if (NeedsDependencyDownload(dependency, downloads, preserveDisabledDependencies))
                {
                    pending.Enqueue(await client.ResolveAsync(id, dependency?.ModIoFileId));
                }
            }
        }

        if (preserveDisabledDependencies) return;
        mods.EnableKnownDependenciesFor(mods.Where(mod =>
            mod.Enabled && mod.ModIoId is long id && scheduled.Contains(id)));
    }

    private ProfileMod UpdatePlannedMod(ModIoResolvedMod resolved, List<ProfileMod> mods, bool enableSelection,
        bool preserveDisabledDependencies)
    {
        var index = mods.FindIndex(mod => mod.ModIoId == resolved.Mod.Id);
        Status = $"Preparing {resolved.Mod.Name}…";
        var path = RemoteCachePath(resolved);
        var existing = index < 0 ? null : mods[index];
        var enabled = preserveDisabledDependencies && existing is not null
            ? existing.Enabled
            : enableSelection || existing?.Enabled == true;
        var entry = new ProfileMod(existing?.Id ?? Guid.NewGuid(), resolved.Mod.Name, path, enabled,
            resolved.Mod.Id, resolved.File.Id, resolved.File.Version, resolved.Mod.ProfileUrl,
            resolved.DependencyIds.ToArray(), resolved.Mod.ApprovalCategory)
        {
            Summary = resolved.Mod.Summary,
        };
        if (index < 0) mods.Add(entry);
        else mods[index] = entry;
        return entry;
    }

    private static bool NeedsDependencyDownload(ProfileMod? dependency, Dictionary<string, ModIoResolvedMod> downloads,
        bool preserveDisabledDependencies) =>
        dependency is null || ((!preserveDisabledDependencies || dependency.Enabled) &&
            !downloads.ContainsKey(dependency.ArchivePath) && !File.Exists(dependency.ArchivePath));

    private async Task CompletePendingDownloadsAsync()
    {
        var profile = CurrentProfile;
        profile.EnsureEnabledDependencies(allowUnlisted: true);
        Status = "Checking the enabled mod archives…";
        var missing = await Task.Run(() => profile.Mods
            .Where(mod => mod.Enabled && !ModIoArchiveCache.IsUsable(mod.ArchivePath)).ToArray());
        var local = missing.FirstOrDefault(mod => mod.ModIoId is null);
        if (local is not null)
        {
            throw new InvalidDataException($"The cached archive for {local.Name} is missing or damaged. Import it again.");
        }

        if (missing.Length == 0 && profile.GetUnlistedDependencyIds().Count == 0) return;
        if (!HasApiKey && !HasOAuthToken)
        {
            throw new ModIoException("Connect to mod.io in Settings to download the missing or damaged profile files.");
        }

        using var client = await OpenModIoClientAsync();
        var mods = profile.Mods.ToList();
        var downloads = new Dictionary<string, ModIoResolvedMod>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in missing)
        {
            var current = mods.First(item => item.Id == mod.Id);
            if (downloads.ContainsKey(current.ArchivePath)) continue;

            var selection = await ResolveProfileDownloadAsync(client, current);
            await PlanSelectionAsync(client, selection, mods, downloads, preserveDisabledDependencies: true);
        }

        foreach (var id in (profile with { Mods = mods }).GetUnlistedDependencyIds())
        {
            if (mods.Any(mod => mod.ModIoId == id)) continue;

            var selection = await client.ResolveAsync(id);
            await PlanSelectionAsync(client, selection, mods, downloads, preserveDisabledDependencies: true);
        }

        var prepared = profile with { Mods = mods };
        prepared.EnsureEnabledDependencies();
        await CacheSelectionsAsync(client, downloads, savePendingDownload: false);
        await SaveProfileAsync(prepared);
    }

    private async Task<bool> CacheSelectionsAsync(ModIoClient client, Dictionary<string, ModIoResolvedMod> downloads,
        bool savePendingDownload)
    {
        if (downloads.Count == 0) return true;

        Status = $"Checking downloads for {downloads.Count} {(downloads.Count == 1 ? "mod" : "mods")}…";
        bool canDefer = savePendingDownload && !HasOAuthToken;
        int deferred = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = ModIoClient.MaximumParallelDownloads };
        await Parallel.ForEachAsync(downloads, options, async (job, token) =>
        {
            try
            {
                await CacheDownloadAsync(client, job.Value, job.Key, force: false, token);
            }
            catch (ModIoException exception) when (canDefer &&
                exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                Interlocked.Increment(ref deferred);
            }
            catch (ModIoException exception) when (exception.StatusCode is not HttpStatusCode.TooManyRequests)
            {
                throw new ModIoException($"{job.Value.Mod.Name}. {exception.Message}", exception.StatusCode);
            }
        });
        return deferred == 0;
    }

    private async Task<ModIoResolvedMod> ResolveProfileDownloadAsync(ModIoClient client, ProfileMod mod)
    {
        var id = mod.ModIoId!.Value;
        try
        {
            return await client.ResolveAsync(id, mod.ModIoFileId);
        }
        catch (ModIoException) when (mod.ModIoFileId is long fileId)
        {
            MarkDownloadFailed(id, fileId);
            throw;
        }
    }

    private async Task CacheDownloadAsync(ModIoClient client, ModIoResolvedMod selection, string path,
        bool force, CancellationToken cancellationToken)
    {
        try
        {
            if (force || !ModIoArchiveCache.IsUsable(path, cancellationToken))
            {
                await client.DownloadArchiveAsync(selection, path, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            MarkDownloadFailed(selection.Mod.Id, selection.File.Id);
            throw;
        }

        if (_failedDownloads.TryRemove((selection.Mod.Id, selection.File.Id), out _))
        {
            Interlocked.Increment(ref _downloadFailureVersion);
        }

        await client.CacheThumbnailAsync(selection.Mod, path, cancellationToken);
    }

    private void MarkDownloadFailed(long modId, long fileId)
    {
        if (_failedDownloads.TryAdd((modId, fileId), 0)) Interlocked.Increment(ref _downloadFailureVersion);
    }

    private static string RemoteCachePath(ModIoResolvedMod selection) =>
        Path.Combine(CacheDirectory, ModIoArchiveCache.VersionStem(selection.Mod.Id, selection.File.Id) +
            ArchiveExtension(selection.File.Name));

    private static string CacheLocalArchive(string path)
    {
        var extension = ArchiveExtension(path);
        var temporaryPath = Path.Combine(CacheDirectory, $"import-{Guid.NewGuid():N}{extension}");
        try
        {
            File.Copy(path, temporaryPath);
            ValidateArchive(temporaryPath);
            string hash;
            using (var stream = File.OpenRead(temporaryPath))
            {
                hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }

            var destination = Path.Combine(CacheDirectory, $"local-{hash}{extension}");
            File.Move(temporaryPath, destination, overwrite: true);
            return destination;
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static string ArchiveExtension(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".zip" => ".zip",
        ".pak" => ".pak",
        _ => throw new InvalidDataException("Only PAK files and ZIPs containing a PAK are supported.")
    };

    private static void ValidateArchive(string path)
    {
        using var archive = ModArchive.Open(path);
    }

    private Task EditModsAsync(Func<ModProfile, ModProfile> edit) => RunAsync(async () =>
    {
        await SaveProfileAsync(edit(CurrentProfile));
        Status = "Profile saved. Apply to update the game.";
    });

    private Task SaveProfileAsync(ModProfile profile) => SaveCollectionAsync(_collection.WithBuildProfile(profile));

    private async Task SaveSettingsAsync(AppSettings settings)
    {
        await _settingsStore.SaveAsync(settings);
        _settings = settings;
        Notify(nameof(DisableBuiltInModding));
        Notify(nameof(ShowLobbyModList));
        Notify(nameof(LookupLobbyMods));
        Notify(nameof(ShowWhatsNew));
    }

    private async Task SaveCollectionAsync(ModProfileCollection collection)
    {
        if (!IsInitialized) throw new InvalidOperationException("Load the saved profiles before making changes.");
        await _profileArtwork.WaitAsync();
        try
        {
            if (!await _profiles.SaveAsync(collection)) _cacheCleanupIncomplete = true;
            UpdateCollection(collection);
        }
        finally
        {
            _profileArtwork.Release();
        }
    }

    private void UpdateCollection(ModProfileCollection collection)
    {
        bool profileChanged = _collection.ActiveProfileId != collection.ActiveProfileId;
        _collection = collection;
        var options = collection.Profiles.Select(profile => new ModProfileOption(profile.Id, profile.Name)).ToArray();
        if (!Profiles.SequenceEqual(options)) ReplaceItems(Profiles, options);
        if (profileChanged || !ProfileMods.SequenceEqual(collection.ActiveProfile.Mods))
        {
            _profileModIds = collection.ActiveProfile.Mods.Select(mod => mod.ModIoId).OfType<long>().ToHashSet();
            ReplaceItems(ProfileMods, collection.ActiveProfile.Mods);
            Notify(nameof(ProfileMods));
        }
        Notify(nameof(ActiveProfileId));
        Notify(nameof(ActiveProfileName));
        Notify(nameof(AppliedProfileName));
    }

    private async Task RunAsync(Func<Task> action)
    {
        int previousDownloadFailureVersion = DownloadFailureVersion;
        IsBusy = true;
        try
        {
            await action();
        }
        finally
        {
            if (_cacheCleanupIncomplete)
            {
                _cacheCleanupIncomplete = false;
                Status += " Some unused files remain. Retry cleanup in Settings.";
            }
            if (previousDownloadFailureVersion != DownloadFailureVersion) Notify(nameof(DownloadFailureVersion));
            Notify(nameof(HasInstallation));
            Notify(nameof(InstallationPath));
            Notify(nameof(HasOAuthToken));
            Notify(nameof(HasApiKey));
            Notify(nameof(IsApplied));
            Notify(nameof(IsGamePatched));
            Notify(nameof(AppliedProfileName));
            IsBusy = false;
        }
    }

    private static void ReplaceItems<T>(ObservableCollection<T> collection, IEnumerable<T> items)
    {
        collection.Clear();
        foreach (var item in items) collection.Add(item);
    }

    private void Notify([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
