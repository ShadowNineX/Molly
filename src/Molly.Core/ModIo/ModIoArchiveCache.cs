using System.Security.Cryptography;
using Molly.Core.Integration;

namespace Molly.Core.ModIo;

public static class ModIoArchiveCache
{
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
            var checksum = path + ".sha256";
            if (!File.Exists(checksum)) return IsReadableArchive(path, cancellationToken);

            var expected = File.ReadAllText(checksum);
            if (expected.Length != 64 || !expected.All(char.IsAsciiHexDigit)) return false;
            using var input = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(input)).Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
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
            File.Move(staged, destination, overwrite: true);
            File.Move(checksum, destination + ".sha256", overwrite: true);
        }
        finally
        {
            File.Delete(checksum);
        }
    }
}
