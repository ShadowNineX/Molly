using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Molly.Core.Steam;

public sealed partial record SteamInstallation(string GamePakPath, string? SteamExecutablePath, string? BuildId)
{
    public const string AppId = "548430";
    internal const uint AppIdNumber = 548430;
    public const string GamePakName = "FSD-WindowsNoEditor.pak";
    private const string GameProcessName = "FSD-Win64-Shipping";

    public string PackageDirectory => Path.GetDirectoryName(GamePakPath)!;
    internal string GameExecutablePath => Path.GetFullPath(Path.Combine(PackageDirectory, "..", "..",
        "Binaries", "Win64", GameProcessName + ".exe"));
    internal string GameBinariesDirectory => Path.GetDirectoryName(GameExecutablePath)!;

    public static string FormatPathForDisplay(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)!;
        var formatted = root;
        if (OperatingSystem.IsWindows())
        {
            var driveIndex = root.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                root.StartsWith(@"\\.\", StringComparison.Ordinal) ? 4 : 0;
            if (root.Length > driveIndex + 1 && char.IsAsciiLetter(root[driveIndex]) && root[driveIndex + 1] == ':')
            {
                formatted = root[..driveIndex] + char.ToUpperInvariant(root[driveIndex]) + root[(driveIndex + 1)..];
            }
        }

        var options = new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = 0,
            IgnoreInaccessible = true,
        };
        var segments = fullPath[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            formatted = Path.Combine(formatted, GetDisplayName(formatted, segment, options));
        }

        return Path.EndsInDirectorySeparator(fullPath) && !Path.EndsInDirectorySeparator(formatted)
            ? formatted + Path.DirectorySeparatorChar
            : formatted;
    }

    private static string GetDisplayName(string directory, string segment, EnumerationOptions options)
    {
        try
        {
            string? firstMatch = null;
            var ambiguous = false;
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos(segment, options))
            {
                if (entry.Name.Equals(segment, StringComparison.Ordinal)) return segment;
                if (!entry.Name.Equals(segment, StringComparison.OrdinalIgnoreCase)) continue;

                ambiguous |= firstMatch is not null;
                firstMatch ??= entry.Name;
            }

            return ambiguous ? segment : firstMatch ?? segment;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return segment;
        }
    }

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
        var startInfo = CreateLaunchStartInfo();
        if (startInfo.UseShellExecute)
        {
            using var process = Process.Start(startInfo);
            return;
        }

        Process.StartAndForget(startInfo);
    }

    internal ProcessStartInfo CreateLaunchStartInfo()
    {
        if (SteamExecutablePath is null)
            return new ProcessStartInfo($"steam://run/{AppId}") { UseShellExecute = true };

        return new ProcessStartInfo(SteamExecutablePath, ["-applaunch", AppId])
        {
            InheritedHandles = []
        };
    }

    [SupportedOSPlatform("windows")]
    public bool IsRunning()
    {
        using var game = FindRunningGame(requestStop: false);
        return game is not null;
    }

    [SupportedOSPlatform("windows")]
    public bool RequestStop()
    {
        using var game = FindRunningGame(requestStop: true);
        return game is not null;
    }

    public static void EnsureGameClosed()
    {
        var processes = Process.GetProcessesByName(GameProcessName);
        try
        {
            if (processes.Length != 0)
            {
                throw new InvalidOperationException("Close Deep Rock Galactic before applying or disabling mods.");
            }
        }
        finally
        {
            DisposeProcesses(processes);
        }
    }

    [SupportedOSPlatform("windows")]
    public async Task WaitForGameExitAsync(CancellationToken cancellationToken)
    {
        using var game = FindRunningGame(requestStop: false, pin: true);
        if (game is not null) await game.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
    }

    [SupportedOSPlatform("windows")]
    private Process? FindRunningGame(bool requestStop, bool pin = false)
    {
        var gameExecutable = GameExecutablePath;
        var processes = Process.GetProcessesByName(GameProcessName);
        Process? selected = null;
        Exception? inaccessible = null;
        bool cannotCloseWindow = false;
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (!IdentifyGameProcess(process, gameExecutable, pin || requestStop))
                        continue;

                    if (!requestStop || !process.HasExited && process.CloseMainWindow())
                        return selected = process;

                    cannotCloseWindow |= !process.HasExited;
                }
                catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
                {
                    if (!HasExited(process))
                        inaccessible ??= exception;
                }
            }
        }
        finally
        {
            DisposeProcesses(processes, selected);
        }

        if (cannotCloseWindow)
            throw new InvalidOperationException("Deep Rock Galactic has no main window that can receive a close request. Wait for startup or close its in-game dialogs, then try again.");
        if (inaccessible is not null)
            throw new InvalidOperationException("Molly could not verify the running Deep Rock Galactic process. Use the game window or Steam to close it.", inaccessible);

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static bool IdentifyGameProcess(Process process, string gameExecutable, bool pin)
    {
        if (pin)
        {
            // Keep the same process handle from identification through close or exit.
            _ = process.SafeHandle;
        }

        if (process.HasExited)
            return false;

        var executable = process.MainModule?.FileName
            ?? throw new InvalidOperationException("The process has no readable executable path.");
        return Path.GetFullPath(executable).Equals(gameExecutable, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static void DisposeProcesses(Process[] processes, Process? except = null)
    {
        foreach (var process in processes)
            if (process != except) process.Dispose();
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
