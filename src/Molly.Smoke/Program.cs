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
    await Console.Error.WriteLineAsync("Usage: Molly.Smoke <path to FSD-WindowsNoEditor.pak> [--blueprints]");
    await Console.Error.WriteLineAsync("       Molly.Smoke --inspect-steam-lobby [lobby-id]");
    return 2;
}

var stockPath = args[0];
var work = Path.Combine(Path.GetTempPath(), $"molly-engine-smoke-{Guid.NewGuid():N}");
Directory.CreateDirectory(work);
using var stock = ModArchive.Open(stockPath);
Molly.Smoke.SteamTooltipAssetProbe.Verify(stock);
Console.WriteLine("PASS: stock Steam tooltip mod input, viewer grouping, mod.io lookup, and row limit.");
const string controller = "FSD/Content/Game/BP_PlayerControllerBase";
const string controllerHeader = controller + CookedPackage.AssetExtension;
const string controllerExports = controller + CookedPackage.ExportsExtension;
var originalBytes = stock.Read(registryPath);
var first = Path.Combine(work, "first.pak");
var second = Path.Combine(work, "second.pak");
var zip = Path.Combine(work, "second.zip");
WriteFixture(first, "higher priority");
WriteFixture(second, "lower priority");
await using (var zipper = await ZipFile.OpenAsync(zip, ZipArchiveMode.Create))
{
    await zipper.CreateEntryFromFileAsync(second, "safe/second.pak");
}

var firstMod = new ProfileMod(Guid.NewGuid(), "First", first, ModIoId: 42, ModIoFileId: 81, Version: "2.1",
    ApprovalCategory: ModIoApprovalCategory.Approved);
var secondMod = new ProfileMod(Guid.NewGuid(), "Second", zip, ModIoId: 55, ModIoFileId: 84,
    ApprovalCategory: ModIoApprovalCategory.Verified);
var disabledMod = new ProfileMod(Guid.NewGuid(), "Disabled", Path.Combine(work, "deleted.pak"),
    Enabled: false, ModIoId: 73, Version: "3.0");
var profile = new ModProfile("Engine smoke", stockPath, [firstMod, secondMod, disabledMod]);
var output = Path.Combine(work, "staged.pak");
var builder = new DrgPackageBuilder { ShowLobbyModList = true };
var result = builder.Build(stockPath, profile, output);
using (var outputArchive = ModArchive.Open(output))
{
    Require(Encoding.UTF8.GetString(outputArchive.Read(markerPath)) == "higher priority", "PAK/ZIP resolution or priority failed.");
    Require(outputArchive.Read(registryPath).SequenceEqual(originalBytes), "Stock registry bytes changed on the no-append path.");
    Require(outputArchive.Read(controllerHeader).SequenceEqual(stock.Read(controllerHeader)), "Stock replacement header did not survive the PAK merge.");
    Require(outputArchive.Read(controllerExports).SequenceEqual(stock.Read(controllerExports)), "Stock replacement exports did not survive the PAK merge.");
    Molly.Smoke.BlueprintProbe.VerifyServerNameEditor(stock, outputArchive);
    Molly.Smoke.SteamTooltipAssetProbe.VerifyFallback(outputArchive);
    Require(!DrgLobbyStartupPatch.IsInstalled(stock), "The stock game instance unexpectedly started the lobby helper.");
    Require(DrgLobbyStartupPatch.IsInstalled(outputArchive), "Invalid Steam lobby startup event.");
}
Require(result.ModCount == 2 && result.Warnings.Count > 0 && !result.VerifiedOnly, "Build diagnostics were incomplete.");

var verifiedPath = Path.Combine(work, "verified.pak");
var verifiedProfile = profile with
{
    Mods = [firstMod with { ApprovalCategory = ModIoApprovalCategory.Verified }, disabledMod]
};
var verified = builder.Build(stockPath, verifiedProfile, verifiedPath);
Require(verified.VerifiedOnly, "An enabled Verified mod with a disabled entry still required a tag.");
using (var verifiedPak = ModArchive.Open(verifiedPath))
{
    Molly.Smoke.SteamTooltipAssetProbe.VerifyFallback(verifiedPak);
    Require(!verifiedPak.Contains(DrgLobbyNamePatch.HeaderPath) && !verifiedPak.Contains(DrgLobbyNamePatch.ExportsPath),
        "A Verified-only PAK patched DRG’s server-name editor.");
    Require(!verifiedPak.Contains(DrgLobbyStartupPatch.HeaderPath) && !verifiedPak.Contains(DrgLobbyStartupPatch.ExportsPath),
        "A Verified-only PAK started the Steam lobby helper.");
}

var noHelperPath = Path.Combine(work, "without-helper.pak");
var lookupPath = Path.Combine(work, "lookup-only.pak");
new DrgPackageBuilder { LookupLobbyMods = true }.Build(stockPath, verifiedProfile, lookupPath);
using (var lookupOnly = ModArchive.Open(lookupPath))
{
    Molly.Smoke.SteamTooltipAssetProbe.VerifyFallback(lookupOnly, live: true);
    Require(DrgLobbyStartupPatch.IsInstalled(lookupOnly), "Missing tooltip helper.");
}
new DrgPackageBuilder().Build(stockPath, profile, noHelperPath);
using (var withoutHelper = ModArchive.Open(noHelperPath))
{
    Molly.Smoke.BlueprintProbe.VerifyServerNameEditor(stock, withoutHelper);
    Molly.Smoke.SteamTooltipAssetProbe.VerifyFallback(withoutHelper);
    Require(!withoutHelper.Contains(DrgLobbyStartupPatch.HeaderPath) && !withoutHelper.Contains(DrgLobbyStartupPatch.ExportsPath),
        "A disabled lobby setting still started a helper.");
}
Console.WriteLine("PASS: game startup requests only the fixed local lobby link, gated by settings and approval.");

var installRoot = Path.Combine(work, "SimulatedSteamInstall", "FSD");
var game = Path.Combine(installRoot, "Content", "Paks");
Directory.CreateDirectory(game);
var pretendStock = Path.Combine(game, SteamInstallation.GamePakName);
await File.WriteAllTextAsync(pretendStock, "protected stock sentinel");
var install = new SteamInstallation(pretendStock, null, null);
var deploy = new ModDeployment(Path.Combine(work, "Ownership"));
var settings = Path.Combine(installRoot, "Saved", "Config", "WindowsNoEditor", "GameUserSettings.ini");
const string mixedPayload = """[{"name":"42","version":"2.1","category":3},{"name":"55","version":"","category":3}]""";
Require(SteamModListReporter.ReadAppliedPayload(install, deploy) is null, "The reporter found a mod list before applying the profile.");
await deploy.ApplyAsync(install, noHelperPath, verifiedOnly: false);
Require((await File.ReadAllTextAsync(settings)).Contains("LocalGameServerName=[MODDED]", StringComparison.Ordinal),
    "Applying without the helper did not set the Game Server Name tag.");
Require(deploy.IsApplied(install) && SteamModListReporter.ReadAppliedPayload(install, deploy) is null,
    "An owned, tagged PAK without the game startup trigger was allowed to report a mod list.");
await deploy.ApplyAsync(install, output, result.VerifiedOnly);
Require(deploy.IsApplied(install), "A verified Molly archive did not deploy.");
Require(SteamModListReporter.ReadAppliedPayload(install, deploy) == mixedPayload,
    "The reporter did not read exactly the enabled mod.io entries from Molly's applied PAK.");
var otherDeployment = new ModDeployment(Path.Combine(work, "OtherOwnership"));
Require(SteamModListReporter.ReadAppliedPayload(install, otherDeployment) is null,
    "The reporter read a mod list from a PAK it did not own.");
Require((await File.ReadAllTextAsync(settings)).Contains("LocalGameServerName=[MODDED]", StringComparison.Ordinal),
    "The deployed profile was missing its Game Server Name tag.");
await deploy.ApplyAsync(install, verifiedPath, verified.VerifiedOnly);
Require(deploy.IsApplied(install), "The Verified-only profile did not deploy.");
Require(!File.Exists(settings), "The Verified-only profile kept the previous lobby tag.");
Require(SteamModListReporter.ReadAppliedPayload(install, deploy) is null,
    "The reporter produced a mod list for a Verified-only profile.");
await deploy.DisableAsync(install);
Require(!File.Exists(Path.Combine(game, DrgPackageBuilder.OutputFileName)), "The owned PAK was not removed.");
Require(SteamModListReporter.ReadAppliedPayload(install, deploy) is null, "The reporter found a mod list after disabling the profile.");
Require(!File.Exists(settings), "Molly did not restore the game's previous Game Server Name settings.");
Require(await File.ReadAllTextAsync(pretendStock) == "protected stock sentinel", "The protected stock file changed.");
Console.WriteLine($"PASS: stock index, PAK and ZIP, file precedence, split replacement, CUE4Parse verification, and apply/disable in {work}.");
Console.WriteLine("PASS: an Approved mod produces a Steam mod list, and a Verified-only profile omits the tag and mod list.");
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
    writer.WriteFile(controllerHeader, stock.Read(controllerHeader));
    writer.WriteFile(controllerExports, stock.Read(controllerExports));
    writer.WriteIndex();
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
