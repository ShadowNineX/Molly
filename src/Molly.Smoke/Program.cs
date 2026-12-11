using System.IO.Compression;
using System.Text;
using Molly.Core.Integration;
using Molly.Core.ModIo;
using Molly.Core.Profiles;
using Molly.Core.Steam;
using UAssetAPI;

const string markerPath = "FSD/Content/MollySmoke.bin";
const string registryPath = "FSD/AssetRegistry.bin";
if (args is ["--inspect-steam-lobby", ..])
{
    return await Molly.Smoke.SteamLobbyProbe.RunAsync(args[1..]);
}

if (args.Length is < 1 or > 2 || (args.Length == 2 && args[1] != "--blueprints"))
{
    Console.Error.WriteLine("Usage: Molly.Smoke <path to FSD-WindowsNoEditor.pak> [--blueprints]");
    Console.Error.WriteLine("       Molly.Smoke --inspect-steam-lobby [lobby-id]");
    return 2;
}

var stockPath = args[0];
var work = Path.Combine(Path.GetTempPath(), $"molly-engine-smoke-{Guid.NewGuid():N}");
Directory.CreateDirectory(work);
using var stock = ModArchive.Open(stockPath);
Molly.Smoke.SteamTooltipAssetProbe.Verify(stock);
Console.WriteLine("PASS: stock Steam tooltip mod input, viewer grouping, mod.io lookup, and row limit.");
const string controller = "FSD/Content/Game/BP_PlayerControllerBase";
var originalBytes = stock.Read(registryPath);
var first = Path.Combine(work, "first.pak");
var second = Path.Combine(work, "second.pak");
var zip = Path.Combine(work, "second.zip");
WriteFixture(first, "higher priority");
WriteFixture(second, "lower priority");
using (var zipper = ZipFile.Open(zip, ZipArchiveMode.Create))
{
    zipper.CreateEntryFromFile(second, "safe/second.pak");
}

var firstMod = new ProfileMod(Guid.NewGuid(), "First", first, ModIoId: 42, ModIoFileId: 81, Version: "2.1",
    ApprovalCategory: ModIoApprovalCategory.Approved);
var secondMod = new ProfileMod(Guid.NewGuid(), "Second", zip, ModIoId: 55, ModIoFileId: 84,
    ApprovalCategory: ModIoApprovalCategory.Verified);
var disabledMod = new ProfileMod(Guid.NewGuid(), "Disabled", Path.Combine(work, "deleted.pak"),
    Enabled: false, ModIoId: 73, Version: "3.0");
var profile = new ModProfile("Engine smoke", stockPath, [firstMod, secondMod, disabledMod]);
var output = Path.Combine(work, "staged.pak");
var result = new DrgPackageBuilder().Build(stockPath, profile, output);
using (var outputArchive = ModArchive.Open(output))
{
    Require(Encoding.UTF8.GetString(outputArchive.Read(markerPath)) == "higher priority", "PAK/ZIP resolution or priority failed.");
    Require(outputArchive.Read(registryPath).SequenceEqual(originalBytes), "Stock registry bytes changed on the no-append path.");
    Require(outputArchive.Read(controller + ".uasset").SequenceEqual(stock.Read(controller + ".uasset")), "Stock replacement header did not survive the PAK merge.");
    Require(outputArchive.Read(controller + ".uexp").SequenceEqual(stock.Read(controller + ".uexp")), "Stock replacement exports did not survive the PAK merge.");
    Molly.Smoke.BlueprintProbe.VerifyServerNameEditor(stock, outputArchive);
}
Require(result.ModCount == 2 && result.Warnings.Count > 0 && !result.VerifiedOnly, "Build diagnostics were incomplete.");

var verifiedPath = Path.Combine(work, "verified.pak");
var verifiedProfile = profile with
{
    Mods = [firstMod with { ApprovalCategory = ModIoApprovalCategory.Verified }, disabledMod]
};
var verified = new DrgPackageBuilder().Build(stockPath, verifiedProfile, verifiedPath);
Require(verified.VerifiedOnly, "An enabled Verified mod with a disabled entry still required a tag.");
using (var verifiedPak = ModArchive.Open(verifiedPath))
{
    Require(!verifiedPak.Contains(DrgLobbyNamePatch.HeaderPath) && !verifiedPak.Contains(DrgLobbyNamePatch.ExportsPath),
        "A Verified-only PAK patched DRG’s server-name editor.");
}

var installRoot = Path.Combine(work, "SimulatedSteamInstall", "FSD");
var game = Path.Combine(installRoot, "Content", "Paks");
Directory.CreateDirectory(game);
var pretendStock = Path.Combine(game, SteamInstallation.GamePakName);
File.WriteAllText(pretendStock, "protected stock sentinel");
var install = new SteamInstallation(pretendStock, null, null);
var deploy = new ModDeployment(Path.Combine(work, "Ownership"));
const string mixedPayload = """[{"name":"42","version":"2.1","category":3},{"name":"55","version":"","category":3}]""";
const string verifiedPayload = """[{"name":"42","version":"2.1","category":3}]""";
Require(SteamModListReporter.ReadAppliedReport(install, deploy) is null, "The reporter found a mod list before applying the profile.");
await deploy.ApplyAsync(install, output, result.VerifiedOnly);
Require(deploy.IsApplied(install), "A verified Molly archive did not deploy.");
Require(SteamModListReporter.ReadAppliedReport(install, deploy) == new AppliedSteamModReport(mixedPayload, true),
    "The reporter did not read exactly the enabled mod.io entries from Molly's applied PAK.");
var otherDeployment = new ModDeployment(Path.Combine(work, "OtherOwnership"));
Require(SteamModListReporter.ReadAppliedReport(install, otherDeployment) is null,
    "The reporter read a mod list from a PAK it did not own.");
var settings = Path.Combine(installRoot, "Saved", "Config", "WindowsNoEditor", "GameUserSettings.ini");
Require(File.ReadAllText(settings).Contains("LocalGameServerName=[MODDED]", StringComparison.Ordinal),
    "The deployed profile was missing its Game Server Name tag.");
Require(deploy.PrepareLaunch(install), "The launch did not detect the deployed archive.");
await deploy.ApplyAsync(install, verifiedPath, verified.VerifiedOnly);
Require(deploy.PrepareLaunch(install), "The launch did not detect the Verified-only profile.");
Require(!File.Exists(settings), "The Verified-only profile kept the previous lobby tag.");
Require(SteamModListReporter.ReadAppliedReport(install, deploy) == new AppliedSteamModReport(verifiedPayload, false),
    "The reporter required a tagged lobby for a Verified-only profile.");
await deploy.DisableAsync(install);
Require(!File.Exists(Path.Combine(game, DrgPackageBuilder.OutputFileName)), "The owned PAK was not removed.");
Require(SteamModListReporter.ReadAppliedReport(install, deploy) is null, "The reporter found a mod list after disabling the profile.");
Require(!File.Exists(settings), "Molly did not restore the game's previous Game Server Name settings.");
Require(File.ReadAllText(pretendStock) == "protected stock sentinel", "The protected stock file changed.");
Console.WriteLine($"PASS: stock index, PAK and ZIP, file precedence, split replacement, CUE4Parse verification, and apply/disable in {work}.");
Console.WriteLine("PASS: Steam reports enabled mod.io entries for both tagged and Verified-only profiles.");
if (args.Length == 2)
{
    var blueprintPak = Molly.Smoke.BlueprintProbe.BuildAndVerify(stock, stockPath, work);
    Console.WriteLine($"PASS: the packaged controller and both Blueprint registry records in {blueprintPak}.");
}

return 0;

void WriteFixture(string path, string marker)
{
    using var stream = File.Create(path);
    using var builder = new PakBuilder();
    using var writer = builder.Writer(stream, PakVersion.V11);
    writer.WriteFile(markerPath, Encoding.UTF8.GetBytes(marker));
    writer.WriteFile(controller + ".uasset", stock.Read(controller + ".uasset"));
    writer.WriteFile(controller + ".uexp", stock.Read(controller + ".uexp"));
    writer.WriteIndex();
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
