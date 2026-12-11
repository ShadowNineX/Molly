using System.Text;
using Molly.Core.Profiles;

namespace Molly.Core.Tests.Profiles;

public sealed class ModListExchangeTests
{
    private const string Hash = "1234567890ABCDEF1234567890ABCDEF1234567890ABCDEF1234567890ABCDEF";

    [Fact]
    public async Task RoundTripPreservesOrderWithUnpinnedUrlIdFallbackAndLocalReferences()
    {
        ProfileMod[] mods =
        [
            new(Guid.NewGuid(), "Music", @"C:\ArchiveCache\remote.zip", Enabled: false,
                ModIoId: 31, ModIoFileId: 82, Version: "1.7.2",
                ModIoUrl: "https://www.mod.io/g/drg/m/music/?utm_source=sample#31/82"),
            new(Guid.NewGuid(), "Texture", @"C:\ArchiveCache\texture.zip", ModIoId: 2_500_000_001,
                ModIoUrl: "https://mod.io/g/other/m/texture"),
            new(Guid.NewGuid(), "Extra caves", $@"C:\ArchiveCache\local-{Hash}.zip"),
            new(Guid.NewGuid(), "Different palette", @"D:\Archives\palette.pak"),
            new(Guid.NewGuid(), "Lighting", @"C:\ArchiveCache\lighting.pak", ModIoId: 55),
        ];
        using var stream = new MemoryStream();

        await ModListExchange.WriteAsync(stream, mods, TestContext.Current.CancellationToken);

        var hash = Hash.ToLowerInvariant();
        var text = Encoding.UTF8.GetString(stream.ToArray());
        Assert.Equal($"https://mod.io/g/drg/m/music\nmodio:2500000001\nlocal:{hash}:Extra caves.zip\nlocal:-:Different palette.pak\nmodio:55\n", text);

        stream.Position = 0;
        var entries = await ModListExchange.ReadAsync(stream, TestContext.Current.CancellationToken);

        Assert.Equal(new SharedModListEntry[]
        {
            new("https://mod.io/g/drg/m/music", null, null, null),
            new(null, 2_500_000_001L, null, null),
            new(null, null, "Extra caves.zip", hash),
            new(null, null, "Different palette.pak", null),
            new(null, 55, null, null),
        }, entries);
        Assert.True(stream.CanRead);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadPreservesMintPinsAndListOrderAcrossCommentsAndLineEndings(bool fromFile)
    {
        var text = "# Mint list\r\n\r\n  https://www.mod.io/g/drg/m/music/?q=1#31/82   \r\n" +
            "https://mod.io/g/drg/m/caves#47\n  # notes\n" +
            "https://mod.io/g/drg/m/music#31/82\nhttps://mod.io/g/drg/m/palette#comments";
        using var stream = new MemoryStream([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)]);

        var cancellation = TestContext.Current.CancellationToken;
        var entries = fromFile
            ? await ModListExchange.ReadAsync(stream, cancellation)
            : await ModListExchange.ReadTextAsync(text, cancellation);

        Assert.Equal(new[]
        {
            "https://mod.io/g/drg/m/music#31/82",
            "https://mod.io/g/drg/m/caves#47",
            "https://mod.io/g/drg/m/music#31/82",
            "https://mod.io/g/drg/m/palette",
        }, entries.Select(item => item.ModIoUrl));
        Assert.All(entries, entry => Assert.Null(entry.ModIoId));
    }

    [Fact]
    public async Task ReadNormalizesLocalHashAndPreservesUnicodeFilename()
    {
        var entries = await ReadAsync($"local:{Hash}:Montagnes froides – édition.zip\n");

        Assert.Equal(new SharedModListEntry(null, null, "Montagnes froides – édition.zip", Hash.ToLowerInvariant()),
            Assert.Single(entries));
    }

    [Fact]
    public async Task ReadReturnsNoEntriesForAnEmptyOrCommentOnlyList()
    {
        Assert.Empty(await ReadAsync(string.Empty));
        Assert.Empty(await ReadAsync("  # Comment\n\n"));
    }

    [Theory]
    [InlineData("https://example.com/g/drg/m/music", "Deep Rock Galactic mod.io link")]
    [InlineData("https://mod.io/g/other/m/music", "Deep Rock Galactic mod.io link")]
    [InlineData("https://mod.io/g/drg/m/music#31/0", "Deep Rock Galactic mod.io link")]
    [InlineData("modio:0", "needs a positive mod.io ID")]
    [InlineData("modio:9223372036854775808", "needs a positive mod.io ID")]
    [InlineData("local:file.pak", "local:hash:filename form")]
    [InlineData("local:malformed:file.pak", "hexadecimal SHA-256 hash")]
    [InlineData("local:-:../file.pak", "filename without directories")]
    [InlineData("local:-:C:\\folder\\file.pak", "filename without directories")]
    [InlineData("local:-:NUL.pak", "filename without directories")]
    [InlineData("local:-:file.exe", "filename without directories")]
    public async Task ReadReportsThePhysicalLineForInvalidEntries(string entry, string expectedMessage)
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync($"# Comment\n\nmodio:1\n{entry}\n"));

        Assert.Contains("Mod list line 4", error.Message, StringComparison.Ordinal);
        Assert.Contains(expectedMessage, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadRejectsInvalidUtf8AfterTheByteOrderMark()
    {
        using var stream = new MemoryStream([0xEF, 0xBB, 0xBF, 0xFF]);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ModListExchange.ReadAsync(stream, TestContext.Current.CancellationToken));

        Assert.Contains("valid UTF-8", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteReportsInvalidReferenceBeforeWritingAnyLines()
    {
        ProfileMod[] mods =
        [
            new(Guid.NewGuid(), "Music", "music.pak", ModIoId: 31),
            new(Guid.NewGuid(), "Palette", "palette.exe"),
        ];
        using var stream = new MemoryStream();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ModListExchange.WriteAsync(stream, mods, TestContext.Current.CancellationToken));

        Assert.Contains("Mod list entry 2", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, stream.Length);
    }

    private static async Task<IReadOnlyList<SharedModListEntry>> ReadAsync(string text)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return await ModListExchange.ReadAsync(stream, TestContext.Current.CancellationToken);
    }
}
