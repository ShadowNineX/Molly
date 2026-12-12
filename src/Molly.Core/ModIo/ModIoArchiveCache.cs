using System.Security.Cryptography;
using Molly.Core.Integration;
using Molly.Core.Profiles;

namespace Molly.Core.ModIo;

public static class ModIoArchiveCache
{
    public static string VersionStem(long modId, long fileId) => $"modio-{modId}-{fileId}";

    public static string? FindThumbnail(string archivePath)
    {
        var path = ModIoThumbnail.CachePath(archivePath);
        return File.Exists(path) ? path : null;
    }

    public static bool IsUsable(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(path)) return false;
        try
        {
            if (ProfileExchange.LocalArchiveHash(path) is { } localHash)
                return MatchesHash(path, localHash) && IsReadableArchive(path, cancellationToken);

            var checksum = path + ".sha256";
            if (!File.Exists(checksum)) return IsReadableArchive(path, cancellationToken);

            using var digest = File.OpenRead(checksum);
            if (digest.Length != 64) return false;
            Span<byte> bytes = stackalloc byte[64];
            digest.ReadExactly(bytes);
            var expected = System.Text.Encoding.ASCII.GetString(bytes);
            return ProfileExchange.IsSha256(expected) && MatchesHash(path, expected);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private static bool MatchesHash(string path, string expected)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input)).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsReadableArchive(string path, CancellationToken cancellationToken)
    {
        try
        {
            using var archive = ModArchive.Open(path, cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException or FormatException)
        {
            return false;
        }
    }

    internal static async Task PublishAsync(string staged, string destination, CancellationToken cancellationToken)
    {
        var checksum = staged + ".sha256";
        try
        {
            byte[] digest;
            await using (var input = File.OpenRead(staged))
            {
                digest = await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false);
            }

            await File.WriteAllTextAsync(checksum, Convert.ToHexString(digest), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            PublishPair(staged, destination, checksum);
        }
        finally
        {
            File.Delete(checksum);
        }
    }

    internal static FileStream LockForUpdate(string path) =>
        new(path + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);

    private static void PublishPair(string staged, string destination, string checksum)
    {
        // Serialize the two renames across Molly windows. Back up only the small sidecar so
        // a locked archive can be left untouched without copying a potentially large mod.
        using var writer = LockForUpdate(destination);
        var target = destination + ".sha256";
        var backup = checksum + ".previous";
        var replacing = File.Exists(target);
        if (replacing) File.Replace(checksum, target, backup);
        else File.Move(checksum, target);

        try
        {
            File.Move(staged, destination, overwrite: true);
        }
        catch
        {
            if (replacing) File.Move(backup, target, overwrite: true);
            else File.Delete(target);
            throw;
        }
        if (replacing) File.Delete(backup);
    }
}
