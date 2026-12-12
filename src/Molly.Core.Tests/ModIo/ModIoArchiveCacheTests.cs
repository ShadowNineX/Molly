using System.IO.Compression;
using System.Security.Cryptography;
using Molly.Core.ModIo;
using Molly.Unreal;
using UAssetAPI;

namespace Molly.Core.Tests.ModIo;

public sealed class ModIoArchiveCacheTests : IDisposable
{
    private const string Header = "FSD/Content/Fixture/Probe.uasset";
    private const string Exports = "FSD/Content/Fixture/Probe.uexp";
    private static readonly byte[] HeaderBytes = [43, 61, 89];
    private static readonly byte[] ExportBytes = [17, 26, 31, 99];
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("molly-cache-tests-");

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

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task PublishedArchiveAndChecksumStayInSyncAfterReplacement(bool zipped, bool replacing)
    {
        var token = TestContext.Current.CancellationToken;
        var pak = WritePak();
        var staged = zipped ? WriteZip(pak) : pak;
        var destination = Path.Combine(_work.FullName, "modio-12-34" + Path.GetExtension(staged));
        if (replacing)
        {
            await File.WriteAllBytesAsync(destination, [1, 2, 3], token);
            await File.WriteAllTextAsync(destination + ".sha256", new string('0', 64), token);
        }
        var expected = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(staged, token)));

        await ModIoArchiveCache.PublishAsync(staged, destination, token);

        Assert.False(File.Exists(staged));
        Assert.False(File.Exists(staged + ".sha256"));
        Assert.Equal(expected, await File.ReadAllTextAsync(destination + ".sha256", token));
        Assert.True(ModIoArchiveCache.IsUsable(destination, token));
        using var archive = ModArchive.Open(destination, token);
        Assert.Equal(HeaderBytes, archive.Read(Header));
        Assert.Equal(ExportBytes, archive.Read(Exports));
    }

    [Fact]
    public async Task CancellationBeforePublishLeavesExistingArchiveAndChecksumIntact()
    {
        var token = TestContext.Current.CancellationToken;
        var staged = WritePak();
        var destination = Path.Combine(_work.FullName, "modio-12-34.pak");
        byte[] previous = [5, 6, 7];
        var checksum = Convert.ToHexString(SHA256.HashData(previous));
        await File.WriteAllBytesAsync(destination, previous, token);
        await File.WriteAllTextAsync(destination + ".sha256", checksum, token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ModIoArchiveCache.PublishAsync(staged, destination, new CancellationToken(canceled: true)));
        Assert.True(File.Exists(staged));
        Assert.False(File.Exists(staged + ".sha256"));
        Assert.Equal(previous, await File.ReadAllBytesAsync(destination, token));
        Assert.Equal(checksum, await File.ReadAllTextAsync(destination + ".sha256", token));
    }

    [Theory]
    [InlineData(0, '0')]
    [InlineData(63, 'A')]
    [InlineData(64, 'G')]
    [InlineData(64, '0')]
    [InlineData(65, 'A')]
    public void InvalidChecksumFileCannotFallBackToReadablePak(int length, char digit)
    {
        var pak = WritePak();
        var token = TestContext.Current.CancellationToken;
        Assert.True(ModIoArchiveCache.IsUsable(pak, token));
        File.WriteAllText(pak + ".sha256", new string(digit, length));
        Assert.False(ModIoArchiveCache.IsUsable(pak, token));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task LockedArchiveOrChecksumKeepsPreviousPairUsable(bool lockChecksum, bool hasChecksum)
    {
        var token = TestContext.Current.CancellationToken;
        var pak = WritePak();
        var destination = Path.Combine(_work.FullName, "modio-12-34.zip");
        File.Move(WriteZip(pak), destination);
        var staged = WriteZip(pak, zip => zip.CreateEntry("new-version.txt"));
        var previous = await File.ReadAllBytesAsync(destination, token);
        var checksum = destination + ".sha256";
        var previousDigest = Convert.ToHexString(SHA256.HashData(previous));
        if (hasChecksum) await File.WriteAllTextAsync(checksum, previousDigest, token);
        var before = Directory.GetFiles(_work.FullName).Order().ToArray();

        await using (File.Open(lockChecksum ? checksum : destination, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var failure = await Record.ExceptionAsync(() => ModIoArchiveCache.PublishAsync(staged, destination, token));
            Assert.True(failure is IOException or UnauthorizedAccessException);
        }

        Assert.Equal(previous, await File.ReadAllBytesAsync(destination, token));
        Assert.Equal(before, Directory.GetFiles(_work.FullName).Order());
        if (hasChecksum) Assert.Equal(previousDigest, await File.ReadAllTextAsync(checksum, token));
        Assert.True(ModIoArchiveCache.IsUsable(destination, token));
    }

    [Fact]
    public async Task BusyDestinationOnlyBlocksPublicationOfThatVersion()
    {
        var token = TestContext.Current.CancellationToken;
        var staged = WritePak();
        var blocked = Path.Combine(_work.FullName, "modio-12-34.pak");
        var other = Path.Combine(_work.FullName, "modio-12-35.pak");
        await using var writer = File.Open(blocked + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await Assert.ThrowsAnyAsync<IOException>(() => ModIoArchiveCache.PublishAsync(staged, blocked, token));
        Assert.False(File.Exists(blocked));
        Assert.False(File.Exists(blocked + ".sha256"));
        Assert.False(File.Exists(staged + ".sha256"));
        await ModIoArchiveCache.PublishAsync(staged, other, token);
        Assert.True(ModIoArchiveCache.IsUsable(other, token));
        Assert.False(File.Exists(other + ".lock"));
    }

    private string WritePak()
    {
        var path = Path.Combine(_work.FullName, "test.pak");
        using var stream = File.Create(path);
        using var builder = new PakBuilder();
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
