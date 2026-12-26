using Molly.Core.Profiles;

namespace Molly.Core.Steam;

/// <summary>Removes deployments through the same ownership checks and rollback used by Apply.</summary>
public sealed class GameCleanup(string dataDirectory, ModDeployment deployment, DrgRuntimeDeployment runtime,
    Ue4ssDeployment ue4ss)
{
    private readonly string _journals = Path.Combine(Path.GetFullPath(dataDirectory), "deployment");

    public Task RemoveAsync(SteamInstallation installation, CancellationToken cancellationToken = default) =>
        ue4ss.DeployAsync(installation, required: false, () =>
            runtime.RemoveAsync(installation, cancellationToken, () => deployment.DisableAsync(installation, cancellationToken)),
            cancellationToken);

    public Task UninstallAsync(ModProfileCollection collection, SteamInstallation? discovered,
        CancellationToken cancellationToken = default, string? selectedGamePakPath = null) => Task.Run(async () =>
    {
        deployment.EnsureGameClosed();
        foreach (var installation in FindDeployments(collection, discovered, selectedGamePakPath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RemoveAsync(installation, cancellationToken);
        }
    }, cancellationToken);

    private List<SteamInstallation> FindDeployments(ModProfileCollection collection, SteamInstallation? discovered,
        string? selectedGamePakPath)
    {
        // Old journals contain just the hash of the target path. Try every known location,
        // including the last applied profile if the user later selected another Steam library.
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var candidates = new HashSet<string>(comparer);
        foreach (var path in new[] { collection.AppliedProfile?.GamePakPath, selectedGamePakPath, discovered?.GamePakPath })
        {
            if (path is not null && Path.IsPathFullyQualified(path) &&
                Path.GetFileName(path).Equals(SteamInstallation.GamePakName, StringComparison.OrdinalIgnoreCase))
                candidates.Add(Path.GetFullPath(path));
        }

        const string lobbySuffix = ".json.lobby";
        var pending = new HashSet<string>(comparer);
        string[] records;
        try { records = Directory.GetFiles(_journals, "*.json"); }
        catch (DirectoryNotFoundException) { records = []; }
        foreach (var record in records)
        {
            var name = Path.GetFileNameWithoutExtension(record);
            if (IsHash(name))
            {
                var state = ModDeployment.ReadState(record);
                if (state.GamePakPath is { } path)
                {
                    if (!Path.IsPathFullyQualified(path) ||
                        !comparer.Equals(record, deployment.JournalPath(new SteamInstallation(path, null, null))))
                        throw new InvalidDataException("Molly’s deployment record does not match the recorded game path.");
                    candidates.Add(Path.GetFullPath(path));
                }
                if (state.CurrentHash is not null || state.TransactionId is not null) pending.Add(record);
            }
            else if ((name.EndsWith(lobbySuffix, StringComparison.Ordinal) && IsHash(name[..^lobbySuffix.Length])) ||
                (name.Split('-') is ["ue4ss" or "runtime" or "proxy", var key] && IsHash(key)))
                pending.Add(record);
        }

        var installations = new List<SteamInstallation>();
        foreach (string path in candidates)
        {
            var installation = new SteamInstallation(path, null, null);
            var journal = deployment.JournalPath(installation);
            bool pak = pending.Remove(journal);
            bool lobby = pending.Remove(journal + ".lobby.json");
            bool native = pending.Remove(runtime.JournalPath(installation));
            bool legacy = pending.Remove(runtime.JournalPath(installation, legacy: true));
            bool loader = pending.Remove(ue4ss.JournalPath(installation));
            bool applied = comparer.Equals(path, collection.AppliedProfile?.GamePakPath);
            if (!pak && !lobby && !native && !legacy && !loader && !applied) continue;

            if (!Directory.Exists(Path.GetPathRoot(path)))
                throw new IOException($"Reconnect the Steam drive for {path} before uninstalling Molly.");
            if ((!pak && applied && File.Exists(Path.Combine(installation.PackageDirectory, ModDeployment.ModPakName))) ||
                (!native && (HasFile(DrgRuntimeDeployment.RuntimeDllName) || HasFile(DrgRuntimeDeployment.ConfigurationName))) ||
                (!loader && HasFile(Ue4ssPackage.Script)))
                throw new InvalidOperationException("Molly cannot verify ownership of all deployed files. Restore the missing deployment records before uninstalling.");

            if (pak || lobby || native || legacy || loader || deployment.IsGamePatched(installation))
                installations.Add(installation);

            bool HasFile(string name) => File.Exists(Ue4ssDeployment.CheckedPath(installation.GameBinariesDirectory, name));
        }
        if (pending.Count != 0)
            throw new InvalidOperationException("Molly could not locate a previous deployment. Select its Steam game archive in Settings and disable Molly mods before uninstalling.");

        return installations;

        static bool IsHash(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
    }
}
