using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Molly.Core.Steam;

public sealed partial record SteamInstallation(string GamePakPath, string? SteamExecutablePath, string? BuildId)
{
    public const string AppId = "548430";
    public const string GamePakName = "FSD-WindowsNoEditor.pak";

    public string PackageDirectory => Path.GetDirectoryName(GamePakPath)!;

    [SupportedOSPlatform("windows")]
    public static SteamInstallation? Discover()
    {
        var root = FindSteamRoot();
        if (root is null)
        {
            return null;
        }

        foreach (var library in EnumerateLibraries(root))
        {
            var steamApps = Path.Combine(library, "steamapps");
            var manifest = Path.Combine(steamApps, $"appmanifest_{AppId}.acf");
            if (!File.Exists(manifest))
            {
                continue;
            }

            var contents = File.ReadAllText(manifest);
            var installDirectory = InstallDirectoryPattern().Match(contents).Groups[1].Value;
            if (string.IsNullOrWhiteSpace(installDirectory) || Path.GetFileName(installDirectory) != installDirectory)
            {
                continue;
            }

            var pakPath = Path.Combine(steamApps, "common", installDirectory, "FSD", "Content", "Paks", GamePakName);
            if (File.Exists(pakPath))
            {
                return new SteamInstallation(pakPath, Path.Combine(root, "steam.exe"), ReadBuildId(contents));
            }
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    public static SteamInstallation FromPakPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!Path.GetFileName(fullPath).Equals(GamePakName, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Choose Steam's {GamePakName}.", fullPath);
        }

        var steamRoot = FindSteamRoot();
        var steamApps = new FileInfo(fullPath).Directory?.Parent?.Parent?.Parent?.Parent?.Parent;
        var manifest = steamApps is null ? null : Path.Combine(steamApps.FullName, $"appmanifest_{AppId}.acf");
        return new SteamInstallation(fullPath, steamRoot is null ? null : Path.Combine(steamRoot, "steam.exe"),
            manifest is not null && File.Exists(manifest) ? ReadBuildId(File.ReadAllText(manifest)) : null);
    }

    [SupportedOSPlatform("windows")]
    public void Launch()
    {
        if (SteamExecutablePath is null)
        {
            using var process = Process.Start(new ProcessStartInfo($"steam://run/{AppId}") { UseShellExecute = true });
            return;
        }

        Process.StartAndForget(new ProcessStartInfo(SteamExecutablePath, ["-applaunch", AppId])
        {
            InheritedHandles = []
        });
    }

    public static void EnsureGameClosed()
    {
        var processes = Process.GetProcessesByName("FSD-Win64-Shipping");
        try
        {
            if (processes.Length != 0)
            {
                throw new InvalidOperationException("Close Deep Rock Galactic before applying or disabling mods.");
            }
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? FindSteamRoot()
    {
        var candidates = new[]
        {
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam")
        };

        return candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(Path.Combine(path, "steam.exe")));
    }

    private static IEnumerable<string> EnumerateLibraries(string root)
    {
        yield return root;
        var libraries = Path.Combine(root, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(libraries))
        {
            yield break;
        }

        foreach (Match match in LibraryPathPattern().Matches(File.ReadAllText(libraries)))
        {
            var path = match.Groups[1].Value.Replace(@"\\", @"\", StringComparison.Ordinal);
            if (!path.Equals(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(path))
            {
                yield return path;
            }
        }
    }

    private static string? ReadBuildId(string contents)
    {
        var match = BuildIdPattern().Match(contents);
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex LibraryPathPattern();

    [GeneratedRegex("\"installdir\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex InstallDirectoryPattern();

    [GeneratedRegex("\"buildid\"\\s+\"([0-9]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex BuildIdPattern();
}
