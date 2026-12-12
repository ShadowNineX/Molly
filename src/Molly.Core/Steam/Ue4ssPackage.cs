using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Molly.Core.Updates;

namespace Molly.Core.Steam;

internal sealed class Ue4ssPackage(string dataDirectory, HttpClient github, GitHubReleaseAsset release)
{
    private const string ReleaseUrl = "https://github.com/UE4SS-RE/RE-UE4SS/releases/download/v4.0.0/";
    internal static readonly GitHubReleaseAsset Official = new(
        new Uri(ReleaseUrl + "UE4SS_v4.0.0.zip"),
        8_758_673, "251AD0D1381A241750E036F5918CBF2B5D7EC58EBC608CB2DD09D459D0C81E45");
    internal static readonly GitHubReleaseAsset Developer = new(
        new Uri(ReleaseUrl + "zDEV-UE4SS_v4.0.0.zip"),
        39_134_774, "02401C207B8FECFA0F38E8BF4DF1D83EE87D7E190AF2F02CA5D4BC7CD7C2EF8C");
#if DEBUG
    internal static GitHubReleaseAsset Current => Developer;
#else
    internal static GitHubReleaseAsset Current => Official;
#endif

    // Install the loader last and remove it first. Never extract arbitrary names from a ZIP.
    internal const string Symbols = "ue4ss/UE4SS.pdb";
    internal const string Script = DrgRuntimeDeployment.ModDirectory + "/Scripts/main.lua";
    internal static readonly string[] AllFiles =
    [
        "ue4ss/LICENSE",
        Symbols,
        "ue4ss/UE4SS-settings.ini",
        "ue4ss/Mods/mods.txt",
        Script,
        "ue4ss/UE4SS_SDK_Backends/UE4SS.json",
        "ue4ss/UE4SS.dll",
        "dwmapi.dll"
    ];

    internal bool IsDeveloper => release.DownloadUri == Developer.DownloadUri;
    internal string Digest => release.Sha256;
    internal string CachePath { get; } = Path.Combine(dataDirectory, "Libraries", release.DownloadUri.Segments[^1]);
    internal static readonly byte[] ScriptBytes = ReadScript();
    internal static readonly string ScriptHash = Convert.ToHexString(SHA256.HashData(ScriptBytes));

    private static byte[] ReadScript()
    {
        using var script = typeof(Ue4ssPackage).Assembly.GetManifestResourceStream("Molly.Steam.Molly.lua")
            ?? throw new InvalidDataException("Molly's UE4SS script is missing from this build.");
        using var buffer = new MemoryStream();
        script.CopyTo(buffer);
        return buffer.ToArray();
    }

    internal async Task<ZipArchive> OpenAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
        if (OpenVerified() is { } cached) return cached;

        var temporary = CachePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.Asynchronous))
            {
                await release.DownloadAsync(github, stream, timeout.Token);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, CachePath, overwrite: true);
            return OpenVerified() ?? throw new InvalidDataException("Molly could not verify the cached UE4SS package.");
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("Could not download UE4SS 4.0.0 from GitHub. Check your connection and apply again.", ex);
        }
        finally { File.Delete(temporary); }
    }

    private ZipArchive? OpenVerified()
    {
        if (!File.Exists(CachePath)) return null;
        var stream = new FileStream(CachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            if (stream.Length == release.Size &&
                Convert.ToHexString(SHA256.HashData(stream)).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                // Use the same handle for extraction so a replacement cannot bypass verification.
                stream.Position = 0;
                return new ZipArchive(stream, ZipArchiveMode.Read);
            }
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        stream.Dispose();
        return null;
    }

    internal static void Extract(ZipArchive zip, string name, Stream destination)
    {
        if (name == Script)
        {
            destination.Write(ScriptBytes);
            return;
        }
        var entry = zip.GetEntry(name);
        if (entry is null || entry.Length is <= 0 or > 100 * 1024 * 1024)
            throw new InvalidDataException($"Missing or invalid UE4SS release file: {name}.");

        // The developer archive enables sample mods and separate debug windows by default.
        if (name == "ue4ss/Mods/mods.txt")
        {
            destination.Write("Molly : 1\r\n"u8);
            return;
        }

        using var source = entry.Open();
        if (name == "ue4ss/UE4SS-settings.ini")
        {
            using var reader = new StreamReader(source);
            var settings = reader.ReadToEnd()
                .Replace("GuiConsoleEnabled = 1", "GuiConsoleEnabled = 0", StringComparison.Ordinal)
                .Replace("GuiConsoleVisible = 1", "GuiConsoleVisible = 0", StringComparison.Ordinal)
                .Replace("ConsoleEnabled = 1", "ConsoleEnabled = 0", StringComparison.Ordinal);
            destination.Write(Encoding.UTF8.GetBytes(settings));
            return;
        }

        source.CopyTo(destination);
    }
}
