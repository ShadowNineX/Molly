using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using CUE4Parse.UE4.Pak;
using CUE4Parse.UE4.Versions;
using Molly.Core.Integration;
using Molly.Core.ModIo;
using UAssetAPI;

namespace Molly.Core.Tests.Integration;

public sealed class ModArchiveTests : IDisposable
{
    private const string Header = "FSD/Content/Fixture/Probe.uasset";
    private const string Exports = "FSD/Content/Fixture/Probe.uexp";
    private static readonly byte[] HeaderBytes = [43, 61, 89];
    private static readonly byte[] ExportBytes = [17, 26, 31, 99];
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("molly-archive-tests-");

    [Fact]
    public void UnicodeDirectoriesAndFilenamesMatchTheIndependentPakIndex()
    {
        const string entry = "FSD/Content/Fixture/护盾素材/Glöd-暗.uasset";
        var path = Path.Combine(_work.FullName, "unicode.pak");
        using (var stream = File.Create(path))
        using (var builder = NativePakSupport.CreateBuilder())
        using (var writer = builder.Writer(stream, PakVersion.V11))
        {
            writer.WriteFile(entry, HeaderBytes);
            writer.WriteIndex();
        }

        using var archive = ModArchive.Open(path, TestContext.Current.CancellationToken);
        Assert.Equal(entry, Assert.Single(archive.Paths));
        Assert.Equal(HeaderBytes, archive.Read(entry));
        using var verifier = new PakFileReader(path, new VersionContainer(EGame.GAME_UE4_27));
        verifier.Mount(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(entry, Assert.Single(verifier.Files.Keys).TrimStart('/'));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsBothPartsOfASplitPackageFromPakOrZip(bool zipped)
    {
        var pak = WritePak();
        var path = zipped ? WriteZip(pak) : pak;

        using var archive = ModArchive.Open(path, TestContext.Current.CancellationToken);

        Assert.Equal([Header, Exports], archive.Paths.Order(StringComparer.Ordinal));
        Assert.Equal(HeaderBytes, archive.Read(Header.ToLowerInvariant()));
        Assert.Equal(ExportBytes, archive.Read(Exports));
    }

    [Fact]
    public void LocalCacheChecksTheContentHashEvenWhenTheReplacementIsAReadablePak()
    {
        var token = TestContext.Current.CancellationToken;
        var pak = WritePak();
        var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(pak)));
        var cached = Path.Combine(_work.FullName, $"local-{hash}.pak");
        File.Copy(pak, cached);
        Assert.True(ModIoArchiveCache.IsUsable(cached, token));

        var wrong = Path.Combine(_work.FullName, $"local-{new string('0', 64)}.pak");
        File.Copy(pak, wrong);
        Assert.False(ModIoArchiveCache.IsUsable(wrong, token));
        File.WriteAllText(wrong + ".sha256", hash);
        Assert.False(ModIoArchiveCache.IsUsable(wrong, token));
    }

    [Fact]
    public void FindsThePakAfterUnsafeAndEmptyZipEntries()
    {
        var pak = WritePak();
        var path = WriteZip(pak, zip =>
        {
            using (var unsafeEntry = zip.CreateEntry("../not-a-mod.pak").Open())
            {
                unsafeEntry.WriteByte(0x5A);
            }
            zip.CreateEntry("placeholder.pak");
        });

        using var archive = ModArchive.Open(path, TestContext.Current.CancellationToken);

        Assert.Equal(HeaderBytes, archive.Read(Header));
        Assert.Equal(ExportBytes, archive.Read(Exports));
    }

    [Fact]
    public void RejectsAnEmbeddedPakWithAChecksumMismatch()
    {
        var path = WriteZip(WritePak());
        var bytes = File.ReadAllBytes(path);
        const int endOfCentralDirectorySize = 22;
        const int directoryOffsetField = 16;
        const int checksumField = 16;
        var end = bytes.AsSpan(bytes.Length - endOfCentralDirectorySize);
        Assert.Equal(0x06054B50U, BinaryPrimitives.ReadUInt32LittleEndian(end));
        int directory = BinaryPrimitives.ReadInt32LittleEndian(end[directoryOffsetField..]);
        Assert.Equal(0x02014B50U, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(directory)));
        bytes[directory + checksumField] ^= 0x80;
        File.WriteAllBytes(path, bytes);

        Assert.Throws<InvalidDataException>(() => ModArchive.Open(path, TestContext.Current.CancellationToken).Dispose());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelledOpenStopsBeforeReadingAnArchive(bool zipped)
    {
        var missing = Path.Combine(_work.FullName, zipped ? "missing.zip" : "missing.pak");

        Assert.Throws<OperationCanceledException>(() => ModArchive.Open(missing, new CancellationToken(canceled: true)).Dispose());
    }

    private string WritePak()
    {
        var path = Path.Combine(_work.FullName, "test.pak");
        using var stream = File.Create(path);
        using var builder = NativePakSupport.CreateBuilder();
        using var writer = builder.Writer(stream, PakVersion.V11);
        writer.WriteFile(Header, HeaderBytes);
        writer.WriteFile(Exports, ExportBytes);
        writer.WriteIndex();
        return path;
    }

    private string WriteZip(string pak, Action<ZipArchive>? prepend = null)
    {
        var path = Path.Combine(_work.FullName, "test.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        prepend?.Invoke(zip);
        zip.CreateEntryFromFile(pak, "Cooked/Windows/Test.PAK", CompressionLevel.NoCompression);
        return path;
    }

    public void Dispose() => _work.Delete(recursive: true);
}
