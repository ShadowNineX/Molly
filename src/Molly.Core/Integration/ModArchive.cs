using System.IO.Compression;
using UAssetAPI;

namespace Molly.Core.Integration;

public sealed class ModArchive : IDisposable
{
    private const long MaximumZipPakSize = 2L * 1024 * 1024 * 1024;
    private const string PakMountPrefix = "../../../";
    private readonly Stream _pakStream;
    private readonly PakReader _reader;
    private readonly Dictionary<string, string> _paths;

    private ModArchive(Stream pakStream, CancellationToken cancellationToken)
    {
        _pakStream = pakStream;
        using var builder = NativePakSupport.CreateBuilder();
        try
        {
            _reader = builder.Reader(_pakStream);
        }
        catch (Exception exception) when (exception.GetType() == typeof(Exception) &&
            exception.Message == "Failed to create PakReader")
        {
            // UAssetAPI 1.1 signals a rejected PAK with this plain exception.
            throw new InvalidDataException("The PAK has an unreadable index or footer.", exception);
        }
        try
        {
            _paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var mount = _reader.GetMountPoint().Replace('\\', '/');
            if (!mount.EndsWith('/')) mount += '/';
            foreach (var entry in _reader.Files())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = mount + entry.Replace('\\', '/');
                if (!name.StartsWith(PakMountPrefix, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("The PAK has an unexpected mount point for DRG.");
                }

                var path = name[PakMountPrefix.Length..];
                if (!IsRelativePath(path) || !_paths.TryAdd(path, entry))
                {
                    throw new InvalidDataException("The PAK contains an unsafe or duplicate file path.");
                }
            }

            if (_paths.Count == 0)
            {
                throw new InvalidDataException("The PAK does not contain any files.");
            }
        }
        catch
        {
            _reader.Dispose();
            throw;
        }
    }

    public IEnumerable<string> Paths => _paths.Keys;

    public static ModArchive Open(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Stream? source = File.OpenRead(path);
        try
        {
            if (Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = new ZipArchive(source, ZipArchiveMode.Read);
                var entry = zip.Entries.FirstOrDefault(candidate =>
                    candidate.Name.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) &&
                    IsRelativePath(candidate.FullName.Replace('\\', '/')) &&
                    candidate.Length is > 0 and <= MaximumZipPakSize);
                if (entry is null)
                {
                    throw new InvalidDataException("The ZIP does not contain a usable PAK.");
                }

                var temporaryPath = Path.Combine(Path.GetTempPath(), $"molly-archive-{Guid.NewGuid():N}.pak");
                var extracted = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    bufferSize: 64 * 1024, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
                try
                {
                    using var entryStream = entry.Open();
                    var buffer = new byte[64 * 1024];
                    long bytesRead = 0;
                    int count;
                    while ((count = entryStream.Read(buffer)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        bytesRead += count;
                        if (bytesRead > entry.Length)
                        {
                            throw new InvalidDataException("The PAK inside the ZIP exceeds its declared size.");
                        }

                        extracted.Write(buffer, 0, count);
                    }

                    if (bytesRead != entry.Length)
                    {
                        throw new InvalidDataException("The PAK inside the ZIP is incomplete.");
                    }

                    extracted.Position = 0;
                }
                catch
                {
                    extracted.Dispose();
                    throw;
                }

                source.Dispose();
                source = extracted;
            }
            else if (!Path.GetExtension(path).Equals(".pak", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Choose a PAK or a ZIP containing a PAK.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var archive = new ModArchive(source, cancellationToken);
            source = null;
            return archive;
        }
        finally
        {
            source?.Dispose();
        }
    }

    public bool Contains(string path) => _paths.ContainsKey(path);

    public byte[] Read(string path)
    {
        if (!_paths.TryGetValue(path, out var entry))
        {
            throw new FileNotFoundException($"The PAK does not contain {path}.", path);
        }

        return _reader.Get(_pakStream, entry) ?? throw new InvalidDataException($"The PAK entry {path} could not be read.");
    }

    public void Dispose()
    {
        _reader.Dispose();
        _pakStream.Dispose();
    }

    private static bool IsRelativePath(string path) => path.Split('/').All(segment =>
        segment.Length > 0 && segment is not "." and not ".." && segment.IndexOfAny([':', '\0']) < 0);
}
