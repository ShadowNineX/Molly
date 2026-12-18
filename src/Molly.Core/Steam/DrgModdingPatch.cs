using System.Buffers;
using System.Security.Cryptography;

namespace Molly.Core.Steam;

internal static class DrgModdingPatch
{
    private sealed record Images(string Original, string Patched);

    internal static bool IsPatched(SteamInstallation installation) => VerifiedOffset(installation) is not null;

    internal static long? VerifiedOffset(SteamInstallation installation)
    {
        if (!IsGameLayout(installation)) return null;
        using var file = Open(installation.GameExecutablePath);
        if (file is null || DrgModdingCheck.Find(file) is not { Patched: true } check) return null;
        FindOriginal(file, check);
        return check.Offset;
    }

    // A changed file alone is never a reason to interrupt a game launch.
    internal static bool CanRepair(SteamInstallation installation)
    {
        if (!IsGameLayout(installation)) return false;
        using var file = Open(installation.GameExecutablePath);
        if (file is null || DrgModdingCheck.Find(file) is not { Patched: false } ||
            (File.GetAttributes(file.Name) & FileAttributes.ReadOnly) != 0) return false;
        file.Position = 0;
        var digest = Convert.ToHexString(SHA256.HashData(file));
        var backup = Backup(file.Name, digest);
        return !File.Exists(backup) || Hash(backup) == digest;
    }

    private static string Backup(string game, string hash) => $"{game}.molly-{hash}.original";

    private static Images FindOriginal(FileStream game, DrgModdingCheck check)
    {
        game.Position = 0;
        string current = Convert.ToHexString(SHA256.HashData(game));
        foreach (string path in Directory.EnumerateFiles(Path.GetDirectoryName(game.Name)!,
            Path.GetFileName(game.Name) + ".molly-*.original"))
        {
            using var backup = Open(path);
            if (backup is null || backup.Length != game.Length ||
                DrgModdingCheck.Find(backup) != check with { Patched = false }) continue;
            var hashes = Fingerprint(backup, check.Offset);
            if (hashes.Patched == current && path.Equals(Backup(game.Name, hashes.Original), StringComparison.OrdinalIgnoreCase))
                return hashes;
        }
        throw BackupError();
    }

    // Hash both versions in one pass. This independently predicts the expected output
    // before staging, and binds a backup to every byte of the running build on restore.
    private static Images Fingerprint(FileStream source, long offset)
    {
        using var original = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var patched = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            source.Position = 0;
            long length = source.Length;
            while (source.Position < length)
            {
                long remaining = offset - source.Position;
                int count = remaining == 0 ? DrgModdingCheck.Disabled.Length
                    : (int)Math.Min(buffer.Length, remaining > 0 ? remaining : length - source.Position);
                var bytes = buffer.AsSpan(0, count);
                source.ReadExactly(bytes);
                original.AppendData(bytes);
                patched.AppendData(remaining == 0 ? DrgModdingCheck.Disabled : bytes);
            }
            return new Images(Convert.ToHexString(original.GetHashAndReset()), Convert.ToHexString(patched.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static bool Synchronize(SteamInstallation installation, bool disable, Action ensureGameClosed)
    {
        string game = installation.GameExecutablePath;
        DrgModdingCheck check;
        Images hashes;
        using (var file = IsGameLayout(installation, allowMissingPaks: !disable) ? Open(game) : null)
        {
            if (file is null || DrgModdingCheck.Find(file) is not { } found)
            {
                if (disable) throw Unsupported();
                return false;
            }
            check = found;
            if (!disable && !check.Patched)
            {
                // Steam verification may already have restored this build. Only discard
                // a backup that is identical to the open, unmodified game executable.
                if (Directory.EnumerateFiles(installation.GameBinariesDirectory,
                    Path.GetFileName(game) + ".molly-*.original").Any())
                {
                    file.Position = 0;
                    var digest = Convert.ToHexString(SHA256.HashData(file));
                    var backup = Backup(game, digest);
                    ensureGameClosed();
                    if (Hash(backup) == digest) File.Delete(backup);
                }
                return false;
            }
            hashes = check.Patched ? FindOriginal(file, check) : Fingerprint(file, check.Offset);
            if (disable && check.Patched) return false;
        }

        string original = Backup(game, hashes.Original);
        bool hasBackup = File.Exists(original);
        if (hasBackup ? Hash(original) != hashes.Original : !disable) throw BackupError();

        ensureGameClosed();
        string temporary = game + $".molly-{Guid.NewGuid():N}.tmp";
        string displaced = hasBackup ? temporary + ".previous" : original;
        string current = disable ? hashes.Original : hashes.Patched;
        string expected = disable ? hashes.Patched : hashes.Original;
        File.Copy(disable ? game : original, temporary);
        try
        {
            if (disable)
            {
                using var output = new FileStream(temporary, FileMode.Open, FileAccess.Write, FileShare.None);
                output.Position = check.Offset;
                output.Write(DrgModdingCheck.Disabled);
                output.Flush(flushToDisk: true);
            }

            ensureGameClosed();
            if (Hash(temporary) != expected || Hash(game) != current)
                throw new InvalidOperationException("DRG changed during preparation. Close Steam updates and try again.");

            if (!hasBackup && File.Exists(original))
                throw new InvalidOperationException("Another backup appeared during installation. Check the DRG folder and try again.");
            // The first swap captures the actual original in the same directory, even on a different Steam drive.
            File.Replace(temporary, game, displaced);
            if (Hash(displaced) != current || Hash(game) != expected)
            {
                if (Hash(game) == expected)
                    File.Replace(displaced, game, destinationBackupFileName: null);
                throw new InvalidOperationException("DRG changed during installation. Verify the game files in Steam.");
            }

            if (hasBackup) File.Delete(displaced);
            if (!disable && Hash(original) == hashes.Original) File.Delete(original);
            return true;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string? Hash(string path)
    {
        using var stream = Open(path);
        return stream is null ? null : Convert.ToHexString(SHA256.HashData(stream));
    }

    private static FileStream? Open(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return null;
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Molly cannot change a linked game executable or backup.");
        return file.OpenRead();
    }

    private static bool IsGameLayout(SteamInstallation installation, bool allowMissingPaks = false)
    {
        var paks = new DirectoryInfo(installation.PackageDirectory);
        if (!paks.Name.Equals("Paks", StringComparison.OrdinalIgnoreCase) ||
            paks.Parent is not { Parent: { } game } content ||
            !content.Name.Equals("Content", StringComparison.OrdinalIgnoreCase) ||
            !game.Name.Equals("FSD", StringComparison.OrdinalIgnoreCase))
            return false;

        var binaries = new FileInfo(installation.GameExecutablePath).Directory!;
        foreach (var directory in new[] { paks, content, game, binaries.Parent!, binaries })
        {
            if (!directory.Exists)
            {
                if (allowMissingPaks && (directory == paks || directory == content)) continue;
                return false;
            }
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Molly cannot change DRG through linked game folders.");
        }
        return true;
    }

    private static InvalidOperationException BackupError() => new(
        "DRG’s original backup is missing or changed. Verify game files in Steam before continuing.");

    private static InvalidOperationException Unsupported() => new(
        "Molly could not identify a unique DRG mod manager check. Turn off “Disable DRG’s built-in mod manager” in Settings to apply mods without patching.");
}
