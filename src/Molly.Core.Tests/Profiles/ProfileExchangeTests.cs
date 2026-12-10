using System.Text;
using System.Text.Json;
using Molly.Core.Profiles;

namespace Molly.Core.Tests.Profiles;

public sealed class ProfileExchangeTests
{
    private const string Hash = "1234567890ABCDEF1234567890ABCDEF1234567890ABCDEF1234567890ABCDEF";
    private const string OtherHash = "ABCDEF1234567890ABCDEF1234567890ABCDEF1234567890ABCDEF1234567890";

    [Fact]
    public async Task RoundTripPreservesModOrderAndPortableReferences()
    {
        var archiveId = Guid.NewGuid();
        var profile = new ModProfile("Cave night", @"D:\DRG\FSD\Content\Paks\FSD-WindowsNoEditor.pak",
        [
            new(Guid.NewGuid(), "Music", @"C:\ArchiveCache\remote.zip", Enabled: false,
                ModIoId: 2_500_000_001, ModIoFileId: 2_500_000_002, Version: "1.7.2", ModIoUrl: "https://mod.io/g/drg/m/music",
                RequiredModIoIds: [9, 8]),
            new(archiveId, "Extra caves", $@"C:\ArchiveCache\local-{Hash}.zip"),
            new(Guid.NewGuid(), "Shared dependency", @"D:\OtherCache\dependency.pak", ModIoId: 9, ModIoFileId: 12),
        ]);
        using var stream = new MemoryStream();

        await ProfileExchange.WriteAsync(stream, profile, TestContext.Current.CancellationToken);

        var json = Encoding.UTF8.GetString(stream.ToArray());
        using var document = JsonDocument.Parse(json);
        Assert.Equal(1, document.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.DoesNotContain("ArchiveCache", json, StringComparison.Ordinal);
        Assert.DoesNotContain("OtherCache", json, StringComparison.Ordinal);
        Assert.DoesNotContain("FSD-WindowsNoEditor", json, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", json, StringComparison.Ordinal);
        Assert.DoesNotContain(archiveId.ToString(), json, StringComparison.Ordinal);

        stream.Position = 0;
        var imported = await ProfileExchange.ReadAsync(stream, TestContext.Current.CancellationToken);

        Assert.Equal("Cave night", imported.Name);
        Assert.Collection(imported.Mods,
            mod =>
            {
                Assert.Equal("Music", mod.Name);
                Assert.False(mod.Enabled);
                Assert.Equal(2_500_000_001L, mod.ModIoId);
                Assert.Equal(2_500_000_002L, mod.ModIoFileId);
                Assert.Equal("1.7.2", mod.Version);
                Assert.Equal(new long[] { 9, 8 }, mod.RequiredModIoIds);
                Assert.Null(mod.ArchiveFileName);
                Assert.Null(mod.ArchiveSha256);
            },
            mod =>
            {
                Assert.Equal("Extra caves", mod.Name);
                Assert.True(mod.Enabled);
                Assert.Null(mod.ModIoId);
                Assert.Null(mod.ModIoFileId);
                Assert.Equal("Extra caves.zip", mod.ArchiveFileName);
                Assert.Equal(Hash.ToLowerInvariant(), mod.ArchiveSha256);
            },
            mod =>
            {
                Assert.Equal("Shared dependency", mod.Name);
                Assert.Equal(9L, mod.ModIoId);
                Assert.Equal(12L, mod.ModIoFileId);
            });
    }

    [Fact]
    public async Task WriteUsesSafeBasenameWhenDisplayNameCannotBeAFilename()
    {
        var profile = new ModProfile("Shared", null,
            [new ProfileMod(Guid.NewGuid(), "Palette: Cool", "D:/Archives/Palette.PAK")]);
        using var stream = new MemoryStream();

        await ProfileExchange.WriteAsync(stream, profile, TestContext.Current.CancellationToken);
        stream.Position = 0;
        var imported = await ProfileExchange.ReadAsync(stream, TestContext.Current.CancellationToken);

        var mod = Assert.Single(imported.Mods);
        Assert.Equal("Palette: Cool", mod.Name);
        Assert.Equal("Palette.PAK", mod.ArchiveFileName);
        Assert.Null(mod.ArchiveSha256);
    }

    [Fact]
    public async Task RoundTripPreservesAnEmptyProfile()
    {
        using var stream = new MemoryStream();

        await ProfileExchange.WriteAsync(stream, ModProfile.CreateDefault(), TestContext.Current.CancellationToken);
        stream.Position = 0;
        var imported = await ProfileExchange.ReadAsync(stream, TestContext.Current.CancellationToken);

        Assert.Equal("Default profile", imported.Name);
        Assert.Empty(imported.Mods);
    }

    [Theory]
    [InlineData("null", "empty")]
    [InlineData("{", "invalid Molly profile JSON")]
    [InlineData("""{"name":"Shared","mods":[]}""", "missing required fields")]
    [InlineData("""{"schemaVersion":2,"name":"Shared","mods":[]}""", "format version 2")]
    [InlineData("""{"schemaVersion":1,"name":null,"mods":[]}""", "needs a name")]
    [InlineData("""{"schemaVersion":1,"name":"Shared","mods":null}""", "needs a mod list")]
    [InlineData("""{"schemaVersion":1,"name":"Shared","mods":[null]}""", "mod 1 needs a name")]
    [InlineData("""{"schemaVersion":1,"name":"Shared","mods":[{"name":"Local","archiveFileName":"file.pak"}]}""",
        "missing required fields")]
    [InlineData("""{"schemaVersion":1,"name":"Shared","name":"Other","mods":[]}""", "invalid Molly profile JSON")]
    public async Task ReadRejectsInvalidProfileDocuments(string json, string expectedMessage)
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(json));

        Assert.Contains(expectedMessage, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(""" "modIoId":4 """, "positive mod.io mod and file IDs")]
    [InlineData(""" "modIoFileId":5 """, "positive mod.io mod and file IDs")]
    [InlineData(""" "modIoId":0,"modIoFileId":5 """, "positive mod.io mod and file IDs")]
    [InlineData(""" "modIoId":4,"modIoFileId":-5 """, "positive mod.io mod and file IDs")]
    [InlineData(""" "modIoId":4,"modIoFileId":5,"archiveFileName":"file.pak" """, "both a mod.io reference and a local archive reference")]
    [InlineData(""" "archiveFileName":null """, "without directories")]
    [InlineData(""" "archiveFileName":"sub/file.pak" """, "without directories")]
    [InlineData(""" "archiveFileName":"..\\file.zip" """, "without directories")]
    [InlineData(""" "archiveFileName":"C:\\mods\\file.pak" """, "without directories")]
    [InlineData(""" "archiveFileName":"file:extra.zip" """, "without directories")]
    [InlineData(""" "archiveFileName":"NUL.pak" """, "without directories")]
    [InlineData(""" "archiveFileName":"mods.exe" """, "without directories")]
    [InlineData(""" "archiveFileName":"file.pak","archiveSha256":"123" """, "64 hexadecimal characters")]
    [InlineData(""" "archiveFileName":"file.zip","requiredModIoIds":[0] """, "unique, positive mod.io dependency IDs")]
    [InlineData(""" "archiveFileName":"file.zip","requiredModIoIds":[3,3] """, "unique, positive mod.io dependency IDs")]
    [InlineData(""" "archiveFileName":"file.zip","requiredModIoIds":[null] """, "invalid Molly profile JSON")]
    public async Task ReadRejectsInvalidModReferences(string fields, string expectedMessage)
    {
        var json = WithMods($$"""{"name":"Mod","enabled":false,{{fields}}}""");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(json));

        Assert.Contains(expectedMessage, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadRejectsRepeatedModIoModsWithDifferentPinnedFiles()
    {
        var json = WithMods("""{"name":"One","enabled":true,"modIoId":8,"modIoFileId":11}""",
            """{"name":"Two","enabled":false,"modIoId":8,"modIoFileId":12}""");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(json));

        Assert.Contains("repeats mod.io mod 8", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadRejectsRepeatedUnhashedFilenamesIgnoringCase()
    {
        var json = WithMods("""{"name":"One","enabled":true,"archiveFileName":"Mods.PAK"}""",
            """{"name":"Two","enabled":false,"archiveFileName":"mods.pak"}""");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(json));

        Assert.Contains("repeats a local archive filename", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadRejectsRepeatedHashesAcrossDifferentFilenames()
    {
        var json = WithMods($$"""{"name":"One","enabled":true,"archiveFileName":"One.pak","archiveSha256":"{{Hash}}"}""",
            $$"""{"name":"Two","enabled":false,"archiveFileName":"Two.pak","archiveSha256":"{{Hash.ToLowerInvariant()}}"}""");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(json));

        Assert.Contains("repeats a local archive hash", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAcceptsSameFilenameWhenArchiveHashesDiffer()
    {
        var json = WithMods($$"""{"name":"One","enabled":true,"archiveFileName":"Mods.pak","archiveSha256":"{{Hash}}"}""",
            $$"""{"name":"Two","enabled":false,"archiveFileName":"mods.pak","archiveSha256":"{{OtherHash}}"}""");

        var profile = await ReadAsync(json);

        Assert.Equal([Hash.ToLowerInvariant(), OtherHash.ToLowerInvariant()], profile.Mods.Select(mod => mod.ArchiveSha256));
    }

    private static string WithMods(params string[] mods) =>
        $$"""{"schemaVersion":1,"name":"Shared","mods":[{{string.Join(',', mods)}}]}""";

    private static async Task<SharedProfile> ReadAsync(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await ProfileExchange.ReadAsync(stream, TestContext.Current.CancellationToken);
    }
}
