using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Molly.Core.ModIo;
using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class LobbyModLookupTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("molly-live-lobby-");
    private string Folder => Path.Combine(_root.FullName, "SaveGames", "MollyLobby");
    private string Slot(string name) => Path.Combine(Folder, name + ".sav");
    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData("request-42.sav", 42)]
    [InlineData("request-2147483647.sav", int.MaxValue)]
    [InlineData("request-0.sav", 0)]
    [InlineData("request-2147483648.sav", 0)]
    [InlineData("request-0042.sav", 0)]
    [InlineData("request--1.sav", 0)]
    [InlineData("request-+1.sav", 0)]
    [InlineData("request-.sav", 0)]
    [InlineData("request-1.sav.tmp", 0)]
    [InlineData("request-../2.sav", 0)]
    [InlineData("request-1&other=2.sav", 0)]
    [InlineData("reply-5.sav", 0)]
    [InlineData("ready.sav", 0)]
    [InlineData("request-５.sav", 0)]
    [InlineData(null, 0)]
    public void AcceptsOnlyCanonicalRequestIds(string? name, int expected)
    {
        bool valid = LobbyModLookup.TryReadId(name, LobbyModLookup.Request, out int id);
        Assert.Equal(expected > 0, valid);
        if (valid) Assert.Equal(expected, id);
    }

    [Fact]
    public void ReplyCarriesOnlyABoundedUnicodeString()
    {
        var title = "水晶\0\n" + new string('M', 120);
        var bytes = LobbyModLookup.EncodeTitle(title);
        Assert.Equal("水晶" + new string('M', 94), ReadTitle(bytes));
        Assert.True(bytes.Length < 512);
    }

    [Fact]
    public async Task HoverGroupsIdsAndCleansOnlyItsOwnTemporaryFiles()
    {
        Directory.CreateDirectory(Folder);
        var player = Path.Combine(_root.FullName, "SaveGames", "Player.sav");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(player, "untouched", token);
        await File.WriteAllTextAsync(Slot("user-file"), "untouched", token);
        await File.WriteAllTextAsync(Slot("reply-99"), "stale", token);
        using var handler = new LookupHandler();
        using var client = Client(handler);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var worker = LobbyModLookup.ServeAsync(_root.FullName, client, stop.Token);
        try
        {
            Assert.True(File.Exists(Slot("ready")));
            Assert.False(File.Exists(Slot("reply-99")));
            Assert.Empty(handler.Queries);
            File.WriteAllText(Slot("request-42"), "ignored");
            File.WriteAllText(Slot("request-53"), "ignored");
            File.WriteAllText(Slot("request-99"), "unlisted");
            await AwaitFileAsync(Slot("reply-53"), worker, token);
            Assert.Equal("Crystals", ReadTitle(await File.ReadAllBytesAsync(Slot("reply-42"), token)));
            Assert.Equal("水晶", ReadTitle(await File.ReadAllBytesAsync(Slot("reply-53"), token)));
            Assert.False(File.Exists(Slot("reply-99")));
            Assert.False(File.Exists(Slot("reply-17")));
            File.Delete(Slot("request-42"));
            File.WriteAllBytes(Slot("request-42"), []);
            await Task.Delay(390, token);
            var query = Uri.UnescapeDataString(Assert.Single(handler.Queries));
            Assert.Contains("id-in=", query);
            Assert.Contains("_limit=3", query);
            Assert.DoesNotContain("ignored", query);
        }
        finally { await StopAsync(stop, worker); }
        Assert.Equal("untouched", await File.ReadAllTextAsync(player, token));
        Assert.Equal(Slot("user-file"), Assert.Single(Directory.GetFiles(Folder)));
    }

    [Fact]
    public async Task APrivateModDoesNotPreventTheNextHover()
    {
        using var handler = new LookupHandler();
        using var client = Client(handler);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var worker = LobbyModLookup.ServeAsync(_root.FullName, client, stop.Token);
        try
        {
            File.WriteAllBytes(Slot("request-99"), []);
            await handler.Missing.Task.WaitAsync(TimeSpan.FromSeconds(4), stop.Token);
            File.WriteAllBytes(Slot("request-42"), []);
            await AwaitFileAsync(Slot("reply-42"), worker, stop.Token);
            Assert.False(File.Exists(Slot("reply-99")));
            Assert.Equal(2, handler.Queries.Count);
        }
        finally { await StopAsync(stop, worker); }
        Assert.Empty(Directory.GetFiles(Folder));
    }

    [Fact]
    public async Task CancellingInFlightMetadataDoesNotLeaveAReplyOrKeepTheWorkerAlive()
    {
        using var handler = new LookupHandler { Stall = true };
        using var client = Client(handler);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var worker = LobbyModLookup.ServeAsync(_root.FullName, client, stop.Token);
        File.WriteAllBytes(Slot("request-99"), []);
        await handler.Missing.Task.WaitAsync(TimeSpan.FromSeconds(4), stop.Token);
        await StopAsync(stop, worker);
        Assert.Empty(Directory.GetFiles(Folder));
    }

    private static async Task StopAsync(CancellationTokenSource stop, Task worker)
    {
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            worker.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
    }

    private static async Task AwaitFileAsync(string path, Task worker, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        while (!File.Exists(path))
        {
            if (worker.IsCompleted) await worker;
            await Task.Delay(25, timeout.Token);
        }
    }

    private static string ReadTitle(byte[] bytes)
    {
        using var reader = new BinaryReader(new MemoryStream(bytes));
        Assert.Equal("GVAS", Encoding.ASCII.GetString(reader.ReadBytes(4)));
        Assert.Equal(2, reader.ReadInt32());
        Assert.Equal(522, reader.ReadInt32());
        reader.BaseStream.Position += 22;
        Assert.EndsWith(".MollyLobbyReply_C", Text());
        Assert.Equal("Title", Text());
        Assert.Equal("StrProperty", Text());
        int size = reader.ReadInt32();
        Assert.Equal(0, reader.ReadInt32());
        Assert.Equal(0, reader.ReadByte());
        int length = -reader.ReadInt32();
        Assert.Equal(size, 4 + length * 2);
        var result = Encoding.Unicode.GetString(reader.ReadBytes(length * 2));
        Assert.Equal("None", Text());
        Assert.Equal(bytes.Length, reader.BaseStream.Position);
        return result.TrimEnd('\0');
        string Text() => Encoding.ASCII.GetString(reader.ReadBytes(reader.ReadInt32())).TrimEnd('\0');
    }

    private static ModIoClient Client(LookupHandler handler) =>
        new(new ModIoCredential(ModIoCredentialKind.OAuthToken, "test-fixture"), null, handler);

    private sealed class LookupHandler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Queries { get; } = new();
        public TaskCompletionSource Missing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Stall { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = Assert.IsType<Uri>(request.RequestUri, exactMatch: false);
            Assert.Equal("api.mod.io", uri.Host);
            Queries.Enqueue(uri.PathAndQuery);
            if (uri.AbsolutePath == "/v1/games/2475/mods/99")
            {
                Missing.TrySetResult();
                if (Stall) await Task.Delay(Timeout.Infinite, token);
                return new(HttpStatusCode.NotFound);
            }
            const string first = """{"id":42,"name":"Crystals","name_id":"crystals"}""";
            var body = uri.AbsolutePath switch
            {
                "/v1/games/2475/mods/42" => first,
                "/v1/games/2475/mods" => $$"""{"data":[{{first}},{"id":53,"name":"水晶","name_id":"ice"},{"id":17,"name":"Other","name_id":"other"}]}""",
                _ => throw new InvalidOperationException("Unexpected API endpoint.")
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
