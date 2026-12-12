using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Molly.Core.Steam;

/// <summary>Owns the UE4SS files installed alongside a Molly profile, independently of other managers.</summary>
public sealed class Ue4ssDeployment
{
    private readonly string _journals;
    private readonly Ue4ssPackage _package;
    private readonly Action _ensureGameClosed;

    public Ue4ssDeployment(string dataDirectory, HttpClient github)
        : this(dataDirectory, new Ue4ssPackage(dataDirectory, github, Ue4ssPackage.Current), SteamInstallation.EnsureGameClosed)
    {
    }

    internal Ue4ssDeployment(string dataDirectory, Ue4ssPackage package, Action ensureGameClosed)
    {
        _journals = Path.Combine(Path.GetFullPath(dataDirectory), "deployment");
        _package = package;
        _ensureGameClosed = ensureGameClosed;
    }

    internal string JournalPath(SteamInstallation installation)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(installation.GameBinariesDirectory.ToUpperInvariant())));
        return Path.Combine(_journals, $"ue4ss-{key}.json");
    }

    public Task DeployAsync(SteamInstallation installation, bool required, Func<Task> deployProfile,
        CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        var root = installation.GameBinariesDirectory;
        var journal = JournalPath(installation);
        Directory.CreateDirectory(_journals);
        using var deploymentLock = new FileStream(journal + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        _ensureGameClosed();
        var state = ReadState(journal);
        if (state.Transaction is not null)
            state = RollBack(root, journal, state);

        if (!required && state.Installed.Count == 0)
        {
            await deployProfile();
            return;
        }

        if (required && !File.Exists(installation.GameExecutablePath))
            throw new InvalidOperationException("The selected game is missing the Steam DRG executable.");
        if (required && File.Exists(Path.Combine(root, "UE4SS.dll")))
            throw Foreign("UE4SS.dll");

        var previous = new Dictionary<string, string>();
        foreach (var name in Ue4ssPackage.AllFiles)
        {
            var path = CheckedPath(root, name);
            if (Directory.Exists(path)) throw Foreign(name);
            if (HashFile(path) is not { } hash) continue;
            if (hash != state.Installed.GetValueOrDefault(name))
            {
                if (!required && !state.Installed.ContainsKey(name)) continue;
                throw Foreign(name);
            }
            previous.Add(name, hash);
        }

        var mods = CheckedPath(root, "ue4ss/Mods");
        if (required && state.Installed.Count == 0 && Directory.Exists(mods) && Directory.EnumerateFileSystemEntries(mods).Any())
            throw Foreign("ue4ss/Mods");

        if (required && state.ReleaseDigest == _package.Digest &&
            previous.GetValueOrDefault(Ue4ssPackage.Script) == Ue4ssPackage.ScriptHash &&
            Ue4ssPackage.AllFiles.All(name => previous.ContainsKey(name) == (name != Ue4ssPackage.Symbols || _package.IsDeveloper)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ensureGameClosed();
            await deployProfile();
            return;
        }

        var id = Guid.NewGuid().ToString("N");
        var next = new Dictionary<string, string>();
        var touched = false;
        try
        {
            if (required)
            {
                using var archive = await _package.OpenAsync(cancellationToken);
                foreach (var name in Ue4ssPackage.AllFiles)
                {
                    if (name == Ue4ssPackage.Symbols && !_package.IsDeveloper) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    _ensureGameClosed();
                    var path = CheckedPath(root, name);
                    touched = true;
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var output = new FileStream($"{path}.{id}.tmp", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                    Ue4ssPackage.Extract(archive, name, output);
                    output.Position = 0;
                    next.Add(name, Convert.ToHexString(SHA256.HashData(output)));
                }
            }

            // Write ownership before the first move. Interrupted transactions roll back on the next apply or disable.
            var pending = new Ue4ssState(previous, state.ReleaseDigest, id, next);
            WriteState(journal, pending);
            try
            {
                foreach (var name in required ? Ue4ssPackage.AllFiles : Ue4ssPackage.AllFiles.Reverse())
                {
                    var before = previous.GetValueOrDefault(name);
                    var after = next.GetValueOrDefault(name);
                    if (before == after) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    _ensureGameClosed();
                    var path = CheckedPath(root, name);
                    var backup = $"{path}.{id}.bak";
                    if (before is not null)
                    {
                        File.Move(path, backup);
                        if (HashFile(backup) != before) throw Foreign(name);
                    }
                    if (after is not null) File.Move($"{path}.{id}.tmp", path);
                    if (HashFile(path) != after) throw Foreign(name);
                }

                _ensureGameClosed();
                cancellationToken.ThrowIfCancellationRequested();
                await deployProfile();
                WriteState(journal, new Ue4ssState(next, _package.Digest));
            }
            catch
            {
                RollBack(root, journal, pending);
                throw;
            }

            foreach (var name in previous.Keys)
                TryDelete($"{CheckedPath(root, name)}.{id}.bak");
        }
        finally
        {
            foreach (var name in Ue4ssPackage.AllFiles)
                TryDelete($"{CheckedPath(root, name)}.{id}.tmp");
            if (touched || !required) RemoveEmptyDirectories(root);
        }
    }, cancellationToken);

    private static Ue4ssState RollBack(string root, string journal, Ue4ssState state)
    {
        var id = state.Transaction;
        foreach (var name in Ue4ssPackage.AllFiles.Reverse())
        {
            var path = CheckedPath(root, name);
            var backup = $"{path}.{id}.bak";
            var staged = $"{path}.{id}.tmp";
            var before = state.Installed.GetValueOrDefault(name);
            var after = state.Pending!.GetValueOrDefault(name);
            if (File.Exists(backup))
            {
                if (!File.Exists(path)) File.Move(backup, path);
                else if (HashFile(path) == after) File.Replace(backup, path, null);
                else throw Foreign(name);
            }
            else if (before is null && after is not null && !File.Exists(staged) && HashFile(path) == after)
                File.Delete(path);
            TryDelete(staged);
        }
        var previous = new Ue4ssState(state.Installed, state.ReleaseDigest);
        WriteState(journal, previous);
        return previous;
    }

    internal static string CheckedPath(string root, string name)
    {
        var path = root;
        foreach (var part in name.Split('/'))
        {
            path = Path.Combine(path, part);
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw Foreign(name);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return path;
    }

    private static string? HashFile(string path)
    {
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void RemoveEmptyDirectories(string root)
    {
        foreach (var name in new[] { "ue4ss/Mods/Molly/Scripts", "ue4ss/Mods/Molly", "ue4ss/Mods", "ue4ss/UE4SS_SDK_Backends", "ue4ss" })
        {
            try { Directory.Delete(CheckedPath(root, name)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static InvalidOperationException Foreign(string name) =>
        new($"Molly cannot replace {name}. It was changed, linked or installed by another tool. Check your UE4SS installation.");

    private static Ue4ssState ReadState(string path)
    {
        if (!File.Exists(path)) return new([]);
        using var stream = File.OpenRead(path);
        if (stream.Length > 8192) throw InvalidJournal();
        try
        {
            var state = JsonSerializer.Deserialize(stream, Ue4ssJsonContext.Default.Ue4ssState);
            if (state?.Installed is null || !Valid(state.Installed) ||
                (state.Transaction is null) != (state.Pending is null) ||
                state.Transaction is not null && (!Guid.TryParseExact(state.Transaction, "N", out _) || !Valid(state.Pending!)))
                throw InvalidJournal();
            return state;
        }
        catch (JsonException) { throw InvalidJournal(); }

        static bool Valid(Dictionary<string, string> files) => files.All(item =>
            Ue4ssPackage.AllFiles.Contains(item.Key) && item.Value is { Length: 64 } && item.Value.All(char.IsAsciiHexDigit));
        static InvalidDataException InvalidJournal() => new("Molly's UE4SS installation record is invalid.");
    }

    private static void WriteState(string path, Ue4ssState state)
    {
        if (state.Transaction is null && state.Installed.Count == 0)
        {
            File.Delete(path);
            return;
        }
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(state, Ue4ssJsonContext.Default.Ue4ssState));
            File.Move(temporary, path, overwrite: true);
        }
        finally { TryDelete(temporary); }
    }
}

internal sealed record Ue4ssState(Dictionary<string, string> Installed, string? ReleaseDigest = null, string? Transaction = null,
    Dictionary<string, string>? Pending = null);

[JsonSerializable(typeof(Ue4ssState))]
internal sealed partial class Ue4ssJsonContext : JsonSerializerContext;
