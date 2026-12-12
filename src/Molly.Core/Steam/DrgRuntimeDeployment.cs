using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Molly.Core.Profiles;

namespace Molly.Core.Steam;

/// <summary>Installs the NativeAOT library and private configuration for Molly's UE4SS mod.</summary>
public sealed class DrgRuntimeDeployment
{
    internal const string ModDirectory = "ue4ss/Mods/Molly";
    internal const string RuntimeDllName = ModDirectory + "/Molly.Runtime.dll";
    internal const string ConfigurationName = ModDirectory + "/Molly.Runtime.json";

    private readonly string _journalDirectory;
    private readonly Action _ensureGameClosed;

    public DrgRuntimeDeployment(string dataDirectory)
        : this(dataDirectory, SteamInstallation.EnsureGameClosed)
    {
    }

    internal DrgRuntimeDeployment(string dataDirectory, Action ensureGameClosed)
    {
        _journalDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "deployment");
        _ensureGameClosed = ensureGameClosed;
    }

    public bool IsInstalled(SteamInstallation installation)
    {
        var paths = GetPaths(installation);
        var state = ReadState(paths.Journal);
        return state.TransactionId is null && state.DllHash is not null && HashFile(paths.Dll) == state.DllHash &&
            state.ConfigurationHash is not null && HashFile(paths.Configuration) == state.ConfigurationHash;
    }

    public void EnsureCanApply(SteamInstallation installation)
    {
        var legacy = GetPaths(installation, legacy: true);
        if (File.Exists(legacy.Journal))
        {
            using var legacyLock = AcquireLock(legacy);
            ReadOwnedFiles(legacy, removing: true);
        }
        var paths = GetPaths(installation);
        using var deploymentLock = AcquireLock(paths);
        ReadOwnedFiles(paths, removing: false);
    }

    public Task ApplyAsync(SteamInstallation installation, ReadOnlyMemory<byte> runtimeBytes,
        IEnumerable<ProfileMod> mods, bool publishLobbyMods, bool lookupLobbyMods, string? apiKey,
        CancellationToken cancellationToken = default, Guid? lookupSession = null, Func<Task>? deployProfile = null) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (runtimeBytes.IsEmpty) throw new InvalidDataException("Molly's UE4SS runtime DLL is empty.");

        var enabledMods = mods.Where(mod => mod.Enabled && mod.ModIoId is > 0)
            .DistinctBy(mod => mod.ModIoId)
            .ToArray();
        var payload = SteamModListReporter.BuildPayload(enabledMods.Select(mod =>
            (mod.ModIoId!.Value, mod.Version)));
        var publish = publishLobbyMods && payload is not null;
        var protectedKey = lookupLobbyMods && !string.IsNullOrWhiteSpace(apiKey) ? RuntimeSecret.Protect(apiKey) : null;
        var configuration = new DrgRuntimeConfiguration(publish, lookupLobbyMods, publish ? payload! : "", protectedKey,
            protectedKey is null ? null : lookupSession);
        var configBytes = JsonSerializer.SerializeToUtf8Bytes(configuration, DrgRuntimeJsonContext.Default.DrgRuntimeConfiguration);
        return DeployAsync(installation, runtimeBytes, configBytes, deployProfile, cancellationToken);
    }, cancellationToken);

    public Task RemoveAsync(SteamInstallation installation, CancellationToken cancellationToken = default,
        Func<Task>? deployProfile = null) => Task.Run(() =>
            DeployAsync(installation, default, default, deployProfile, cancellationToken), cancellationToken);

    private Task DeployAsync(SteamInstallation installation, ReadOnlyMemory<byte> dll, ReadOnlyMemory<byte> config,
        Func<Task>? deployProfile, CancellationToken cancellationToken)
    {
        // Keep both generations recoverable until the PAK and game patch have succeeded.
        var legacy = GetPaths(installation, legacy: true);
        return File.Exists(legacy.Journal)
            ? SwapPairAsync(legacy, default, default, UpdateRuntimeAsync, cancellationToken)
            : UpdateRuntimeAsync();

        Task UpdateRuntimeAsync() => SwapPairAsync(GetPaths(installation), dll, config, deployProfile, cancellationToken);
    }

    private FileStream AcquireLock(RuntimePaths paths)
    {
        Directory.CreateDirectory(_journalDirectory);
        return new FileStream(paths.Journal + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private DrgRuntimeState? ReadOwnedFiles(RuntimePaths paths, bool removing)
    {
        var state = ReadState(paths.Journal);
        if (state.TransactionId is not null)
        {
            _ensureGameClosed();
            state = RollBack(paths, state);
        }
        if (removing && state.DllHash is null && state.ConfigurationHash is null) return null;
        var dll = HashFile(paths.Dll);
        var config = HashFile(paths.Configuration);
        if (dll is not null && dll != state.DllHash || config is not null && config != state.ConfigurationHash)
            throw ForeignRuntime(paths);
        return new(dll, config);
    }

    private async Task SwapPairAsync(RuntimePaths paths, ReadOnlyMemory<byte> dll, ReadOnlyMemory<byte> config,
        Func<Task>? deployProfile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deploymentLock = AcquireLock(paths);
        var previous = ReadOwnedFiles(paths, removing: dll.IsEmpty);
        if (previous is null)
        {
            if (deployProfile is not null) await deployProfile();
            return;
        }
        _ensureGameClosed();
        var next = dll.IsEmpty ? new DrgRuntimeState() :
            new DrgRuntimeState(Convert.ToHexString(SHA256.HashData(dll.Span)), Convert.ToHexString(SHA256.HashData(config.Span)));
        var id = Guid.NewGuid().ToString("N");
        var pending = previous with
        {
            TransactionId = id,
            PendingDllHash = next.DllHash,
            PendingConfigurationHash = next.ConfigurationHash
        };
        // Record both old and new hashes before touching either live file. A later
        // invocation can undo an interrupted pair of swaps using the captured originals.
        WriteState(paths.Journal, pending);
        try
        {
            if (!dll.IsEmpty)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(paths.Dll)!);
                WriteNew(paths.Configuration + "." + id + ".tmp", config.Span);
                WriteNew(paths.Dll + "." + id + ".tmp", dll.Span);
            }
            if (dll.IsEmpty) Swap(paths.Dll, previous.DllHash, null);
            Swap(paths.Configuration, previous.ConfigurationHash, next.ConfigurationHash);
            if (!dll.IsEmpty) Swap(paths.Dll, previous.DllHash, next.DllHash);
            if (deployProfile is not null) await deployProfile();
            WriteState(paths.Journal, next);
        }
        catch
        {
            RollBack(paths, pending);
            throw;
        }
        TryDelete(paths.Configuration + "." + id + ".bak");
        TryDelete(paths.Dll + "." + id + ".bak");

        void Swap(string path, string? currentHash, string? newHash)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ensureGameClosed();
            var backup = path + "." + id + ".bak";
            var staged = path + "." + id + ".tmp";
            if (newHash is null)
            {
                if (currentHash is not null) File.Move(path, backup);
            }
            else if (currentHash is null) File.Move(staged, path);
            else File.Replace(staged, path, backup);
            // A different manager can replace a file after our ownership check.
            if (HashFile(backup) != currentHash || HashFile(path) != newHash) throw ForeignRuntime(paths);
        }
    }

    private static DrgRuntimeState RollBack(RuntimePaths paths, DrgRuntimeState pending)
    {
        Restore(paths.Configuration, pending.ConfigurationHash, pending.PendingConfigurationHash);
        Restore(paths.Dll, pending.DllHash, pending.PendingDllHash);
        var previous = new DrgRuntimeState(pending.DllHash, pending.ConfigurationHash);
        WriteState(paths.Journal, previous);
        return previous;

        void Restore(string path, string? oldHash, string? newHash)
        {
            var backup = path + "." + pending.TransactionId + ".bak";
            var installed = HashFile(path);
            if (File.Exists(backup))
            {
                if (installed is null) File.Move(backup, path);
                else if (installed == newHash) File.Replace(backup, path, null);
                else throw ForeignRuntime(paths);
            }
            else if (oldHash is null && installed is not null && installed == newHash)
                File.Delete(path);
            TryDelete(path + "." + pending.TransactionId + ".tmp");
        }
    }

    private static void WriteNew(string path, ReadOnlySpan<byte> bytes)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
            FileOptions.WriteThrough);
        output.Write(bytes);
    }

    private static void WriteState(string path, DrgRuntimeState state)
    {
        if (state.TransactionId is null && state.DllHash is null && state.ConfigurationHash is null)
        {
            File.Delete(path);
            return;
        }
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            WriteNew(temporary, JsonSerializer.SerializeToUtf8Bytes(state, DrgRuntimeJsonContext.Default.DrgRuntimeState));
            File.Move(temporary, path, overwrite: true);
        }
        finally { TryDelete(temporary); }
    }

    private DrgRuntimeState ReadState(string path)
    {
        try
        {
            if (!File.Exists(path)) return new();
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > 4096) throw new InvalidDataException("Molly's UE4SS runtime journal is too large.");
            var state = JsonSerializer.Deserialize(input, DrgRuntimeJsonContext.Default.DrgRuntimeState);
            static bool InvalidHash(string? value) => value is not null && (value.Length != 64 || !value.All(char.IsAsciiHexDigit));
            if (state is null || InvalidHash(state.DllHash) || InvalidHash(state.ConfigurationHash) ||
                InvalidHash(state.PendingDllHash) || InvalidHash(state.PendingConfigurationHash) ||
                (state.PendingDllHash is null) != (state.PendingConfigurationHash is null) ||
                state.TransactionId is null && state.PendingDllHash is not null ||
                state.TransactionId is not null && !Guid.TryParseExact(state.TransactionId, "N", out _))
                throw new InvalidDataException("Molly's UE4SS runtime journal is invalid.");
            return state;
        }
        catch (JsonException exception) { throw new InvalidDataException("Molly's UE4SS runtime journal is invalid.", exception); }
    }

    internal string JournalPath(SteamInstallation installation, bool legacy = false)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var directory = installation.GameBinariesDirectory;
        var normalized = OperatingSystem.IsWindows() ? directory.ToUpperInvariant() : directory;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return Path.Combine(_journalDirectory, legacy ? $"proxy-{key}.json" : $"runtime-{key}.json");
    }

    private RuntimePaths GetPaths(SteamInstallation installation, bool legacy = false)
    {
        var journal = JournalPath(installation, legacy);
        var directory = installation.GameBinariesDirectory;
        if (legacy)
            return new(Path.Combine(directory, "x3daudio1_7.dll"), Path.Combine(directory, "Molly.Proxy.json"), journal);

        return new(Ue4ssDeployment.CheckedPath(directory, RuntimeDllName),
            Ue4ssDeployment.CheckedPath(directory, ConfigurationName), journal);
    }

    private static string? HashFile(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Molly will not change a linked deployment file: {path}.");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static InvalidOperationException ForeignRuntime(RuntimePaths paths) => new(
        $"{Path.GetFileName(paths.Dll)} or its configuration has been changed or belongs to another mod manager. Check the installation before continuing.");

    private sealed record RuntimePaths(string Dll, string Configuration, string Journal);
}

internal sealed record DrgRuntimeConfiguration(bool PublishLobbyMods, bool LookupLobbyMods, string Payload,
    string? ApiKeyProtected, Guid? LookupSession = null);

internal sealed record DrgRuntimeState(string? DllHash = null, string? ConfigurationHash = null,
    string? TransactionId = null, string? PendingDllHash = null, string? PendingConfigurationHash = null);

internal static partial class RuntimeSecret
{
    private const uint CryptProtectUiForbidden = 1;

    internal static string Protect(string value)
    {
        var plain = Encoding.UTF8.GetBytes(value);
        try
        {
            if (!TryTransform(plain, protect: true, out var result))
                throw new InvalidOperationException($"Windows could not protect Molly's runtime API key ({Marshal.GetLastPInvokeError()}).");
            try
            {
                var encrypted = new byte[result.Length];
                Marshal.Copy(result.Data, encrypted, 0, encrypted.Length);
                return Convert.ToBase64String(encrypted);
            }
            finally { LocalFree(result.Data); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal static string? Unprotect(string encoded)
    {
        byte[] encrypted;
        try { encrypted = Convert.FromBase64String(encoded); }
        catch (FormatException) { return null; }
        if (encrypted.Length == 0 || !TryTransform(encrypted, protect: false, out var result)) return null;
        try
        {
            return Marshal.PtrToStringUTF8(result.Data, checked((int)result.Length));
        }
        finally
        {
            // DPAPI owns the plaintext buffer until LocalFree. Clear it without another managed copy.
            for (int i = 0; i < result.Length; i++) Marshal.WriteByte(result.Data, i, 0);
            LocalFree(result.Data);
        }
    }

    private static bool TryTransform(byte[] bytes, bool protect, out DataBlob result)
    {
        var input = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var source = new DataBlob((uint)bytes.Length, input.AddrOfPinnedObject());
            return protect
                ? CryptProtectData(ref source, 0, 0, 0, 0, CryptProtectUiForbidden, out result)
                : CryptUnprotectData(ref source, 0, 0, 0, 0, CryptProtectUiForbidden, out result);
        }
        finally { input.Free(); }
    }

    [LibraryImport("crypt32.dll", EntryPoint = "CryptUnprotectData")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(ref DataBlob input, nint description, nint entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [LibraryImport("crypt32.dll", EntryPoint = "CryptProtectData", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(ref DataBlob input, nint description, nint entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [LibraryImport("kernel32.dll", EntryPoint = "LocalFree")]
    private static partial nint LocalFree(nint memory);

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob(uint length, nint data)
    {
        public uint Length = length;
        public nint Data = data;
    }
}

[JsonSerializable(typeof(DrgRuntimeConfiguration))]
[JsonSerializable(typeof(DrgRuntimeState))]
internal sealed partial class DrgRuntimeJsonContext : JsonSerializerContext;
