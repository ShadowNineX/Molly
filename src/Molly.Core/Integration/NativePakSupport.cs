using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using UAssetAPI;

namespace Molly.Core.Integration;

internal static class NativePakSupport
{
    private static readonly Lazy<string> LibraryPath = new(ExtractVerifiedLibrary);

    static NativePakSupport() => NativeLibrary.SetDllImportResolver(typeof(PakBuilder).Assembly, ResolveLibrary);

    public static PakBuilder CreateBuilder() => new();

    private static nint ResolveLibrary(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        return name is "repak_bind" or "repak_bind.dll" ? NativeLibrary.Load(LibraryPath.Value) : 0;
    }

    private static string ExtractVerifiedLibrary()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            throw new PlatformNotSupportedException("Molly’s packaged PAK library requires an x64 Windows process.");
        }

        using var resource = typeof(PakBuilder).Assembly.GetManifestResourceStream("UAssetAPI.repak_bind.dll.gz")
            ?? throw new DllNotFoundException("The bundled repak library is missing.");
        using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        using var bytes = new MemoryStream();
        gzip.CopyTo(bytes);
        var image = bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length));
        var hash = Convert.ToHexString(SHA256.HashData(image));
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Molly", "Libraries", hash);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "repak_bind.dll");
        if (File.Exists(path))
        {
            using var existing = File.OpenRead(path);
            if (Convert.ToHexString(SHA256.HashData(existing)).Equals(hash, StringComparison.Ordinal))
            {
                return path;
            }
        }

        var temporaryPath = Path.Combine(directory, $"repak_bind.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = File.Create(temporaryPath))
            {
                stream.Write(image);
            }

            File.Move(temporaryPath, path, overwrite: true);
            return path;
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }
}
