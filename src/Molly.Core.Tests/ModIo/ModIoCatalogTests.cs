using System.Net;
using System.Text;
using Molly.Core.ModIo;

namespace Molly.Core.Tests.ModIo;

public sealed class ModIoCatalogTests
{
    [Fact]
    public async Task ExactIdSearchUsesOneDeduplicatedBatchAndKeepsFilters()
    {
        int requests = 0;
        using var handler = new CatalogHandler(query =>
        {
            requests++;
            Assert.Equal("42%2C53", query["id-in"]);
            Assert.Equal("Approved", query["tags-in"]);
            Assert.False(query.ContainsKey("_q"));
            return """{"result_total":99,"data":[{"id":42,"name":"Dwarf","name_id":"dwarf"},{"id":7,"name":"Other","name_id":"other"}]}""";
        });
        using var client = CreateClient(handler);
        var token = TestContext.Current.CancellationToken;
        var query = ModIoCatalogQuery.Search("ID: 42, 53 042").InCategory(ModIoApprovalCategory.Approved);
        var result = await query.FetchAsync(client, cancellationToken: token);
        Assert.Equal("Dwarf", Assert.Single(result.Mods).Name);
        Assert.Null(result.NextOffset);
        Assert.Same(result, await query.FetchAsync(client, cancellationToken: token));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task InvalidOrIncompleteIdSearchDoesNotSendFreeText()
    {
        using var handler = new CatalogHandler(_ => throw new InvalidOperationException("Unexpected HTTP request."));
        using var client = CreateClient(handler);
        foreach (var query in new[] { "id:", "id:0", "id:1,-2", "id:1,abc", "id:" + string.Join(',', Enumerable.Range(1, 51)) })
            Assert.Empty(await client.SearchAsync(query, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task LobbyNamesReuseBrowsedNamesAndCacheBothLobbyCategories()
    {
        int requests = 0;
        using var handler = new CatalogHandler(query =>
        {
            if (query.ContainsKey("_q")) return """{"data":[{"id":42,"name":"Dwarf","name_id":"dwarf"}]}""";
            requests++;
            Assert.Equal("100", query["_limit"]);
            Assert.Equal("-downloads_total", query["_sort"]);
            return query.GetValueOrDefault("tags-in") switch
            {
                "Approved" => """{"data":[{"id":11,"name":"Approved mod"}]}""",
                "Sandbox" => """{"data":[{"id":12,"name":"Sandbox mod"}]}""",
                _ => """{"data":[{"id":10,"name":"Crystals"}]}"""
            };
        });
        using var client = CreateClient(handler);
        var token = TestContext.Current.CancellationToken;
        await client.SearchAsync("Dwarf", token);
        using var cache = new LobbyDirectory();
        var names = await client.GetLobbyModNamesAsync(cache.Path, token);
        Assert.Equal("Dwarf", names[42]);
        Assert.Equal("Crystals", names[10]);
        Assert.Equal("Approved mod", names[11]);
        Assert.Equal("Sandbox mod", names[12]);
        Assert.Equal(names, await client.GetLobbyModNamesAsync(cache.Path, token));
        using var reopened = CreateClient(handler);
        var persisted = await reopened.GetLobbyModNamesAsync(cache.Path, token);
        Assert.Equal(3, persisted.Count);
        Assert.False(persisted.ContainsKey(42));
        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task OfflineLobbyNamesKeepPreviouslyBrowsedEntries()
    {
        using var handler = new CatalogHandler(query => query.ContainsKey("_q")
            ? """{"data":[{"id":51,"name":"Existing","name_id":"existing"}]}"""
            : throw new HttpRequestException("Offline"));
        using var client = CreateClient(handler);
        var token = TestContext.Current.CancellationToken;
        await client.SearchAsync("Existing", token);
        using var cache = new LobbyDirectory();
        Assert.Equal("Existing", (await client.GetLobbyModNamesAsync(cache.Path, token))[51]);
    }

    [Fact]
    public async Task ManualMatchesSurviveOfflineRestartWithoutSavingCatalogDetails()
    {
        using var cache = new LobbyDirectory();
        using var handler = new CatalogHandler(query => query.ContainsKey("id-in")
            ? """{"data":[{"id":42,"name":"Dwarf","name_id":"dwarf","summary":"discard this"}]}"""
            : throw new HttpRequestException("Offline"));
        var token = TestContext.Current.CancellationToken;
        using var client = CreateClient(handler);
        await client.SearchAsync("id:42,53", token);
        Assert.Equal("Dwarf", (await client.GetLobbyModNamesAsync(cache.Path, token))[42]);
        var file = await File.ReadAllTextAsync(Path.Combine(cache.Path, "lobby-names.json"), token);
        Assert.DoesNotContain("discard this", file);
        Assert.DoesNotContain("fixture-value", file);
        using var offline = new CatalogHandler(_ => throw new InvalidOperationException("Early retry"));
        using var reopened = CreateClient(offline);
        Assert.Equal("Dwarf", Assert.Single(await reopened.GetLobbyModNamesAsync(cache.Path, token)).Value);
    }

    [Fact]
    public async Task LobbyCatalogFollowsOffsetsAndIgnoresInvalidRows()
    {
        using var cache = new LobbyDirectory();
        using var handler = new CatalogHandler(query => (query.GetValueOrDefault("tags-in"), query["_offset"]) switch
        {
            (null, "0") => """{"data":[{"id":0,"name":"Bad"},null]}""",
            ("Approved", "0") => """{"result_total":3,"data":[{"id":1,"name":"Crystal"},{"id":2,"name":null}]}""",
            ("Approved", "2") => """{"result_total":3,"data":[{"id":3,"name":"Driller"}]}""",
            ("Sandbox", "0") => """{"data":[]}""",
            _ => throw new InvalidOperationException("Unexpected page.")
        });
        using var client = CreateClient(handler);
        var names = await client.GetLobbyModNamesAsync(cache.Path, TestContext.Current.CancellationToken);
        Assert.Equal(2, names.Count);
        Assert.Equal("Driller", names[3]);
    }

    [Fact]
    public async Task LobbyCatalogStopsAtThePageBudgetAndRecoversFromCorruptCache()
    {
        using var cache = new LobbyDirectory();
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(cache.Path, "lobby-names.json"), "{", token);
        int requests = 0;
        using var handler = new CatalogHandler(_ =>
        {
            requests++;
            return """{"result_total":99999,"data":[{"id":1,"name":"Crystal"}]}""";
        });
        using var client = CreateClient(handler);
        Assert.Single(await client.GetLobbyModNamesAsync(cache.Path, token));
        Assert.Equal(1 + 2 * LobbyNameIndex.PagesPerCategory, requests);
    }

    [Fact]
    public async Task CachedLobbyNamesCannotCrossCredentialScopes()
    {
        using var cache = new LobbyDirectory();
        using var handler = new CatalogHandler(_ => """{"data":[{"id":5,"name":"First scope"}]}""");
        using var client = CreateClient(handler);
        var token = TestContext.Current.CancellationToken;
        Assert.Single(await client.GetLobbyModNamesAsync(cache.Path, token));
        string path = Path.Combine(cache.Path, "lobby-names.json");
        Assert.Null(await LobbyNameIndex.ReadAsync(path, "other", token));
    }

    [Fact]
    public async Task OfflineRefreshKeepsPreviousCatalogAndExplicitNames()
    {
        using var cache = new LobbyDirectory();
        using var handler = new CatalogHandler(_ => """{"data":[{"id":7,"name":"Crystal","name_id":"crystal"}]}""");
        using var client = CreateClient(handler);
        var token = TestContext.Current.CancellationToken;
        await client.SearchAsync("id:7", token);
        await client.GetLobbyModNamesAsync(cache.Path, token);
        string path = Path.Combine(cache.Path, "lobby-names.json");
        var saved = System.Text.Json.JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, token),
            ModIoJsonContext.Default.LobbyNameIndex)!;
        await (saved with { RefreshAfter = DateTimeOffset.UnixEpoch, Catalog = new() { [9] = "Old name" } })
            .SaveAsync(path, token);
        using var offline = new CatalogHandler(_ => throw new HttpRequestException("Offline"));
        using var reopened = CreateClient(offline);
        var names = await reopened.GetLobbyModNamesAsync(cache.Path, token);
        Assert.Equal("Old name", names[9]);
        Assert.Equal("Crystal", names[7]);
    }

    [Fact]
    public async Task CancelledLookupDoesNotWriteAnEmptySnapshot()
    {
        using var cache = new LobbyDirectory();
        using var handler = new CatalogHandler(_ => throw new InvalidOperationException("Unexpected request"));
        using var client = CreateClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetLobbyModNamesAsync(cache.Path, new CancellationToken(canceled: true)));
        Assert.Empty(Directory.GetFiles(cache.Path));
    }

    [Fact]
    public void LobbyNamesRemainBoundedAndIsolatedByCredential()
    {
        var cache = new ModIoMetadataCache(TimeProvider.System);
        for (int id = 1; id <= 1025; id++)
            cache.RememberMod("scope", new ModIoMod(id, "Public", "mod", "", "", null, null), cache.BeginRead());
        var names = cache.LobbyNames("scope");
        Assert.Equal(1024, names.Count);
        Assert.False(names.ContainsKey(1));
        Assert.Empty(cache.LobbyNames("other"));
    }

    [Fact]
    public async Task FluentQueriesAreReusableAndShareTheExistingRequestCache()
    {
        int requests = 0;
        using var handler = new CatalogHandler(query =>
        {
            requests++;
            Assert.Equal("shout%20%26%20flare", query["_q"]);
            Assert.Equal("Verified", query["tags-in"]);
            Assert.Equal("-date_updated", query["_sort"]);
            Assert.Equal("13", query["_offset"]);
            return """{"data":[{"id":42,"name":"Fixture","name_id":"fixture"}]}""";
        });
        using var client = CreateClient(handler);
        var token = TestContext.Current.CancellationToken;
        var search = ModIoCatalogQuery.Search("  shout & flare  ");
        var filtered = search.InCategory(ModIoApprovalCategory.Verified).SortBy(ModIoCatalogSort.RecentlyUpdated);
        Assert.Equal(ModIoApprovalCategory.All, search.Category);
        Assert.Equal(ModIoCatalogSort.Relevance, search.Sort);
        Assert.Equal(ModIoCatalogQuery.Search("shout & flare").SortBy(filtered.Sort).InCategory(filtered.Category), filtered);
        Assert.Equal(0, requests);

        var first = await filtered.FetchAsync(client, 13, token);
        var cached = await client.BrowseAsync(search.Term, filtered.Sort, filtered.Category, 13, token);
        Assert.Same(first, cached);
        Assert.Equal(1, requests);
        var fresh = await filtered.FetchAsync(client, 13, token, refresh: true);
        Assert.Equal(42, Assert.Single(fresh.Mods).Id);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData(ModIoCatalogSort.MostDownloaded, "-downloads_total")]
    [InlineData(ModIoCatalogSort.TrendingToday, "-downloads_today")]
    [InlineData(ModIoCatalogSort.TopRated, "-ratings_weighted_aggregate")]
    [InlineData(ModIoCatalogSort.RecentlyUpdated, "-date_updated")]
    [InlineData(ModIoCatalogSort.Newest, "-date_live")]
    [InlineData(ModIoCatalogSort.Relevance, null)]
    public async Task BrowseSendsSelectedSortAndEscapedQuery(ModIoCatalogSort sort, string? expectedSort)
    {
        using var handler = new CatalogHandler(query =>
        {
            Assert.Equal("50", query["_limit"]);
            Assert.Equal("13", query["_offset"]);
            Assert.Equal("turret%20%26%20flare%2B%23", query["_q"]);
            Assert.Equal(expectedSort, query.GetValueOrDefault("_sort"));
            return """{"result_total":14,"data":[{"id":42,"name":"Turret Mod","name_id":"turret-mod"}]}""";
        });
        using var client = CreateClient(handler);

        var page = await client.BrowseAsync("  turret & flare+#  ", sort, 13, TestContext.Current.CancellationToken);

        Assert.Equal(42, Assert.Single(page.Mods).Id);
        Assert.Null(page.NextOffset);
    }

    [Theory]
    [InlineData(ModIoCatalogSort.MostDownloaded)]
    [InlineData(ModIoCatalogSort.Relevance)]
    public async Task BrowseWithoutSearchTermUsesAllTimeDownloads(ModIoCatalogSort sort)
    {
        using var handler = new CatalogHandler(query =>
        {
            Assert.Equal("0", query["_offset"]);
            Assert.Equal("-downloads_total", query["_sort"]);
            Assert.DoesNotContain("_q", query.Keys);
            return """{"result_total":1,"data":[{"id":12,"name":"Popular Mod","name_id":"popular-mod"}]}""";
        });
        using var client = CreateClient(handler);

        var page = await client.BrowseAsync("  ", sort, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(12, Assert.Single(page.Mods).Id);
        Assert.Null(page.NextOffset);
    }

    [Theory]
    [InlineData(ModIoApprovalCategory.All, null)]
    [InlineData(ModIoApprovalCategory.Verified, "Verified")]
    [InlineData(ModIoApprovalCategory.Approved, "Approved")]
    [InlineData(ModIoApprovalCategory.Sandbox, "Sandbox")]
    public async Task BrowseCombinesApprovalCategoryWithSearchAndSort(ModIoApprovalCategory category, string? expectedTag)
    {
        using var handler = new CatalogHandler(query =>
        {
            Assert.Equal("13", query["_offset"]);
            Assert.Equal("turret%20%26%20flare", query["_q"]);
            Assert.Equal("-date_updated", query["_sort"]);
            Assert.Equal(expectedTag, query.GetValueOrDefault("tags-in"));
            return """{"result_total":14,"data":[{"id":42,"name":"Turret Mod","name_id":"turret-mod"}]}""";
        });
        using var client = CreateClient(handler);

        var page = await client.BrowseAsync("turret & flare", ModIoCatalogSort.RecentlyUpdated, category, 13,
            TestContext.Current.CancellationToken);

        Assert.Equal(42, Assert.Single(page.Mods).Id);
        Assert.Null(page.NextOffset);
    }

    [Theory]
    [InlineData("null", null)]
    [InlineData("[]", null)]
    [InlineData("[{\"name\":\"Auto-Verified\"},{\"name\":\"AimedForApproved\"},{\"name\":\"Sandbox \"}]", null)]
    [InlineData("[{\"name\":\"Verified\"},{\"name\":\"Approved\"}]", null)]
    [InlineData("[null,{}, {\"name\":\"vErIfIeD\"},{\"name\":\"VERIFIED\"}]", ModIoApprovalCategory.Verified)]
    [InlineData("[{\"name\":\"Approved\"},{\"name\":\"Gameplay\"}]", ModIoApprovalCategory.Approved)]
    [InlineData("[{\"name\":\"Sandbox\"}]", ModIoApprovalCategory.Sandbox)]
    public async Task BrowseRecognizesOnlyUnambiguousApprovalTags(string tagsJson, ModIoApprovalCategory? expectedCategory)
    {
        using var handler = new CatalogHandler(_ => $$"""
            {"data":[{"id":42,"name":"Turret Mod","name_id":"turret-mod","tags":{{tagsJson}}}]}
            """);
        using var client = CreateClient(handler);

        var page = await client.BrowseAsync("", ModIoCatalogSort.MostDownloaded, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(expectedCategory, Assert.Single(page.Mods).ApprovalCategory);
    }

    [Fact]
    public async Task BrowseAdvancesPastRowsMissingModMetadata()
    {
        using var handler = new CatalogHandler(query => query["_offset"] switch
        {
            "8" => """
                {"result_total":11,"data":[
                    {"id":12,"name":"Visible Mod","name_id":"visible-mod"},
                    {"id":13,"name":"Missing slug"}
                ]}
                """,
            "10" => """{"result_total":11,"data":[{"id":14,"name":"Final Mod","name_id":"final-mod"}]}""",
            _ => throw new InvalidOperationException("Unexpected catalog offset."),
        });
        using var client = CreateClient(handler);
        var cancellationToken = TestContext.Current.CancellationToken;

        var firstPage = await client.BrowseAsync("", ModIoCatalogSort.MostDownloaded, 8, cancellationToken);
        Assert.Equal(12, Assert.Single(firstPage.Mods).Id);
        var nextOffset = Assert.IsType<int>(firstPage.NextOffset);
        Assert.Equal(10, nextOffset);

        var finalPage = await client.BrowseAsync("", ModIoCatalogSort.MostDownloaded, nextOffset, cancellationToken);
        Assert.Equal(14, Assert.Single(finalPage.Mods).Id);
        Assert.Null(finalPage.NextOffset);
    }

    [Fact]
    public async Task BrowseStopsOnEmptyServerPageEvenIfTotalIsStale()
    {
        using var handler = new CatalogHandler(_ => """{"result_total":900,"data":[]}""");
        using var client = CreateClient(handler);

        var page = await client.BrowseAsync("", ModIoCatalogSort.MostDownloaded, 50, TestContext.Current.CancellationToken);

        Assert.Empty(page.Mods);
        Assert.Null(page.NextOffset);
    }

    [Theory]
    [InlineData(49, null)]
    [InlineData(50, 50)]
    public async Task BrowseInfersContinuationFromPageSizeWithoutTotal(int rowCount, int? expectedOffset)
    {
        const string mod = """{"id":10,"name":"Catalog Mod","name_id":"catalog-mod"}""";
        var rows = string.Join(',', Enumerable.Repeat(mod, rowCount));
        using var handler = new CatalogHandler(_ => $$"""{"data":[{{rows}}]}""");
        using var client = CreateClient(handler);

        var page = await client.BrowseAsync("", ModIoCatalogSort.MostDownloaded, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(rowCount, page.Mods.Count);
        Assert.Equal(expectedOffset, page.NextOffset);
    }

    [Fact]
    public async Task SearchPagePreservesDefaultSearchOrder()
    {
        using var handler = new CatalogHandler(query =>
        {
            Assert.Equal("9", query["_offset"]);
            Assert.Equal("turret", query["_q"]);
            Assert.DoesNotContain("_sort", query.Keys);
            return """{"result_total":10,"data":[{"id":42,"name":"Turret Mod","name_id":"turret-mod"}]}""";
        });
        using var client = CreateClient(handler);

        var mods = await client.SearchPageAsync("turret", 9, TestContext.Current.CancellationToken);

        Assert.Equal(42, Assert.Single(mods).Id);
    }

    [Fact]
    public async Task BrowseReturnsThumbnailAndPlaintextDetailsFromCatalogResponse()
    {
        using var handler = new CatalogHandler(_ => """
            {"result_total":1,"data":[{
                "id":42,
                "name":"Turret Mod",
                "name_id":"turret-mod",
                "summary":"Updates turrets.",
                "description":"<p>Updates turrets.</p>",
                "description_plaintext":"  Updates turrets.\nAdds new flare effects.  ",
                "submitted_by":{"username":"  Bosco Pilot  "},
                "logo":{"thumb_320x180":"https://assets.modcdn.io/turret.png"},
                "date_updated":1704067200,
                "stats":{"downloads_total":428,"ratings_total":21,"ratings_percentage_positive":95,"popularity_rank_position":13},
                "media":{
                    "images":[
                        {"original":"https://assets.modcdn.io/turret-one.png","thumb_1280x720":"https://assets.modcdn.io/turret-one-small.png"},
                        {"original":"https://assets.modcdn.io/turret-two.png"},
                        {"original":"https://example.com/not-mod-art.png"}
                    ],
                    "youtube":["https://youtu.be/example","http://youtube.com/insecure"],
                    "sketchfab":["https://sketchfab.com/models/example"]
                },
                "modfile":{"id":123,"version":"2.0"}
            }]}
            """);
        using var client = CreateClient(handler);

        var page = await client.BrowseAsync("", ModIoCatalogSort.MostDownloaded, cancellationToken: TestContext.Current.CancellationToken);

        var mod = Assert.Single(page.Mods);
        Assert.Equal(new Uri("https://assets.modcdn.io/turret.png"), mod.ThumbnailUri);
        Assert.Equal("Updates turrets.\nAdds new flare effects.", mod.Description);
        Assert.Equal("Bosco Pilot", mod.Author);
        Assert.Equal(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero), mod.UpdatedAt);
        Assert.Equal(428L, mod.DownloadCount);
        Assert.Equal(21, mod.RatingCount);
        Assert.Equal(95, mod.PositiveRatingPercent);
        Assert.Equal(13, mod.PopularityRank);
        Assert.Collection(mod.Screenshots,
            first => Assert.Equal(new ModIoScreenshot(new("https://assets.modcdn.io/turret-one-small.png"),
                new("https://assets.modcdn.io/turret-one.png")), first),
            second => Assert.Equal(new Uri("https://assets.modcdn.io/turret-two.png"), second.Preview));
        Assert.Equal([new Uri("https://youtu.be/example"), new Uri("https://sketchfab.com/models/example")], mod.MediaLinks);
        Assert.Equal(123L, mod.LatestFileId);
    }

    [Theory]
    [InlineData("http://assets.modcdn.io/thumbnail.png")]
    [InlineData("https://assets.modcdn.io:8443/thumbnail.png")]
    [InlineData("https://picture@assets.modcdn.io/thumbnail.png")]
    [InlineData("https://assets.modcdn.io.example.com/thumbnail.png")]
    [InlineData("https://notmodcdn.io/thumbnail.png")]
    public async Task BrowseHidesUntrustedThumbnailUris(string thumbnailUrl)
    {
        using var handler = new CatalogHandler(_ => $$$"""
            {"data":[{"id":42,"name":"Turret Mod","name_id":"turret-mod","logo":{"thumb_320x180":"{{{thumbnailUrl}}}"}}]}
            """);
        using var client = CreateClient(handler);

        var page = await client.BrowseAsync("", ModIoCatalogSort.MostDownloaded, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(page.Mods).ThumbnailUri);
    }

    [Fact]
    public async Task BrowseLeavesUnavailableDetailsAbsent()
    {
        using var handler = new CatalogHandler(_ => """
            {"data":[{
                "id":42,
                "name":"Turret Mod",
                "name_id":"turret-mod",
                "description":"<p>HTML-only details</p>",
                "submitted_by":{"username":" "},
                "date_updated":253402300800,
                "stats":{"downloads_total":-1}
            }]}
            """);
        using var client = CreateClient(handler);

        var page = await client.BrowseAsync("", ModIoCatalogSort.MostDownloaded, cancellationToken: TestContext.Current.CancellationToken);

        var mod = Assert.Single(page.Mods);
        Assert.Null(mod.ThumbnailUri);
        Assert.Null(mod.Description);
        Assert.Null(mod.Author);
        Assert.Null(mod.UpdatedAt);
        Assert.Null(mod.DownloadCount);
    }

    [Fact]
    public async Task BrowsePreservesTheFullDescriptionAndBoundsTheAuthor()
    {
        var descriptionPrefix = new string('d', 16_383);
        var authorPrefix = new string('a', 127);
        using var handler = new CatalogHandler(_ => $$"""
            {"data":[{
                "id":42,
                "name":"Turret Mod",
                "name_id":"turret-mod",
                "description_plaintext":" {{descriptionPrefix}}\uD83D\uDE80 More details. ",
                "submitted_by":{"username":" {{authorPrefix}}\uD83D\uDE80too-long "}
            }]}
            """);
        using var client = CreateClient(handler);

        var page = await client.BrowseAsync("", ModIoCatalogSort.MostDownloaded, cancellationToken: TestContext.Current.CancellationToken);

        var mod = Assert.Single(page.Mods);
        Assert.Equal(descriptionPrefix + "🚀 More details.", mod.Description);
        Assert.Equal(authorPrefix, mod.Author);
    }

    private sealed class LobbyDirectory : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("molly-lobby-tests-");
        public string Path => _root.FullName;
        public void Dispose() => _root.Delete(recursive: true);
    }

    private static ModIoClient CreateClient(CatalogHandler handler) =>
        new(new ModIoCredential(ModIoCredentialKind.OAuthToken, "fixture-value"), null, handler);

    private sealed class CatalogHandler(Func<Dictionary<string, string>, string> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = Assert.IsType<Uri>(request.RequestUri, exactMatch: false);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("api.mod.io", uri.Host);
            Assert.Equal("/v1/games/2475/mods", uri.AbsolutePath);
            Assert.Equal("windows", Assert.Single(request.Headers.GetValues("X-Modio-Platform")));
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("fixture-value", request.Headers.Authorization?.Parameter);

            var query = uri.Query[1..].Split('&')
                .Select(argument => argument.Split('=', 2))
                .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(query), Encoding.UTF8, "application/json"),
            });
        }
    }

    [Fact]
    public async Task DefaultAndWhitespaceOnlyQueriesReuseTheSamePage()
    {
        var requests = 0;
        using var handler = new CatalogHandler(query =>
        {
            requests++;
            Assert.DoesNotContain("_q", query.Keys);
            Assert.Equal("-downloads_total", query["_sort"]);
            return """{"data":[]}""";
        });
        using var client = CreateClient(handler);
        var token = TestContext.Current.CancellationToken;
        var query = ModIoCatalogQuery.Search("    ");
        Assert.Equal(ModIoCatalogQuery.Search(string.Empty), query);
        var page = await query.FetchAsync(client, cancellationToken: token);
        Assert.Same(page, await default(ModIoCatalogQuery).FetchAsync(client, cancellationToken: token));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task InvalidCatalogArgumentsFailBeforeAnyNetworkRequest()
    {
        using var handler = new CatalogHandler(_ => throw new InvalidOperationException("Unexpected HTTP request."));
        using var client = CreateClient(handler);
        var token = TestContext.Current.CancellationToken;
        Assert.Throws<ArgumentNullException>(() => ModIoCatalogQuery.Search(null!));
        var query = ModIoCatalogQuery.Search("framework");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => query.FetchAsync(client, -1, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => query.SortBy((ModIoCatalogSort)99)
            .FetchAsync(client, cancellationToken: token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => query.InCategory((ModIoApprovalCategory)99)
            .FetchAsync(client, cancellationToken: token));
    }

    [Theory]
    [InlineData(int.MaxValue - 50, int.MaxValue)]
    [InlineData(int.MaxValue - 49, null)]
    [InlineData(int.MaxValue, null)]
    public async Task CatalogOffsetNeverWrapsPastIntMaxValue(int offset, int? expected)
    {
        var rows = string.Join(',', Enumerable.Repeat("""{"id":42,"name":"Fixture","name_id":"fixture"}""", 50));
        using var handler = new CatalogHandler(_ => $$"""{"data":[{{rows}}]}""");
        using var client = CreateClient(handler);
        var page = await ModIoCatalogQuery.Search("fixture").FetchAsync(client, offset, TestContext.Current.CancellationToken);
        Assert.Equal(expected, page.NextOffset);
    }
}
