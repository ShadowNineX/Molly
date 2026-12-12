using System.Net;
using Molly.Core.Profiles;

namespace Molly.Core.ModIo;

public sealed record ModIoUpdateCandidate(ProfileMod Mod, ModIoFile File);

public sealed record ModIoUpdateIssue(ProfileMod Mod, string Message);

public sealed record ModIoUpdateReviewResult(
    IReadOnlyList<ModIoUpdateCandidate> Updates,
    IReadOnlyList<ModIoUpdateIssue> Issues);

public static class ModIoUpdateReview
{
    public static Task<ModIoUpdateReviewResult> CheckForUpdatesAsync(this ModProfile profile,
        ModIoClient client, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ids = profile.Mods.Where(mod => mod is { ModIoId: > 0, ModIoFileId: > 0 })
            .Select(mod => mod.ModIoId!.Value);
        return CheckAsync(profile.Mods, client.CreateBatchLookup(ids), cancellationToken);
    }

    public static async Task<ModIoUpdateReviewResult> CheckAsync(
        IEnumerable<ProfileMod> mods,
        Func<long, CancellationToken, Task<ModIoMod>> getModAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mods);
        ArgumentNullException.ThrowIfNull(getModAsync);
        cancellationToken.ThrowIfCancellationRequested();

        var updates = new List<ModIoUpdateCandidate>();
        var issues = new List<ModIoUpdateIssue>();
        var reviewed = new Dictionary<long, ModFileReview>();
        string? globalIssue = null;
        foreach (var mod in mods.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mod.ModIoId is not > 0)
            {
                continue;
            }

            if (mod.ModIoFileId is not > 0)
            {
                issues.Add(new(mod, "Molly has no installed mod.io file ID to compare for this mod."));
                continue;
            }

            var modId = mod.ModIoId.Value;
            if (!reviewed.TryGetValue(modId, out var review))
            {
                if (globalIssue is not null)
                {
                    issues.Add(new(mod, globalIssue));
                    continue;
                }

                review = await ReadReviewAsync(modId, getModAsync, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                reviewed.Add(modId, review);
                globalIssue = review.BlockingIssue;
            }

            if (review.Issue is not null)
            {
                issues.Add(new(mod, review.Issue));
            }
            else if (review.File is { } file && file.Id > mod.ModIoFileId.Value &&
                     !IsEarlierNumericVersion(file.Version, mod.Version))
            {
                updates.Add(new(mod, file));
            }
        }

        return new(updates.AsReadOnly(), issues.AsReadOnly());
    }

    private static async Task<ModFileReview> ReadReviewAsync(long modId,
        Func<long, CancellationToken, Task<ModIoMod>> getModAsync, CancellationToken cancellationToken)
    {
        try
        {
            var remote = await getModAsync(modId, cancellationToken).ConfigureAwait(false);
            return GetLiveFile(modId, remote);
        }
        catch (HttpRequestException exception)
        {
            return new(null, RequestIssue(exception.StatusCode),
                StopsRequests: exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests);
        }
    }

    private static ModFileReview GetLiveFile(long modId, ModIoMod mod)
    {
        if (mod.Id != modId)
        {
            return new(null, "mod.io returned a different mod than Molly requested.");
        }

        if (mod.LatestFileId is not > 0)
        {
            return new(null, "This mod has no published Windows file on mod.io.");
        }

        // The catalog result has no filename or size. Resolving the selected ID supplies both.
        return new(new ModIoFile(mod.LatestFileId.Value, mod.Name, mod.Version, null), null);
    }

    private static bool IsEarlierNumericVersion(string? liveVersion, string? installedVersion)
    {
        var live = ParseNumericVersion(liveVersion);
        var installed = ParseNumericVersion(installedVersion);
        return live is not null && installed is not null && live < installed;
    }

    private static Version? ParseNumericVersion(string? text)
    {
        if (!Version.TryParse(text?.Trim().TrimStart('v', 'V'), out var version))
        {
            return null;
        }

        return new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
    }

    private static string RequestIssue(HttpStatusCode? statusCode) => statusCode switch
    {
        HttpStatusCode.Unauthorized => "mod.io rejected the credential. Check your mod.io settings.",
        HttpStatusCode.Forbidden => "mod.io denied access to this mod.",
        HttpStatusCode.NotFound => "This mod is no longer available on mod.io.",
        HttpStatusCode.TooManyRequests => "mod.io is rate limiting update checks. Try again later.",
        _ => "Molly could not check this mod on mod.io. Try again later.",
    };

    private readonly record struct ModFileReview(ModIoFile? File, string? Issue, bool StopsRequests = false)
    {
        public string? BlockingIssue => StopsRequests ? Issue : null;
    }
}
