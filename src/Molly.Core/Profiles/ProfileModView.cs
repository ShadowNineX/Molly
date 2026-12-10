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
    public static ProfileMod[] Select(IEnumerable<ProfileMod> mods, string query, ProfileModSort sort)
    {
        query = query.Trim();
        var matches = query.Length == 0 ? mods : mods.Where(mod =>
            mod.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase));

        return (sort switch
        {
            ProfileModSort.NameAscending => matches.OrderBy(mod => mod.Name, StringComparer.CurrentCultureIgnoreCase),
            ProfileModSort.NameDescending => matches.OrderByDescending(mod => mod.Name, StringComparer.CurrentCultureIgnoreCase),
            ProfileModSort.EnabledFirst => matches.OrderByDescending(mod => mod.Enabled),
            _ => matches,
        }).ToArray();
    }
}
