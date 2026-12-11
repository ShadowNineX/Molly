namespace Molly.Core.ModIo;

internal static class ModIoThumbnail
{
    private const int MaximumSize = 512 * 1024;

    public static string CachePath(string archivePath) => archivePath + ".thumbnail";

    public static string? ImageExtension(ReadOnlySpan<byte> image)
    {
        if (image.IsEmpty || image.Length > MaximumSize) return null;
        if (image.StartsWith<byte>([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])) return ".png";
        if (image.StartsWith<byte>([0xff, 0xd8, 0xff])) return ".jpg";
        return null;
    }

    public static byte[]? ReadCached(string archivePath)
    {
        var path = CachePath(archivePath);
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length is <= 0 or > MaximumSize) return null;
            var image = new byte[stream.Length];
            stream.ReadExactly(image);
            return ImageExtension(image) is null ? null : image;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static async Task<byte[]?> ReadAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MaximumSize) return null;
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var block = new byte[8192];
        while (true)
        {
            var count = await stream.ReadAsync(block, cancellationToken).ConfigureAwait(false);
            if (count == 0) break;
            if (buffer.Length + count > MaximumSize) return null;
            await buffer.WriteAsync(block.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }

        var image = buffer.ToArray();
        return ImageExtension(image) is null ? null : image;
    }
}
