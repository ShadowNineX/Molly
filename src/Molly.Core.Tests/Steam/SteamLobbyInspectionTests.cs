using System.Text.Json;
using Molly.Core.Integration;
using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class SteamLobbyInspectionTests
{
    [Theory]
    [InlineData("[MODDED] Molly private smoke")]
    [InlineData("")]
    public void ReadsPublishedMetadataAsANonMemberWithoutWritingToTheLobby(string serverName)
    {
        var payload = SteamModListReporter.BuildPayload([new BundleMod("Brighter Objects", "2.0", 1179441)])!;
        var steam = new LobbyFixture(serverName, payload);

        var snapshot = SteamLobbyInspection.Read(steam, 42);

        Assert.Equal(new SteamLobbySnapshot(42, serverName, payload), snapshot);
        Assert.Equal(new SteamTooltipMod(1179441, "2.0", 3),
            Assert.Single(SteamLobbyInspection.ReadTooltipPreview(snapshot!.Mods).Mods));
    }

    [Fact]
    public void WaitsUntilSteamProvidesDrgMetadata()
    {
        Assert.Null(SteamLobbyInspection.Read(new LobbyFixture("", ""), 42));
    }

    [Fact]
    public void KeepsVisibleModIoEntriesInSteamOrder()
    {
        const string payload = """
            [
              {"name":"100","version":"2.1","category":1},
              {"name":"Hidden","version":"","category":0},
              {"name":"101","version":"","category":3},
              {"name":"local-path","version":"1","category":3}
            ]
            """;

        Assert.Equal([new SteamTooltipMod(100, "2.1", 1), new SteamTooltipMod(101, "", 3)],
            SteamLobbyInspection.ReadTooltipPreview(payload).Mods);
    }

    [Fact]
    public void UsesFiveRowsAndAnOverflowCountForOneTooltipGroup()
    {
        var records = Enumerable.Range(1, 7).Select(id => new BundleMod($"Fixture {id}", null, id));
        var payload = SteamModListReporter.BuildPayload(records)!;

        var preview = SteamLobbyInspection.ReadTooltipPreview(payload);

        Assert.Equal([1L, 2L, 3L, 4L, 5L], preview.Mods.Select(mod => mod.ModIoId));
        Assert.Equal(2, preview.AdditionalCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    public void EmptySteamModListHasNoTooltipEntries(string payload)
    {
        var preview = SteamLobbyInspection.ReadTooltipPreview(payload);
        Assert.Empty(preview.Mods);
        Assert.Equal(0, preview.AdditionalCount);
    }

    [Fact]
    public void InvalidSteamModListIsReportedAsInvalid()
    {
        Assert.Throws<JsonException>(() => SteamLobbyInspection.ReadTooltipPreview("""{"name":"4"}"""));
    }

    private sealed class LobbyFixture(string serverName, string mods) : ISteamLobbyData
    {
        public (ulong GameId, ulong Lobby) GetLocalGame() => default;
        public ulong GetLobbyOwner(ulong lobby) =>
            throw new InvalidOperationException("Steam only provides owner information to lobby members.");

        public string GetLobbyData(ulong lobby, string key)
        {
            Assert.Equal(42UL, lobby);
            return key switch
            {
                "DRG_SERVERNAME_s" => serverName,
                "Mods_s" => mods,
                _ => throw new InvalidOperationException($"Unexpected Steam key {key}.")
            };
        }

        public bool RequestLobbyData(ulong lobby) => throw new InvalidOperationException("The read snapshot only uses cached metadata.");
        public bool SetLobbyData(ulong lobby, string key, string value) =>
            throw new InvalidOperationException("The inspector must never mutate a lobby.");
    }
}
