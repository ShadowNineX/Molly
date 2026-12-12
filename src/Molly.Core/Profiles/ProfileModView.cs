namespace Molly.Core.Profiles;

public enum ProfileModSort
{
    LoadOrder,
    NameAscending,
    NameDescending,
    EnabledFirst,
}

public static class ProfileModView
{
    public static ProfileMod[] Select(IEnumerable<ProfileMod> mods, string query, ProfileModSort sort) =>
        mods.MatchingName(query).SortBy(sort).ToArray();

    public static IEnumerable<ProfileMod> MatchingName(this IEnumerable<ProfileMod> mods, string query)
    {
        query = query.Trim();
        return query.Length == 0 ? mods : mods.Where(mod =>
            mod.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase));
    }

    public static IEnumerable<ProfileMod> SortBy(this IEnumerable<ProfileMod> mods, ProfileModSort sort) =>
        sort switch
        {
            ProfileModSort.NameAscending => mods.OrderBy(mod => mod.Name, StringComparer.CurrentCultureIgnoreCase),
            ProfileModSort.NameDescending => mods.OrderByDescending(mod => mod.Name, StringComparer.CurrentCultureIgnoreCase),
            ProfileModSort.EnabledFirst => mods.OrderByDescending(mod => mod.Enabled),
            _ => mods,
        };
}
