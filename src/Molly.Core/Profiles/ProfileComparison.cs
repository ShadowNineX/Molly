namespace Molly.Core.Profiles;

public enum ProfileComparisonFilter { Differences, LeftOnly, RightOnly, Shared, All }

public sealed record ProfileModComparison(ProfileMod? Left, ProfileMod? Right)
{
    public bool InBoth => Left is not null && Right is not null;
    public bool EnabledDiffers => Left is { } left && Right is { } right && left.Enabled != right.Enabled;
    public bool VersionDiffers => Left is { } left && Right is { } right && !SameVersion(left, right);
    public bool IsDifferent => !InBoth || EnabledDiffers || VersionDiffers;

    internal static bool SameVersion(ProfileMod left, ProfileMod right) =>
        left.ModIoFileId.HasValue || right.ModIoFileId.HasValue
            ? left.ModIoFileId == right.ModIoFileId
            : string.Equals(left.Version?.Trim(), right.Version?.Trim(), StringComparison.OrdinalIgnoreCase);

    public bool Matches(ProfileComparisonFilter filter) => filter switch
    {
        ProfileComparisonFilter.Differences => IsDifferent,
        ProfileComparisonFilter.LeftOnly => Right is null,
        ProfileComparisonFilter.RightOnly => Left is null,
        ProfileComparisonFilter.Shared => InBoth,
        ProfileComparisonFilter.All => true,
        _ => throw new ArgumentOutOfRangeException(nameof(filter))
    };
}

public static class ProfileComparison
{
    // A copy has a new row GUID. Identify mod.io mods by mod ID and local imports by
    // their content hash, falling back to the full archive path for older imports.
    private static string Identity(ProfileMod mod) => mod.ModIoId is > 0
        ? $"modio:{mod.ModIoId}"
        : ProfileExchange.LocalArchiveHash(mod.ArchivePath) is { } hash
            ? "local:" + hash : "path:" + mod.ArchivePath;

    public static IReadOnlyList<ProfileModComparison> CompareWith(this SavedModProfile left, SavedModProfile right)
    {
        var rows = left.Mods.Select(mod => new ProfileModComparison(mod, null)).ToList();
        var candidates = right.Mods.ToLookup(Identity, StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<Guid>();

        // Reserve exact matches first so repeated entries in older profiles cannot
        // steal each other's pin or report a difference just because they moved.
        Pair((a, b) => a.Enabled == b.Enabled && ProfileModComparison.SameVersion(a, b));
        Pair(ProfileModComparison.SameVersion);
        Pair((_, _) => true);
        foreach (var mod in right.Mods)
            if (!used.Contains(mod.Id)) rows.Add(new(null, mod));

        return rows.AsReadOnly();

        void Pair(Func<ProfileMod, ProfileMod, bool> matches)
        {
            for (int i = 0; i < left.Mods.Count; i++)
            {
                if (rows[i].Right is not null) continue;
                var mod = left.Mods[i];
                var match = candidates[Identity(mod)].FirstOrDefault(other => !used.Contains(other.Id) && matches(mod, other));
                if (match is null) continue;
                used.Add(match.Id);
                rows[i] = new(mod, match);
            }
        }
    }

    public static IEnumerable<ProfileModComparison> FilterBy(this IEnumerable<ProfileModComparison> rows,
        ProfileComparisonFilter filter, string search)
    {
        var term = search.Trim();
        return rows.Where(row => row.Matches(filter) && (term.Length == 0 ||
            row.Left?.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase) == true ||
            row.Right?.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase) == true));
    }
}
