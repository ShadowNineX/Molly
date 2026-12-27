using Molly.Core.Updates;

namespace Molly.Core.Tests.Updates;

public sealed class WhatsNewTests
{
    private AppSettings _settings = new();

    [Fact]
    public void FreshInstallIsQuietAndEachUpgradeShowsOnce()
    {
        Assert.False(Launch("1.1.0"));
        Assert.False(Launch("1.1.0.0"));
        Assert.True(Launch("1.1.1.0"));
        Assert.False(Launch("1.1.1.8"));
        Assert.True(Launch("1.1.2"));
        Assert.False(Launch("1.1.2", updated: true));
    }

    [Fact]
    public void FirstUpgradeRecognizesAnOlderPortableRegistration()
    {
        Assert.True(Launch("1.1.2.0", previous: "1.1.1"));
        Assert.False(Launch("1.1.2.0", previous: "1.1.1"));
    }

    [Fact]
    public void UpdaterRestartWorksWithoutAnExistingRegistration()
    {
        Assert.True(Launch("1.1.2", updated: true));
        Assert.False(Launch("1.1.2"));
    }

    [Fact]
    public void DisablingThenReEnablingSkipsOnlyTheOptedOutUpdates()
    {
        Assert.False(Launch("1.1.1", previous: "1.1.0", enabled: false));
        Assert.False(Launch("1.1.2", updated: true, enabled: false));
        Assert.False(Launch("1.1.2", enabled: true));
        Assert.True(Launch("1.1.3", enabled: true));
    }

    [Fact]
    public void RollbackAndReturningToTheSameReleaseDoNotReplayNotes()
    {
        Assert.False(Launch("1.1.1", previous: "1.1.2"));
        Assert.False(Launch("1.1.0"));
        Assert.False(Launch("1.1.2", updated: true));
        Assert.True(Launch("1.2.0"));
    }

    [Fact]
    public void EveryLaunchShowsEvenWithoutAnUpgrade()
    {
        _settings = new AppSettings { ShowWhatsNew = WhatsNewFrequency.EveryLaunch };
        Assert.True(Launch("1.1.1"));
        Assert.True(Launch("1.1.1"));
        Assert.True(Launch("1.1.2"));
    }

    [Fact]
    public void OnlyInstalledVersionIsVisibleUntilOlderVersionsAreRequested()
    {
        const string markdown = """
            # Changelog
            ## [Unreleased]
            - Work in progress
            ## [1.1.20]
            - Newer build
            ## [1.1.2] - 2026-12-19
            - First change
            * Second change
            ## [1.1.1]
            - Previous release
            ## [1.1.1]
            - Duplicate
            ## v1.1.0
            - Older release
            """;

        var notes = WhatsNew.Parse(markdown, new Version(1, 1, 2, 0));
        Assert.NotNull(notes);
        var current = Assert.Single(notes.VisibleReleases(false));
        Assert.Equal("1.1.2", current.VersionNumber);
        Assert.Equal("Dec 19, 2026", current.Date);
        Assert.Equal(["First change", "Second change"], current.Changes);
        Assert.Equal(["1.1.2", "1.1.1", "1.1.0"], notes.VisibleReleases(true).Select(item => item.VersionNumber));
        Assert.Same(current, Assert.Single(notes.VisibleReleases(false)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("## [1.1.20]\n- Different release")]
    [InlineData("## [1.1.2]\n## [1.1.1]\n- Older release")]
    [InlineData("## [1.1.2-beta]\n- Prerelease")]
    public void MissingOrEmptySectionsNeverBorrowAnotherVersionsNotes(string markdown) =>
        Assert.Null(WhatsNew.Parse(markdown, new Version(1, 1, 2)));

    [Fact]
    public void EmbeddedChangelogIncludesEveryReleaseThroughTheRequestedVersion()
    {
        var notes = WhatsNew.ForVersion(new Version(1, 1, 4));
        Assert.NotNull(notes);
        Assert.Equal("1.1.4", Assert.Single(notes.VisibleReleases(false)).VersionNumber);
        Assert.Equal(["1.1.4", "1.1.3", "1.1.2", "1.1.1", "1.1.0", "1.0.9", "1.0.8", "1.0.7",
            "1.0.6", "1.0.5", "1.0.4", "1.0.3", "1.0.2", "1.0.1", "1.0.0"], notes.Releases.Select(r => r.VersionNumber));
        Assert.All(notes.Releases, release => Assert.NotEmpty(release.Changes));
        var first = WhatsNew.ForVersion(new Version(1, 0, 0, 0));
        Assert.NotNull(first);
        Assert.Equal("1.0.0", Assert.Single(first.Releases).VersionNumber);
    }

    private bool Launch(string version, string? previous = null, bool updated = false, bool? enabled = null)
    {
        if (enabled is bool show)
            _settings = _settings with { ShowWhatsNew = show ? WhatsNewFrequency.AfterUpdate : WhatsNewFrequency.Never };
        var result = _settings.OnLaunch(Version.Parse(version), previous is null ? null : Version.Parse(previous), updated);
        _settings = result.Settings;
        return result.ShowNotes;
    }
}
