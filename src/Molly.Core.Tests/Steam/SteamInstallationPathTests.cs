using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class SteamInstallationPathTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("molly-steam-paths-");

    [Fact]
    public void NormalizesSeparatorsAndUsesDiskCasingForEveryExistingComponent()
    {
        var paks = Path.Combine(_work.FullName, "Steam", "Deep Rock Galactic", "Paks");
        Directory.CreateDirectory(paks);
        var pak = Path.Combine(paks, SteamInstallation.GamePakName);
        File.WriteAllBytes(pak, []);
        if (OperatingSystem.IsWindows()) File.SetAttributes(pak, FileAttributes.Hidden);
        var input = string.Join('/', _work.FullName, "steam", "deep rock galactic", "paks", "fsd-windowsnoeditor.pak");

        var result = SteamInstallation.FormatPathForDisplay(input);

        Assert.Equal(Path.Combine(DisplayRoot(), "Steam", "Deep Rock Galactic", "Paks", SteamInstallation.GamePakName), result);
    }

    [Fact]
    public void FallsBackToInputSpellingAfterTheLastExistingComponent()
    {
        Directory.CreateDirectory(Path.Combine(_work.FullName, "SteamApps"));
        var input = Path.Combine(_work.FullName, "steamapps", "missingFolder", "Unavailable.PAK");

        var result = SteamInstallation.FormatPathForDisplay(input);

        Assert.Equal(Path.Combine(DisplayRoot(), "SteamApps", "missingFolder", "Unavailable.PAK"), result);
    }

    [Fact]
    public void FallsBackWhenAParentComponentIsAFile()
    {
        File.WriteAllBytes(Path.Combine(_work.FullName, "Archive.Pak"), []);
        var input = Path.Combine(_work.FullName, "archive.pak", "Unknown.bin");

        var result = SteamInstallation.FormatPathForDisplay(input);

        Assert.Equal(Path.Combine(DisplayRoot(), "Archive.Pak", "Unknown.bin"), result);
    }

    [Fact]
    public void UsesExactSpellingAndAvoidsChoosingAnAmbiguousReplacement()
    {
        Directory.CreateDirectory(Path.Combine(_work.FullName, "Steam"));
        Directory.CreateDirectory(Path.Combine(_work.FullName, "STEAM"));
        var diskNames = _work.EnumerateDirectories().Select(directory => directory.Name).ToArray();
        var exactName = diskNames.Contains("STEAM", StringComparer.Ordinal) ? "STEAM" : "Steam";

        var exact = SteamInstallation.FormatPathForDisplay(Path.Combine(_work.FullName, exactName));
        var lower = SteamInstallation.FormatPathForDisplay(Path.Combine(_work.FullName, "steam"));

        Assert.Equal(Path.Combine(DisplayRoot(), exactName), exact);
        var expectedLowerMatch = diskNames.Length == 1 ? diskNames[0] : "steam";
        Assert.Equal(Path.Combine(DisplayRoot(), expectedLowerMatch), lower);
    }

    [Fact]
    public void NormalizesDotSegmentsAndPreservesADirectoryEnding()
    {
        Directory.CreateDirectory(Path.Combine(_work.FullName, "Steam"));
        var input = Path.Combine(_work.FullName, ".", "Unneeded", "..", "steam") + Path.DirectorySeparatorChar;

        var result = SteamInstallation.FormatPathForDisplay(input);

        Assert.Equal(Path.Combine(DisplayRoot(), "Steam") + Path.DirectorySeparatorChar, result);
    }

    [Fact]
    public void NormalizesTheFilesystemRoot()
    {
        var root = Path.GetPathRoot(_work.FullName)!;
        var hasWindowsDrive = OperatingSystem.IsWindows() && root.Length > 1 && root[1] == ':';
        var input = hasWindowsDrive ? char.ToLowerInvariant(root[0]) + root[1..] : root;
        var expected = hasWindowsDrive ? char.ToUpperInvariant(root[0]) + root[1..] : root;

        Assert.Equal(expected, SteamInstallation.FormatPathForDisplay(input));
    }

    private string DisplayRoot() => SteamInstallation.FormatPathForDisplay(_work.FullName);

    public void Dispose() => _work.Delete(recursive: true);
}
