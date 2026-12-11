using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class SteamLobbyPublicationTests
{
    private const ulong Player = 12;
    private const ulong Lobby = 21;
    private const string Payload = """[{"name":"42","version":"2.1","category":3}]""";
    private const string NameKey = "DRG_SERVERNAME_s";
    private const string ModsKey = "Mods_s";

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData(" [ ] ")]
    public void PublishesOnceWhenTheOwnersTaggedLobbyHasNoMods(string existing)
    {
        var steam = new LobbyFixture { ModList = existing };
        var publication = new SteamLobbyPublication(steam, Player);

        Assert.Equal(LobbyReportState.Waiting, publication.Publish(Payload));
        Assert.Equal([Lobby], steam.Requests);
        Assert.Empty(steam.Writes);

        Assert.Equal(LobbyReportState.Published, publication.Publish(Payload));
        Assert.Equal(LobbyReportState.Published, publication.Publish(Payload));

        Assert.Equal((Lobby, ModsKey, Payload), Assert.Single(steam.Writes));
        Assert.Equal(Payload, steam.ModList);
    }

    [Theory]
    [InlineData(0, "[MODDED] Solo rig")]
    [InlineData(45, "[MODDED] Solo rig")]
    [InlineData(Player, "Solo rig")]
    public void WaitsForLocalOwnershipAndAModdedServerName(ulong owner, string name)
    {
        var steam = new LobbyFixture { Owner = owner, Name = name };
        var publication = new SteamLobbyPublication(steam, Player);

        Assert.Equal(LobbyReportState.Waiting, publication.Publish(Payload));
        Assert.Equal(LobbyReportState.Waiting, publication.Publish(Payload));

        Assert.Equal([Lobby], steam.Requests);
        Assert.Empty(steam.Writes);
        Assert.DoesNotContain(ModsKey, steam.Reads);
    }

    [Theory]
    [InlineData(Player, true)]
    [InlineData(45, false)]
    public void VerifiedModsCanBeReportedInAnUntaggedLobbyOnlyByItsOwner(ulong owner, bool shouldPublish)
    {
        var steam = new LobbyFixture { Owner = owner, Name = "Solo rig" };
        var publication = new SteamLobbyPublication(steam, Player);

        Assert.Equal(LobbyReportState.Waiting, publication.Publish(Payload, requireModdedTag: false));
        var result = publication.Publish(Payload, requireModdedTag: false);

        if (shouldPublish)
        {
            Assert.Equal(LobbyReportState.Published, result);
            Assert.Equal((Lobby, ModsKey, Payload), Assert.Single(steam.Writes));
        }
        else
        {
            Assert.Equal(LobbyReportState.Waiting, result);
            Assert.Empty(steam.Writes);
        }
    }

    [Theory]
    [InlineData("""[{"name":"11","version":"a","category":1}]""")]
    [InlineData("metadata Molly does not recognize")]
    public void PreservesExistingModMetadata(string existing)
    {
        var steam = new LobbyFixture { ModList = existing };
        var publication = new SteamLobbyPublication(steam, Player);

        Assert.Equal(LobbyReportState.Waiting, publication.Publish(Payload));
        Assert.Equal(LobbyReportState.Waiting, publication.Publish(Payload));

        Assert.Equal([NameKey, ModsKey], steam.Reads);
        Assert.Empty(steam.Writes);
        Assert.Equal(existing, steam.ModList);
    }

    [Fact]
    public void RequestsFreshMetadataAfterLeavingDrgOrChangingLobbies()
    {
        var steam = new LobbyFixture();
        var publication = new SteamLobbyPublication(steam, Player);
        publication.Publish(Payload);
        Assert.Equal(LobbyReportState.Published, publication.Publish(Payload));

        steam.GameId = 123;
        Assert.Equal(LobbyReportState.Waiting, publication.Publish(Payload));
        steam.GameId = SteamInstallation.AppIdNumber | (1UL << 24);
        Assert.Equal(LobbyReportState.Waiting, publication.Publish(Payload));
        steam.LobbyId = 34;
        steam.ModList = "";
        Assert.Equal(LobbyReportState.Waiting, publication.Publish(Payload));
        Assert.Equal([Lobby, Lobby, 34UL], steam.Requests);
        Assert.Equal((Lobby, ModsKey, Payload), Assert.Single(steam.Writes));

        Assert.Equal(LobbyReportState.Published, publication.Publish(Payload));

        Assert.Equal([(Lobby, ModsKey, Payload), (34UL, ModsKey, Payload)], steam.Writes);
    }

    [Fact]
    public void RetriesAFailedReadRequestAndFailedWriteOnLaterPolls()
    {
        var steam = new LobbyFixture { CanRequest = false, CanWrite = false };
        var publication = new SteamLobbyPublication(steam, Player);

        Assert.Equal(LobbyReportState.Waiting, publication.Publish(Payload));
        steam.CanRequest = true;
        Assert.Equal(LobbyReportState.Waiting, publication.Publish(Payload));
        Assert.Equal([Lobby, Lobby], steam.Requests);
        Assert.Empty(steam.Writes);
        Assert.Equal(LobbyReportState.Waiting, publication.Publish(Payload));
        Assert.Empty(steam.ModList);
        steam.CanWrite = true;

        Assert.Equal(LobbyReportState.Published, publication.Publish(Payload));

        Assert.Equal([(Lobby, ModsKey, Payload), (Lobby, ModsKey, Payload)], steam.Writes);
        Assert.Equal(Payload, steam.ModList);
    }

    private sealed class LobbyFixture : ISteamLobbyData
    {
        public ulong GameId { get; set; } = SteamInstallation.AppIdNumber | (1UL << 24);
        public ulong LobbyId { get; set; } = Lobby;
        public ulong Owner { get; init; } = Player;
        public string Name { get; init; } = "[MODDED] Solo rig";
        public string ModList { get; set; } = "";
        public bool CanRequest { get; set; } = true;
        public bool CanWrite { get; set; } = true;
        public List<ulong> Requests { get; } = [];
        public List<string> Reads { get; } = [];
        public List<(ulong Lobby, string Key, string Data)> Writes { get; } = [];

        public (ulong GameId, ulong Lobby) GetLocalGame() => (GameId, LobbyId);

        public bool RequestLobbyData(ulong lobby)
        {
            Requests.Add(lobby);
            return CanRequest;
        }

        public ulong GetLobbyOwner(ulong lobby)
        {
            Assert.Equal(LobbyId, lobby);
            return Owner;
        }

        public string GetLobbyData(ulong lobby, string key)
        {
            Assert.Equal(LobbyId, lobby);
            Reads.Add(key);
            return key switch
            {
                NameKey => Name,
                ModsKey => ModList,
                _ => throw new InvalidOperationException($"Unexpected lobby key {key}.")
            };
        }

        public bool SetLobbyData(ulong lobby, string key, string value)
        {
            Writes.Add((lobby, key, value));
            if (CanWrite) ModList = value;
            return CanWrite;
        }
    }
}
