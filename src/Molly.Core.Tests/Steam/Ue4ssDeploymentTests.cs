using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Molly.Core.Steam;
using Molly.Core.Updates;

namespace Molly.Core.Tests.Steam;

public sealed class Ue4ssDeploymentTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("molly-ue4ss-");
    private readonly SteamInstallation _game;
    private readonly List<HttpClient> _clients = [];
    private readonly List<Uri> _downloads = [];
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public Ue4ssDeploymentTests()
    {
        _game = new SteamInstallation(Path.Combine(_root.FullName, "FSD", "Content", "Paks", SteamInstallation.GamePakName), null, null);
        Directory.CreateDirectory(_game.GameBinariesDirectory);
        File.WriteAllText(_game.GameExecutablePath, "stock");
    }

    [Fact]
    public void BuildSelectsPinnedStableAsset()
    {
#if DEBUG
        const string file = "zDEV-UE4SS_v4.0.0.zip";
#else
        const string file = "UE4SS_v4.0.0.zip";
#endif
        Assert.Equal($"https://github.com/UE4SS-RE/RE-UE4SS/releases/download/v4.0.0/{file}", Ue4ssPackage.Current.DownloadUri.AbsoluteUri);
        Assert.Equal(64, Ue4ssPackage.Current.Sha256.Length);
    }

    [Fact]
    public async Task SwitchesBetweenDeveloperAndReleaseAndReusesBothVerifiedDownloads()
    {
        var debug = Installer(developer: true);
        var release = Installer();
        await Apply(debug);
        Assert.True(File.Exists(GameFile(Ue4ssPackage.Symbols)));
        Assert.Equal("Molly : 1\r\n", File.ReadAllText(GameFile("ue4ss/Mods/mods.txt")));
        Assert.Contains("luaopen_molly", File.ReadAllText(GameFile(Ue4ssPackage.Script)));
        Assert.DoesNotContain("Enabled = 1", File.ReadAllText(GameFile("ue4ss/UE4SS-settings.ini")));
        Assert.False(File.Exists(GameFile("ue4ss/Mods/Example/Scripts/main.lua")));
        Assert.False(File.Exists(GameFile("x3daudio1_7.dll")));
        await Apply(release);
        Assert.False(File.Exists(GameFile(Ue4ssPackage.Symbols)));
        await Apply(release);
        await Apply(debug);
        Assert.True(File.Exists(GameFile(Ue4ssPackage.Symbols)));
        await Apply(debug, false);
        Assert.Equal([_game.GameExecutablePath], Directory.GetFileSystemEntries(_game.GameBinariesDirectory));
        await Apply(release);
        Assert.Equal([Ue4ssPackage.Developer.DownloadUri, Ue4ssPackage.Official.DownloadUri], _downloads);
    }

    [Fact]
    public async Task MissingRuntimeIsRepairedAndACorruptCacheIsRefetched()
    {
        var installer = Installer();
        await Apply(installer);
        var path = GameFile("ue4ss/UE4SS.dll");
        File.Delete(path);
        await Apply(installer);
        Assert.True(File.Exists(path));
        Assert.Single(_downloads);
        File.Delete(path);
        File.WriteAllText(Assert.Single(Directory.GetFiles(Path.Combine(_root.FullName, "Libraries"), "*.zip")), "damaged");
        await Apply(installer);
        Assert.Equal(2, _downloads.Count);
        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData("dwmapi.dll")]
    [InlineData("UE4SS.dll")]
    [InlineData("ue4ss/UE4SS.dll")]
    [InlineData("ue4ss/Mods/AnotherMod/enabled.txt")]
    public async Task ForeignFilesBlockInstallationAndSurviveDisable(string file)
    {
        var installer = Installer();
        var path = GameFile(file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "someone else");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(installer));
        await Apply(installer, false);
        Assert.Equal("someone else", File.ReadAllText(path));
        Assert.Empty(_downloads);
    }

    [Fact]
    public async Task ChangedFilesAreNeverOverwrittenOrDeleted()
    {
        var installer = Installer();
        await Apply(installer);
        var script = GameFile(Ue4ssPackage.Script);
        File.WriteAllText(script, "edited");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(installer));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(installer, false));
        Assert.Equal("edited", File.ReadAllText(script));
    }

    [Fact]
    public async Task UnrelatedFilesSurviveRuntimeRemoval()
    {
        var installer = Installer();
        await Apply(installer);
        var log = GameFile("ue4ss/UE4SS.log");
        File.WriteAllText(log, "log");
        await Apply(installer, false);
        Assert.Equal("log", File.ReadAllText(log));
        Assert.False(File.Exists(GameFile("dwmapi.dll")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidDownloadOrMissingEntryCannotApplyTheProfile(bool corrupt)
    {
        var installer = Installer(corrupt: corrupt, incomplete: !corrupt);
        var applied = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => installer.DeployAsync(_game, true, () =>
        {
            applied = true;
            return Task.CompletedTask;
        }, Token));
        Assert.False(applied);
        Assert.Equal([_game.GameExecutablePath], Directory.GetFileSystemEntries(_game.GameBinariesDirectory));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailureInTheProfileStepRestoresThePreviousState(bool installing)
    {
        var installer = Installer();
        if (!installing) await Apply(installer);
        await Assert.ThrowsAsync<IOException>(() => installer.DeployAsync(_game, installing,
            () => throw new IOException("fixture"), Token));
        Assert.Equal(!installing, File.Exists(GameFile("dwmapi.dll")));
        Assert.Equal(!installing, File.Exists(GameFile(Ue4ssPackage.Script)));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.bak", SearchOption.AllDirectories));
        await Apply(installer, installing);
    }

    [Fact]
    public async Task InterruptedInstallRecoversBeforeTheNextApply()
    {
        var installer = Installer();
        await Apply(installer);
        var journal = Assert.Single(Directory.GetFiles(Path.Combine(_root.FullName, "deployment"), "*.json"));
        var state = JsonSerializer.Deserialize(File.ReadAllBytes(journal), Ue4ssJsonContext.Default.Ue4ssState)!;
        var id = Guid.NewGuid().ToString("N");
        File.Move(GameFile("dwmapi.dll"), GameFile($"dwmapi.dll.{id}.bak"));
        File.WriteAllBytes(journal, JsonSerializer.SerializeToUtf8Bytes(state with { Transaction = id, Pending = [] },
            Ue4ssJsonContext.Default.Ue4ssState));
        await Apply(installer);
        Assert.True(File.Exists(GameFile("dwmapi.dll")));
        Assert.False(File.Exists(GameFile($"dwmapi.dll.{id}.bak")));
        Assert.Single(_downloads);
    }

    [Fact]
    public async Task GameStartingDuringDownloadPreventsAnyDeployment()
    {
        var installer = Installer(check: () =>
        {
            if (_downloads.Count > 0) throw new InvalidOperationException("running");
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(installer));
        Assert.Equal([_game.GameExecutablePath], Directory.GetFileSystemEntries(_game.GameBinariesDirectory));
    }

    private string GameFile(string name) => Path.Combine(_game.GameBinariesDirectory, name);
    private Task Apply(Ue4ssDeployment installer, bool required = true) =>
        installer.DeployAsync(_game, required, () => Task.CompletedTask, Token);

    private Ue4ssDeployment Installer(bool developer = false, bool corrupt = false, bool incomplete = false, Action? check = null)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in Ue4ssPackage.AllFiles.Append("ue4ss/Mods/Example/Scripts/main.lua"))
            {
                if (name == Ue4ssPackage.Script || name == Ue4ssPackage.Symbols && !developer || name == "dwmapi.dll" && incomplete)
                    continue;
                using var output = zip.CreateEntry(name).Open();
                output.Write(Encoding.UTF8.GetBytes(name == "ue4ss/UE4SS-settings.ini"
                    ? "ConsoleEnabled = 1\nGuiConsoleEnabled = 1\nGuiConsoleVisible = 1\n" : name));
            }
        }
        var body = buffer.ToArray();
        var asset = (developer ? Ue4ssPackage.Developer : Ue4ssPackage.Official) with
        {
            Size = body.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(body))
        };
        if (corrupt) body[^1] ^= 1;
        var http = new HttpClient(new Handler(body, _downloads));
        _clients.Add(http);
        return new(_root.FullName, new Ue4ssPackage(_root.FullName, http, asset), check ?? (() => { }));
    }

    private sealed class Handler(byte[] bytes, List<Uri> downloads) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Null(request.Headers.Authorization);
            downloads.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }

    public void Dispose()
    {
        foreach (var client in _clients) client.Dispose();
        _root.Delete(recursive: true);
    }
}
