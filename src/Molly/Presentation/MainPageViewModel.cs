using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Molly.Core.Integration;
using Molly.Core.ModIo;
using Molly.Core.Profiles;
using Molly.Core.Steam;

namespace Molly.Presentation;

public sealed class MainPageViewModel : INotifyPropertyChanged
{
    private static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Molly");
    private static readonly string CacheDirectory = Path.Combine(DataDirectory, "Archives");
    private readonly CredentialStore _credentials = new(Path.Combine(DataDirectory, "Credentials"));
    private readonly ProfileStore _profiles = new(DataDirectory);
    private readonly ModDeployment _deployment = new(DataDirectory);
    private ModProfile _profile = ModProfile.CreateDefault();
    private SteamInstallation? _installation;
    private bool _initialized;
    private bool _isApplied;
    private string _status = "Reading Steam installation…";
    private bool _isBusy;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<ProfileMod> ProfileMods { get; } = [];
    public ObservableCollection<ModIoMod> SearchResults { get; } = [];
    public string ActiveProfileName => _profile.Name;
    public string InstallationPath => _installation?.GamePakPath ?? string.Empty;
    public bool HasInstallation => _installation is not null;
    public bool HasOAuthToken => _credentials.Contains(ModIoCredentialKind.OAuthToken);
    public bool HasApiKey => _credentials.Contains(ModIoCredentialKind.ApiKey);
    public bool IsApplied => _isApplied;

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

    public Task InitializeAsync() => RunAsync(async () =>
    {
        if (_initialized) return;

        _profile = await _profiles.LoadAsync();
        _installation = await Task.Run(() => File.Exists(_profile.GamePakPath)
            ? SteamInstallation.FromPakPath(_profile.GamePakPath!)
            : SteamInstallation.Discover());
        await RefreshAppliedAsync();
        ReplaceItems(ProfileMods, _profile.Mods);
        Notify(nameof(ActiveProfileName));
        _initialized = true;
        Status = _installation is null ? "Choose your Steam game archive to apply mods." : "Ready.";
    });

    public Task SelectInstallationAsync(string pakPath) => RunAsync(async () =>
    {
        var installation = SteamInstallation.FromPakPath(pakPath);
        Status = "Checking the Steam game archive…";
        await Task.Run(() =>
        {
            using var archive = ModArchive.Open(installation.GamePakPath);
            if (!archive.Contains("FSD/AssetRegistry.bin"))
            {
                throw new InvalidDataException("The selected PAK is missing DRG’s Asset Registry.");
            }
        });

        await SaveProfileAsync(_profile with { GamePakPath = installation.GamePakPath });
        _installation = installation;
        await RefreshAppliedAsync();
        Status = "Steam installation selected.";
    });

    public Task ImportLocalAsync(IEnumerable<string> paths) => RunAsync(async () =>
    {
        var mods = _profile.Mods.ToList();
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

        await SaveProfileAsync(_profile with { Mods = mods });
        Status = added == 0 ? "Those archives are already in the profile." : $"Added {added} local {(added == 1 ? "mod" : "mods")}.";
    });

    public Task AddLinkAsync(string url) => RunAsync(async () =>
    {
        using var client = await OpenModIoClientAsync();
        Status = "Resolving mod.io link…";
        await AddSelectionAsync(client, await client.ResolveAsync(url), savePendingDownload: true);
    });

    public Task SearchAsync(string query) => RunAsync(async () =>
    {
        using var client = await OpenModIoClientAsync();
        Status = "Searching mod.io…";
        var results = await client.SearchAsync(query);
        ReplaceItems(SearchResults, results);
        Status = results.Count == 0 ? "No mods match this search." : $"Found {results.Count} {(results.Count == 1 ? "mod" : "mods")}.";
    });

    public async Task<IReadOnlyList<ModIoFile>> GetRemoteFilesAsync(long modId)
    {
        using var client = await OpenModIoClientAsync();
        return await client.GetFilesAsync(modId);
    }

    public Task AddRemoteAsync(long modId, long? fileId = null) => RunAsync(async () =>
    {
        using var client = await OpenModIoClientAsync();
        Status = "Resolving mod version…";
        await AddSelectionAsync(client, await client.ResolveAsync(modId, fileId), savePendingDownload: true);
    });

    public Task SetEnabledAsync(Guid modId, bool enabled) => EditModsAsync(mods =>
    {
        var index = mods.FindIndex(mod => mod.Id == modId);
        if (index < 0) return;

        if (!enabled) EnsureNotRequired(mods, mods[index]);
        mods[index] = mods[index] with { Enabled = enabled };
        if (enabled) EnableKnownDependencies(mods, mods[index]);
    });

    public Task RemoveAsync(Guid modId) => EditModsAsync(mods =>
    {
        var index = mods.FindIndex(mod => mod.Id == modId);
        if (index < 0) return;

        EnsureNotRequired(mods, mods[index]);
        mods.RemoveAt(index);
    });

    public Task MoveAsync(Guid modId, int offset) => EditModsAsync(mods =>
    {
        var index = mods.FindIndex(mod => mod.Id == modId);
        var destination = index + offset;
        if (index >= 0 && destination >= 0 && destination < mods.Count)
        {
            var selected = mods[index];
            mods.RemoveAt(index);
            mods.Insert(destination, selected);
        }
    });

    public Task SaveCredentialAsync(ModIoCredentialKind kind, string value) => RunAsync(async () =>
    {
        await _credentials.StoreAsync(kind, value);
        Status = "mod.io credential saved.";
    });

    public Task RemoveCredentialAsync(ModIoCredentialKind kind) => RunAsync(() =>
    {
        _credentials.Remove(kind);
        Status = "mod.io credential removed.";
        return Task.CompletedTask;
    });

    public Task ApplyAsync() => RunAsync(async () =>
    {
        var installation = RequireInstallation();
        SteamInstallation.EnsureGameClosed();
        await CompletePendingDownloadsAsync();
        var staging = Path.Combine(DataDirectory, "Staging");
        Directory.CreateDirectory(staging);
        var archive = Path.Combine(staging, $"{Guid.NewGuid():N}.pak");
        try
        {
            Status = "Building and validating the mod PAK…";
            var snapshot = _profile;
            var result = await Task.Run(() => new DrgPackageBuilder().Build(installation.GamePakPath, snapshot, archive));
            Status = "Applying the verified PAK…";
            await _deployment.ApplyAsync(installation, archive);
            _isApplied = true;
            Status = result.Warnings.Count == 0
                ? $"Applied {result.ModCount} {(result.ModCount == 1 ? "mod" : "mods")} to Steam."
                : $"Applied {result.ModCount} mods. {result.Warnings[0]}";
        }
        finally
        {
            File.Delete(archive);
        }
    });

    public Task DisableAsync() => RunAsync(async () =>
    {
        await _deployment.DisableAsync(RequireInstallation());
        _isApplied = false;
        Status = "Molly’s mod archive is disabled.";
    });

    public void LaunchGame()
    {
        RequireInstallation().Launch();
        Status = "Launch requested in Steam.";
    }

    private SteamInstallation RequireInstallation() =>
        _installation ?? throw new InvalidOperationException("Choose a Steam installation first.");

    private async Task RefreshAppliedAsync()
    {
        var installation = _installation;
        _isApplied = installation is not null && await Task.Run(() => _deployment.IsApplied(installation));
    }

    private async Task<ModIoClient> OpenModIoClientAsync()
    {
        var oauth = await _credentials.ReadAsync(ModIoCredentialKind.OAuthToken);
        var apiKey = await _credentials.ReadAsync(ModIoCredentialKind.ApiKey);
        if (apiKey is not null) return new ModIoClient(apiKey, oauth);
        if (oauth is not null) return new ModIoClient(oauth);

        throw new InvalidOperationException("Add a mod.io OAuth token or API key in Settings first.");
    }

    private async Task AddSelectionAsync(ModIoClient client, ModIoResolvedMod selection, bool savePendingDownload)
    {
        var mods = _profile.Mods.ToList();
        var scheduled = new HashSet<long> { selection.Mod.Id };
        var pending = new Queue<ModIoResolvedMod>();
        pending.Enqueue(selection);
        Directory.CreateDirectory(CacheDirectory);
        while (pending.TryDequeue(out var resolved))
        {
            var index = mods.FindIndex(mod => mod.ModIoId == resolved.Mod.Id);
            Status = $"Preparing {resolved.Mod.Name}…";
            var extension = ArchiveExtension(resolved.File.Name);
            var path = Path.Combine(CacheDirectory, $"modio-{resolved.Mod.Id}-{resolved.File.Id}{extension}");
            var entry = new ProfileMod(index < 0 ? Guid.NewGuid() : mods[index].Id, resolved.Mod.Name, path, true,
                resolved.Mod.Id, resolved.File.Id, resolved.File.Version, resolved.Mod.ProfileUrl,
                resolved.DependencyIds.ToArray());
            if (index < 0) mods.Add(entry);
            else mods[index] = entry;

            try
            {
                await CacheRemoteArchiveAsync(client, resolved, path);
            }
            catch (ModIoException ex) when (savePendingDownload && !HasOAuthToken &&
                ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                await SaveProfileAsync(_profile with { Mods = mods });
                Status = "Selection saved. Add a read-only OAuth token in Settings, then apply the profile.";
                return;
            }

            foreach (var id in resolved.DependencyIds)
            {
                if (!scheduled.Add(id)) continue;
                var existing = mods.FindIndex(mod => mod.ModIoId == id);
                if (existing >= 0 && File.Exists(mods[existing].ArchivePath))
                {
                    mods[existing] = mods[existing] with { Enabled = true };
                }
                else
                {
                    pending.Enqueue(await client.ResolveAsync(id, existing < 0 ? null : mods[existing].ModIoFileId));
                }
            }
        }

        await SaveProfileAsync(_profile with { Mods = mods });
        Status = $"{selection.Mod.Name} is in the profile.";
    }

    private async Task CompletePendingDownloadsAsync()
    {
        var missing = _profile.Mods.Where(mod => mod.Enabled && !File.Exists(mod.ArchivePath)).ToArray();
        if (missing.Length == 0) return;

        var local = missing.FirstOrDefault(mod => mod.ModIoId is null);
        if (local is not null)
        {
            throw new FileNotFoundException($"The cached archive for {local.Name} is missing. Import it again.");
        }

        using var client = await OpenModIoClientAsync();
        foreach (var mod in missing)
        {
            if (File.Exists(mod.ArchivePath)) continue;

            var selection = await client.ResolveAsync(mod.ModIoId!.Value, mod.ModIoFileId);
            await AddSelectionAsync(client, selection, savePendingDownload: false);
        }
    }

    private static async Task CacheRemoteArchiveAsync(ModIoClient client, ModIoResolvedMod resolved, string path)
    {
        if (File.Exists(path))
        {
            await Task.Run(() => ValidateArchive(path));
            return;
        }

        var staged = Path.Combine(CacheDirectory, $"modio-{Guid.NewGuid():N}{Path.GetExtension(path)}");
        try
        {
            await client.DownloadAsync(resolved, staged);
            await Task.Run(() => ValidateArchive(staged));
            File.Move(staged, path, overwrite: false);
        }
        finally
        {
            File.Delete(staged);
        }
    }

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
            if (!File.Exists(destination)) File.Move(temporaryPath, destination);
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

    private static void EnsureNotRequired(List<ProfileMod> mods, ProfileMod selected)
    {
        if (selected.ModIoId is not long id) return;

        var dependent = mods.FirstOrDefault(mod => mod.Id != selected.Id && mod.Enabled &&
            mod.RequiredModIoIds?.Contains(id) == true);
        if (dependent is not null)
        {
            throw new InvalidOperationException($"{dependent.Name} requires {selected.Name}. Disable the dependent mod first.");
        }
    }

    private static void EnableKnownDependencies(List<ProfileMod> mods, ProfileMod selected)
    {
        var pending = new Queue<long>(selected.RequiredModIoIds ?? []);
        var visited = new HashSet<long>();
        while (pending.TryDequeue(out var id))
        {
            if (!visited.Add(id)) continue;

            var index = mods.FindIndex(mod => mod.ModIoId == id);
            if (index < 0) continue;

            var dependency = mods[index];
            mods[index] = dependency with { Enabled = true };
            foreach (var next in dependency.RequiredModIoIds ?? []) pending.Enqueue(next);
        }
    }

    private Task EditModsAsync(Action<List<ProfileMod>> edit) => RunAsync(async () =>
    {
        var mods = _profile.Mods.ToList();
        edit(mods);
        await SaveProfileAsync(_profile with { Mods = mods });
        Status = "Profile saved. Apply to update the game.";
    });

    private async Task SaveProfileAsync(ModProfile profile)
    {
        await _profiles.SaveAsync(profile);
        _profile = profile;
        if (!ProfileMods.SequenceEqual(profile.Mods)) ReplaceItems(ProfileMods, profile.Mods);
        Notify(nameof(ActiveProfileName));
    }

    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        try
        {
            await action();
        }
        finally
        {
            Notify(nameof(HasInstallation));
            Notify(nameof(InstallationPath));
            Notify(nameof(HasOAuthToken));
            Notify(nameof(HasApiKey));
            Notify(nameof(IsApplied));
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
