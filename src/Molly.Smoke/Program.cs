using System.IO.Compression;
using System.Text;
using Molly.Core.Integration;
using Molly.Core.Profiles;
using Molly.Core.Steam;
using UAssetAPI;

const string markerPath = "FSD/Content/MollySmoke.bin";
const string registryPath = "FSD/AssetRegistry.bin";
if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: Molly.Smoke <path to FSD-WindowsNoEditor.pak>");
    return 2;
}

var stockPath = args[0];
var work = Path.Combine(Path.GetTempPath(), $"molly-engine-smoke-{Guid.NewGuid():N}");
Directory.CreateDirectory(work);
using var stock = ModArchive.Open(stockPath);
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

var firstMod = new ProfileMod(Guid.NewGuid(), "First", first);
var secondMod = new ProfileMod(Guid.NewGuid(), "Second", zip);
var profile = new ModProfile("Engine smoke", stockPath, [firstMod, secondMod]);
CheckRequiredDependencies(profile, firstMod, secondMod);
var output = Path.Combine(work, "staged.pak");
var result = new DrgPackageBuilder().Build(stockPath, profile, output);
using (var outputArchive = ModArchive.Open(output))
{
    Require(Encoding.UTF8.GetString(outputArchive.Read(markerPath)) == "higher priority", "PAK/ZIP resolution or priority failed.");
    Require(outputArchive.Read(registryPath).SequenceEqual(originalBytes), "Stock registry bytes changed on the no-append path.");
    Require(outputArchive.Read(controller + ".uasset").SequenceEqual(stock.Read(controller + ".uasset")), "Stock replacement header did not survive the PAK merge.");
    Require(outputArchive.Read(controller + ".uexp").SequenceEqual(stock.Read(controller + ".uexp")), "Stock replacement exports did not survive the PAK merge.");
}
Require(result.ModCount == 2 && result.Warnings.Count > 0, "Build diagnostics were incomplete.");

var game = Path.Combine(work, "SimulatedSteamInstall");
Directory.CreateDirectory(game);
var pretendStock = Path.Combine(game, SteamInstallation.GamePakName);
File.WriteAllText(pretendStock, "protected stock sentinel");
var install = new SteamInstallation(pretendStock, null, null);
var deploy = new ModDeployment(Path.Combine(work, "Ownership"));
await deploy.ApplyAsync(install, output);
Require(deploy.IsApplied(install), "A verified Molly archive did not deploy.");
await deploy.DisableAsync(install);
Require(!File.Exists(Path.Combine(game, DrgPackageBuilder.OutputFileName)), "The owned PAK was not removed.");
Require(File.ReadAllText(pretendStock) == "protected stock sentinel", "The protected stock file changed.");
Console.WriteLine($"PASS: stock index, PAK and ZIP, file precedence, split replacement, CUE4Parse verification, and apply/disable in {work}.");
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

static void CheckRequiredDependencies(ModProfile profile, ProfileMod firstMod, ProfileMod secondMod)
{
    var dependent = firstMod with { ModIoId = 41, RequiredModIoIds = [42] };
    var requirement = secondMod with { ModIoId = 42 };
    (profile with { Mods = [dependent, requirement] }).EnsureEnabledDependencies();
    Console.WriteLine("PASS: EnabledRequiredModAllowsApply");

    CheckRejected(profile with { Mods = [dependent, requirement with { Enabled = false }] },
        "DisabledRequiredModBlocksApply");
    CheckRejected(profile with { Mods = [dependent] }, "MissingRequiredModBlocksApply");
    (profile with { Mods = [dependent with { Enabled = false }] }).EnsureEnabledDependencies();
    Console.WriteLine("PASS: DisabledDependentDoesNotBlockApply");

    static void CheckRejected(ModProfile blocked, string testName)
    {
        try
        {
            new DrgPackageBuilder().Build("unread-stock-path", blocked, "unused-output-path");
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("requires", StringComparison.Ordinal))
        {
            Console.WriteLine($"PASS: {testName}");
            return;
        }

        throw new InvalidOperationException($"{testName} failed.");
    }
}
