using System.Security.Cryptography;
using System.Text.Json;
using Molly.Core;
using Molly.Core.Integration;
using Molly.Core.Profiles;
using Molly.Core.Steam;
using Molly.Unreal;

namespace Molly.Smoke;

internal static class ModdingDeploymentProbe
{
    internal static async Task VerifyAsync(string stockPath, string runtimePath, ModProfile profile)
    {
        var source = new SteamInstallation(Path.GetFullPath(stockPath), null, null);
        // Keep the installed executable read-only and deny writes throughout the probe.
        using var original = File.OpenRead(source.GameExecutablePath);
        if (DrgModdingCheck.Find(original) is not { Patched: false })
            throw new InvalidDataException("The deployment probe requires a supported, unpatched Steam executable.");
        original.Position = 0;
        var expected = await SHA256.HashDataAsync(original);
        var runtimeBytes = await File.ReadAllBytesAsync(runtimePath);
        var directory = Directory.CreateTempSubdirectory("molly-deployment-smoke-");
        try
        {
            var paks = directory.CreateSubdirectory("FSD/Content/Paks");
            var temporary = new SteamInstallation(Path.Combine(paks.FullName, SteamInstallation.GamePakName), null, null);
            Directory.CreateDirectory(temporary.GameBinariesDirectory);
            await File.WriteAllTextAsync(temporary.GamePakPath, "stock sentinel");
            File.Copy(source.GameExecutablePath, temporary.GameExecutablePath);

            var session = Guid.NewGuid();
            var staged = Path.Combine(directory.FullName, "staged.pak");
            var builder = new DrgPackageBuilder { ShowLobbyModList = true, LookupLobbyMods = true, LookupSession = session };
            var result = builder.Build(source.GamePakPath, profile, staged);
            if (result.VerifiedOnly || result.LookupSession != session)
                throw new InvalidDataException("Expected a tagged profile with live title lookup.");

            var deployment = new ModDeployment(directory.FullName);
            var runtime = new DrgRuntimeDeployment(directory.FullName);
            using var github = new HttpClient(ApiTransport.CreateHandler());
            var ue4ss = new Ue4ssDeployment(directory.FullName, github);
            runtime.EnsureCanApply(temporary);
            await ue4ss.DeployAsync(temporary, required: true, () =>
                runtime.ApplyAsync(temporary, runtimeBytes, profile.Mods, publishLobbyMods: true, lookupLobbyMods: true,
                    apiKey: "smoke-fixture", lookupSession: result.LookupSession,
                    deployProfile: () => deployment.ApplyAsync(temporary, staged, result.VerifiedOnly, disableBuiltInModding: true)));

            var development = Ue4ssPackage.Current == Ue4ssPackage.Developer;
            foreach (var name in Ue4ssPackage.AllFiles)
            {
                if (File.Exists(Path.Combine(temporary.GameBinariesDirectory, name)) != (name != Ue4ssPackage.Symbols || development))
                    throw new InvalidDataException($"Incorrect UE4SS deployment for {name}.");
            }
            Console.WriteLine($"PASS: downloaded, verified and installed {Ue4ssPackage.Current.DownloadUri.Segments[^1]} on the temporary copy.");

            if (!deployment.IsGamePatched(temporary) || !runtime.IsInstalled(temporary))
                throw new InvalidDataException("The game patch, verified backup and runtime must coexist.");
            var configPath = Path.Combine(temporary.GameBinariesDirectory, DrgRuntimeDeployment.ConfigurationName);
            var config = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(configPath),
                DrgRuntimeJsonContext.Default.DrgRuntimeConfiguration);
            var payload = SteamModListReporter.ReadAppliedPayload(temporary, deployment);
            if (config is not { PublishLobbyMods: true, LookupLobbyMods: true, ApiKeyProtected: not null } ||
                config.LookupSession != session || config.Payload != payload ||
                payload != """[{"name":"42","version":"2.1","category":3}]""")
                throw new InvalidDataException("Runtime settings disagree with the applied profile.");
            using (var applied = ModArchive.Open(Path.Combine(paks.FullName, DrgPackageBuilder.OutputFileName)))
                SteamTooltipAssetProbe.VerifyFallback(applied, live: true, session: config.LookupSession);

            var cleanup = new GameCleanup(directory.FullName, deployment, runtime, ue4ss);
            await cleanup.UninstallAsync(ModProfileCollection.CreateDefault(), temporary);
            await cleanup.UninstallAsync(ModProfileCollection.CreateDefault(), temporary);
            using var restored = File.OpenRead(temporary.GameExecutablePath);
            var restoredHash = await SHA256.HashDataAsync(restored);
            if (!expected.SequenceEqual(restoredHash) ||
                Directory.GetFileSystemEntries(temporary.GameBinariesDirectory).Length != 1 ||
                File.Exists(Path.Combine(paks.FullName, DrgPackageBuilder.OutputFileName)))
                throw new InvalidDataException("Uninstall did not restore the clean installation.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
