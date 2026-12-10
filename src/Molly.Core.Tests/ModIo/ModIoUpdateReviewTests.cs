using System.Net;
using Molly.Core.ModIo;
using Molly.Core.Profiles;

namespace Molly.Core.Tests.ModIo;

public sealed class ModIoUpdateReviewTests
{
    [Fact]
    public async Task ChecksEachModOnceAndKeepsCandidatesInProfileOrder()
    {
        var first = Installed(50, 151, "v2.0", enabled: false);
        var local = Installed(null, null);
        var current = Installed(60, 170);
        var duplicate = Installed(50, 148, "1.0");
        var last = Installed(13, 135, "pinned");
        var profile = new List<ProfileMod> { first, local, current, duplicate, last };
        var requests = new List<long>();
        var files = new Dictionary<long, ModIoMod>
        {
            [50] = Live(50, 152, "2.0.0"),
            [60] = Live(60, 170),
            [13] = Live(13, 146, "summer build"),
        };

        var review = await ModIoUpdateReview.CheckAsync(
            profile,
            (id, _) =>
            {
                requests.Add(id);
                if (id == 50)
                {
                    profile.Reverse();
                }

                return Task.FromResult(files[id]);
            },
            TestContext.Current.CancellationToken);

        Assert.Equal([50L, 60L, 13L], requests);
        Assert.Collection(review.Updates,
            candidate =>
            {
                Assert.Same(first, candidate.Mod);
                Assert.Equal(152, candidate.File.Id);
                Assert.Equal("2.0.0", candidate.File.Version);
                Assert.False(candidate.Mod.Enabled);
            },
            candidate =>
            {
                Assert.Same(duplicate, candidate.Mod);
                Assert.Equal(152, candidate.File.Id);
            },
            candidate =>
            {
                Assert.Same(last, candidate.Mod);
                Assert.Equal(146, candidate.File.Id);
                Assert.Equal("summer build", candidate.File.Version);
            });
        Assert.Empty(review.Issues);
    }

    [Theory]
    [InlineData(9L, "3.0")]
    [InlineData(10L, "3.0")]
    [InlineData(11L, "v1.9")]
    public async Task DoesNotOfferEarlierOrAlreadyInstalledFiles(long liveId, string liveVersion)
    {
        var installed = Installed(2, 10, "2.0.0");

        var review = await ModIoUpdateReview.CheckAsync([installed],
            (id, _) => Task.FromResult(Live(id, liveId, liveVersion)),
            TestContext.Current.CancellationToken);

        Assert.Empty(review.Updates);
        Assert.Empty(review.Issues);
    }

    [Fact]
    public async Task UnavailableModsProduceSafeIssuesAndOtherModsAreStillChecked()
    {
        var missing = Installed(2, 30);
        var restricted = Installed(3, 40);
        var interrupted = Installed(4, 50);
        var available = Installed(5, 60);
        const string privateRequest = "https://api.mod.io/v1/games/2475/mods/2?api_key=fixture-private-value";
        var requests = new List<long>();

        var review = await ModIoUpdateReview.CheckAsync([missing, restricted, interrupted, available],
            (id, _) =>
            {
                requests.Add(id);
                return id switch
                {
                    2 => Task.FromException<ModIoMod>(new ModIoException(privateRequest, HttpStatusCode.NotFound)),
                    3 => Task.FromException<ModIoMod>(new ModIoException(privateRequest, HttpStatusCode.Forbidden)),
                    4 => Task.FromException<ModIoMod>(new HttpRequestException(privateRequest)),
                    _ => Task.FromResult(Live(id, 61)),
                };
            },
            TestContext.Current.CancellationToken);

        Assert.Equal([2L, 3L, 4L, 5L], requests);
        Assert.Equal(new ModIoUpdateIssue(missing, "This mod is no longer available on mod.io."), review.Issues[0]);
        Assert.Equal(new ModIoUpdateIssue(restricted, "mod.io denied access to this mod."), review.Issues[1]);
        Assert.Equal(new ModIoUpdateIssue(interrupted, "Molly could not check this mod on mod.io. Try again later."), review.Issues[2]);
        Assert.Equal(3, review.Issues.Count);
        Assert.Same(available, Assert.Single(review.Updates).Mod);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "mod.io rejected the credential. Check your mod.io settings.")]
    [InlineData(HttpStatusCode.TooManyRequests, "mod.io is rate limiting update checks. Try again later.")]
    public async Task GlobalFailuresStopNewRequestsButKeepCompletedChecks(HttpStatusCode status, string message)
    {
        var complete = Installed(2, 30);
        var blocked = Installed(3, 40);
        var uncheckedMod = Installed(4, 50);
        var duplicateOfComplete = Installed(2, 29);
        var requests = new List<long>();

        var review = await ModIoUpdateReview.CheckAsync([complete, blocked, uncheckedMod, duplicateOfComplete],
            (id, _) =>
            {
                requests.Add(id);
                return id == 2 ? Task.FromResult(Live(id, 31)) :
                    Task.FromException<ModIoMod>(new ModIoException("Raw server message", status));
            },
            TestContext.Current.CancellationToken);

        Assert.Equal([2L, 3L], requests);
        Assert.Equal([complete, duplicateOfComplete], review.Updates.Select(candidate => candidate.Mod));
        Assert.Equal(
            [new ModIoUpdateIssue(blocked, message), new ModIoUpdateIssue(uncheckedMod, message)],
            review.Issues);
    }

    [Fact]
    public async Task MissingInstalledOrLiveFileAndMismatchedMetadataAreReported()
    {
        var unpinned = Installed(2, null);
        var unpublished = Installed(3, 40);
        var mismatched = Installed(4, 50);
        var requests = new List<long>();

        var review = await ModIoUpdateReview.CheckAsync([unpinned, unpublished, mismatched],
            (id, _) =>
            {
                requests.Add(id);
                return Task.FromResult(id == 3 ? Live(id, null) : Live(99, 51));
            },
            TestContext.Current.CancellationToken);

        Assert.Empty(review.Updates);
        Assert.Equal([3L, 4L], requests);
        Assert.Equal(
            [
                new ModIoUpdateIssue(unpinned, "Molly has no installed mod.io file ID to compare for this mod."),
                new ModIoUpdateIssue(unpublished, "This mod has no published Windows file on mod.io."),
                new ModIoUpdateIssue(mismatched, "mod.io returned a different mod than Molly requested."),
            ],
            review.Issues);
    }

    [Fact]
    public async Task CancellationDiscardsPartialResultsAndStopsFurtherRequests()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var requests = new List<long>();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ModIoUpdateReview.CheckAsync(
            [Installed(2, 30), Installed(3, 40)],
            (id, token) =>
            {
                Assert.Equal(cancellation.Token, token);
                requests.Add(id);
                cancellation.Cancel();
                return Task.FromResult(Live(id, 31));
            },
            cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Equal([2L], requests);
    }

    private static ProfileMod Installed(long? modId, long? fileId, string? version = null, bool enabled = true) =>
        new(Guid.NewGuid(), "Fixture mod", "fixture.pak", enabled, modId, fileId, version);

    private static ModIoMod Live(long modId, long? fileId, string? version = null) =>
        new(modId, "Fixture mod", "fixture-mod", "", "https://mod.io/g/drg/m/fixture-mod", fileId, version);
}
