using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Molly.Core.Steam;

public sealed class ModDeployment
{
    internal const string ModPakName = "mods_P.pak";
    private readonly string _journalDirectory;
    private readonly Action _ensureGameClosed;

    public ModDeployment(string dataDirectory)
        : this(dataDirectory, SteamInstallation.EnsureGameClosed)
    {
    }

    internal ModDeployment(string dataDirectory, Action ensureGameClosed)
    {
        _journalDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "deployment");
        _ensureGameClosed = ensureGameClosed;
    }

    public bool IsApplied(SteamInstallation installation) => GetAppliedLobbyTag(installation).HasValue;

    public bool IsGamePatched(SteamInstallation installation) => DrgModdingPatch.IsPatched(installation);

    // Steam can update or verify the executable while Molly is already open.
    public bool PrepareGameLaunch(SteamInstallation installation, bool disableBuiltInModding)
    {
        if (!disableBuiltInModding) return false;
        var deployment = GetPaths(installation);
        if (!File.Exists(deployment.Journal)) return false;
        using var deploymentLock = AcquireLock(deployment);
        if (!GetAppliedLobbyTag(deployment).HasValue) return false;

        // Synchronize validates an existing patch and backup or verifies both sides of the swap.
        DrgModdingPatch.Synchronize(installation, true, _ensureGameClosed);
        return true;
    }

    internal void EnsureGameClosed() => _ensureGameClosed();

    public bool SynchronizeGamePatch(SteamInstallation installation, bool disableBuiltInModding)
    {
        var deployment = GetPaths(installation);
        using var deploymentLock = AcquireLock(deployment);
        if (disableBuiltInModding && !GetAppliedLobbyTag(deployment).HasValue)
            return false;

        return DrgModdingPatch.Synchronize(installation, disableBuiltInModding, _ensureGameClosed);
    }

    public bool RestorePatchForMissingPak(SteamInstallation installation)
    {
        var deployment = GetPaths(installation);
        using var deploymentLock = AcquireLock(deployment);
        var state = ReadState(deployment.Journal);
        if (state.CurrentHash is null && state.PendingHash is null) return false;
        using var installed = TryOpenRead(deployment.Target);
        return installed is null && DrgModdingPatch.Synchronize(installation, false, _ensureGameClosed);
    }

    internal bool? GetAppliedLobbyTag(SteamInstallation installation) => GetAppliedLobbyTag(GetPaths(installation));

    private static bool? GetAppliedLobbyTag(DeploymentPaths deployment)
    {
        var state = ReadState(deployment.Journal);
        using var pack = TryOpenRead(deployment.Target);
        if (pack is null)
            return null;

        var installedHash = Convert.ToHexString(SHA256.HashData(pack));
        if (installedHash == state.CurrentHash)
            return !state.CurrentVerifiedOnly;
        if (installedHash != state.PendingHash || state.TransactionId is not { } transactionId)
            return null;

        using var backup = TryOpenRead(deployment.Backup(transactionId));
        var backupHash = backup is null ? null : Convert.ToHexString(SHA256.HashData(backup));
        return backupHash == state.CurrentHash ? !state.PendingVerifiedOnly : null;
    }

    public (bool IsApplied, bool LobbyNamePending) CheckOnStartup(SteamInstallation installation, bool gameRunning)
    {
        if (gameRunning) return (IsApplied(installation), false);

        var deployment = GetPaths(installation);
        if (!File.Exists(deployment.Journal)) return (false, false);

        using var deploymentLock = AcquireLock(deployment);
        var lobbyTag = GetAppliedLobbyTag(deployment);
        // A missing PAK can leave our prefix behind. Leave another manager's PAK and name alone.
        if (lobbyTag is null && File.Exists(deployment.Target)) return (false, false);

        try
        {
            SynchronizeLobbyName(deployment, tagged: lobbyTag == true);
            return (lobbyTag.HasValue, false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or JsonException or InvalidOperationException)
        {
            // A locked settings file or a game starting mid-check must not hide an applied profile.
            return (lobbyTag.HasValue, true);
        }
    }

    public Task ApplyAsync(SteamInstallation installation, string stagedPakPath, CancellationToken cancellationToken = default) =>
        ApplyAsync(installation, stagedPakPath, verifiedOnly: false, cancellationToken);

    public Task ApplyAsync(SteamInstallation installation, string stagedPakPath, bool verifiedOnly,
        CancellationToken cancellationToken = default) =>
        ApplyAsync(installation, stagedPakPath, verifiedOnly, disableBuiltInModding: false, cancellationToken);

    public async Task ApplyAsync(SteamInstallation installation, string stagedPakPath, bool verifiedOnly,
        bool disableBuiltInModding,
        CancellationToken cancellationToken = default)
    {
        var deployment = GetPaths(installation);
        var source = Path.GetFullPath(stagedPakPath);
        if (SamePath(source, deployment.Target) || SamePath(source, installation.GamePakPath))
            throw new InvalidOperationException("The staged PAK must be separate from the stock and deployed game files.");

        _ensureGameClosed();
        using var deploymentLock = AcquireLock(deployment);
        var state = await RecoverAsync(deployment, await ReadStateAsync(deployment.Journal, cancellationToken), cancellationToken);
        var previousHash = await ReadOwnedHashAsync(deployment, state, cancellationToken);

        var transactionId = Guid.NewGuid().ToString("N");
        var staging = deployment.Staging(transactionId);
        try
        {
            await CopyPakAsync(source, staging, cancellationToken);
            var nextHash = await HashFileAsync(staging, cancellationToken)
                ?? throw new IOException("The staged PAK disappeared before deployment.");
            if (nextHash == previousHash)
            {
                await Task.Run(() => DrgModdingPatch.Synchronize(installation, disableBuiltInModding, _ensureGameClosed), cancellationToken);
                if (state.CurrentVerifiedOnly != verifiedOnly || state.GamePakPath is null)
                    await WriteStateAsync(deployment.Journal, state with
                    {
                        CurrentVerifiedOnly = verifiedOnly,
                        GamePakPath = Path.GetFullPath(installation.GamePakPath)
                    }, cancellationToken);
                SynchronizeLobbyName(deployment, tagged: !verifiedOnly);
                return;
            }

            var pending = new DeploymentState(previousHash, nextHash, transactionId,
                state.CurrentVerifiedOnly, verifiedOnly, Path.GetFullPath(installation.GamePakPath));
            await WriteStateAsync(deployment.Journal, pending, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            _ensureGameClosed();

            await SwapWithPatchAsync(installation, disableBuiltInModding, () =>
            {
                if (previousHash is null)
                    File.Move(staging, deployment.Target);
                else
                    File.Replace(staging, deployment.Target, deployment.Backup(transactionId));
            }, cancellationToken);

            await RecoverAsync(deployment, pending, CancellationToken.None);
            SynchronizeLobbyName(deployment, tagged: !verifiedOnly);
        }
        finally
        {
            DeleteTemporaryFile(staging);
        }
    }

    public async Task DisableAsync(SteamInstallation installation, CancellationToken cancellationToken = default)
    {
        // Steam can remove its stock archive while leaving the files Molly owns in place.
        var deployment = GetPaths(installation, requireStock: false);
        _ensureGameClosed();
        using var deploymentLock = AcquireLock(deployment);
        var state = await RecoverAsync(deployment, await ReadStateAsync(deployment.Journal, cancellationToken), cancellationToken);
        var previousHash = await ReadOwnedHashAsync(deployment, state, cancellationToken);
        if (previousHash is null)
        {
            await Task.Run(() => DrgModdingPatch.Synchronize(installation, false, _ensureGameClosed), cancellationToken);
            if (state.CurrentHash is not null)
                await WriteStateAsync(deployment.Journal, new DeploymentState(GamePakPath: state.GamePakPath), cancellationToken);
            SynchronizeLobbyName(deployment, tagged: false);
            return;
        }

        var transactionId = Guid.NewGuid().ToString("N");
        var pending = new DeploymentState(previousHash, TransactionId: transactionId,
            CurrentVerifiedOnly: state.CurrentVerifiedOnly, GamePakPath: state.GamePakPath);
        await WriteStateAsync(deployment.Journal, pending, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        _ensureGameClosed();
        await SwapWithPatchAsync(installation, false, () => File.Move(deployment.Target, deployment.Backup(transactionId)),
            cancellationToken);
        await RecoverAsync(deployment, pending, CancellationToken.None);
        SynchronizeLobbyName(deployment, tagged: false);
    }

    private Task SwapWithPatchAsync(SteamInstallation installation, bool disableBuiltInModding, Action swap,
        CancellationToken cancellationToken) => Task.Run(() =>
    {
        bool changed = DrgModdingPatch.Synchronize(installation, disableBuiltInModding, _ensureGameClosed);
        try
        {
            _ensureGameClosed();
            swap();
        }
        catch
        {
            if (changed) DrgModdingPatch.Synchronize(installation, !disableBuiltInModding, _ensureGameClosed);
            throw;
        }
    }, cancellationToken);

    private void SynchronizeLobbyName(DeploymentPaths deployment, bool tagged)
    {
        var paks = new DirectoryInfo(deployment.Directory);
        if (!paks.Name.Equals("Paks", StringComparison.OrdinalIgnoreCase) ||
            paks.Parent is not { Parent: { } game } content ||
            !content.Name.Equals("Content", StringComparison.OrdinalIgnoreCase))
            return;

        _ensureGameClosed();
        var config = Path.Combine(game.FullName, "Saved", "Config", "WindowsNoEditor", "GameUserSettings.ini");
        DrgLobbyName.Synchronize(config, deployment.Journal + ".lobby.json", tagged);
    }

    private async Task<DeploymentState> RecoverAsync(DeploymentPaths deployment, DeploymentState state,
        CancellationToken cancellationToken)
    {
        if (state.TransactionId is not { } transactionId)
            return state;

        var backup = deployment.Backup(transactionId);
        var installedHash = await HashFileAsync(deployment.Target, cancellationToken);
        var backupHash = await HashFileAsync(backup, cancellationToken);

        if (backupHash is not null && backupHash != state.CurrentHash)
        {
            // A second tool can change the target between the ownership check and the filesystem swap.
            // File.Replace or File.Move captured that file, so restore it only over our own pending output.
            _ensureGameClosed();
            if (installedHash is null)
                File.Move(backup, deployment.Target);
            else if (installedHash == state.PendingHash)
                File.Replace(backup, deployment.Target, destinationBackupFileName: null);
            else
                throw new InvalidOperationException($"The mod PAK changed during deployment. Its previous contents are preserved at {backup}.");

            await WriteStateAsync(deployment.Journal, new DeploymentState(), CancellationToken.None);
            throw ForeignPak();
        }

        DeploymentState completed;
        if (installedHash == state.PendingHash && backupHash == state.CurrentHash)
        {
            completed = new DeploymentState(state.PendingHash, CurrentVerifiedOnly: state.PendingVerifiedOnly);
        }
        else if (installedHash == state.CurrentHash && backupHash is null)
        {
            // The journal reached disk, but its file operation did not happen.
            completed = new DeploymentState(state.CurrentHash, CurrentVerifiedOnly: state.CurrentVerifiedOnly);
        }
        else if (installedHash is null && backupHash is not null)
        {
            // Preserve a captured previous version if a replacement did not leave a target behind.
            _ensureGameClosed();
            File.Move(backup, deployment.Target);
            completed = new DeploymentState(state.CurrentHash, CurrentVerifiedOnly: state.CurrentVerifiedOnly);
        }
        else
        {
            throw ForeignPak();
        }

        // Retain the location until the other deployment journals and lobby receipt are cleared.
        completed = completed with { GamePakPath = state.GamePakPath };
        await WriteStateAsync(deployment.Journal, completed, CancellationToken.None);
        DeleteTemporaryFile(deployment.Staging(transactionId));
        DeleteTemporaryFile(backup);
        return completed;
    }

    private static async Task<string?> ReadOwnedHashAsync(DeploymentPaths deployment, DeploymentState state,
        CancellationToken cancellationToken)
    {
        var installedHash = await HashFileAsync(deployment.Target, cancellationToken);
        if (installedHash is not null && installedHash != state.CurrentHash)
            throw ForeignPak();

        return installedHash;
    }

    internal string JournalPath(SteamInstallation installation) => GetPaths(installation, requireStock: false).Journal;

    private DeploymentPaths GetPaths(SteamInstallation installation, bool requireStock = true)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var stockPak = Path.GetFullPath(installation.GamePakPath);
        if (!Path.GetFileName(stockPak).Equals(SteamInstallation.GamePakName, StringComparison.OrdinalIgnoreCase) ||
            (requireStock && !File.Exists(stockPak)))
            throw new FileNotFoundException($"Choose Steam's {SteamInstallation.GamePakName} before deploying mods.", stockPak);

        var directory = Path.GetDirectoryName(stockPak)!;
        var target = Path.Combine(directory, ModPakName);
        var normalized = OperatingSystem.IsWindows() ? target.ToUpperInvariant() : target;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return new DeploymentPaths(directory, target, Path.Combine(_journalDirectory, $"{key}.json"));
    }

    private FileStream AcquireLock(DeploymentPaths deployment)
    {
        Directory.CreateDirectory(_journalDirectory);
        return new FileStream(deployment.Journal + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static async Task CopyPakAsync(string source, string destination, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length == 0)
            throw new InvalidDataException("The staged mod PAK is empty.");

        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await input.CopyToAsync(output, cancellationToken);
        await output.FlushAsync(cancellationToken);
    }

    private static async Task<string?> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = TryOpenRead(path, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return stream is null ? null : Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    private static FileStream? TryOpenRead(string path, FileOptions options = FileOptions.None,
        FileShare sharing = FileShare.Read)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Molly will not change a linked deployment file: {path}.");
            return new FileStream(path, FileMode.Open, FileAccess.Read, sharing, 81920, options);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal static DeploymentState ReadState(string path)
    {
        using var stream = OpenJournal(path);
        return stream is null ? new DeploymentState() :
            ValidateState(JsonSerializer.Deserialize(stream, DeploymentJsonContext.Default.DeploymentState));
    }

    private static async Task<DeploymentState> ReadStateAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = OpenJournal(path, FileOptions.Asynchronous);
        return stream is null ? new DeploymentState() :
            ValidateState(await JsonSerializer.DeserializeAsync(stream, DeploymentJsonContext.Default.DeploymentState,
                cancellationToken));
    }

    private static FileStream? OpenJournal(string path, FileOptions options = FileOptions.None)
    {
        var stream = TryOpenRead(path, options, FileShare.Read | FileShare.Delete);
        // A Windows path may contain up to 32,767 characters, escaped as \uXXXX in JSON.
        if (stream is not null && stream.Length > 256 * 1024)
        {
            stream.Dispose();
            throw new InvalidDataException("The Molly deployment journal is too large.");
        }

        return stream;
    }

    private static DeploymentState ValidateState(DeploymentState? state)
    {
        static bool IsHashOrNull(string? value) => value is null ||
            value.Length == 64 && value.All(static character => character is >= '0' and <= '9' or >= 'A' and <= 'F');

        if (state is null || !IsHashOrNull(state.CurrentHash) || !IsHashOrNull(state.PendingHash) ||
            state.TransactionId is null && state.PendingHash is not null ||
            state.TransactionId is not null && (!Guid.TryParseExact(state.TransactionId, "N", out _) ||
                state.CurrentHash is null && state.PendingHash is null))
            throw new InvalidDataException("The Molly deployment journal is invalid. The game files were left untouched.");

        return state;
    }

    private static async Task WriteStateAsync(string path, DeploymentState state, CancellationToken cancellationToken)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, state, DeploymentJsonContext.Default.DeploymentState, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            DeleteTemporaryFile(temporary);
        }
    }

    private static void DeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // The transaction's durable state already records which game file to preserve.
        }
        catch (UnauthorizedAccessException)
        {
            // An unremoved temporary file does not affect the deployed PAK.
        }
    }

    private static bool SamePath(string path, string other) => path.Equals(Path.GetFullPath(other),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static InvalidOperationException ForeignPak() => new(
        $"{ModPakName} has been changed or belongs to another mod manager. Remove it through its owner before continuing.");

    private sealed record DeploymentPaths(string Directory, string Target, string Journal)
    {
        public string Staging(string id) => Path.Combine(Directory, $".molly-{id}.staged.tmp");
        public string Backup(string id) => Path.Combine(Directory, $".molly-{id}.previous.tmp");
    }
}

internal sealed record DeploymentState(string? CurrentHash = null, string? PendingHash = null, string? TransactionId = null,
    bool CurrentVerifiedOnly = false, bool PendingVerifiedOnly = false, string? GamePakPath = null);

[JsonSerializable(typeof(DeploymentState))]
[JsonSerializable(typeof(LobbyNameReceipt))]
internal sealed partial class DeploymentJsonContext : JsonSerializerContext;
