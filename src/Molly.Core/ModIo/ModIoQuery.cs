using System.Globalization;

namespace Molly.Core.ModIo;

// Relative paths only. Authentication is added later, outside cache keys.
internal readonly record struct ModIoQuery(string Path)
{
    public static ModIoQuery Mods { get; } =
        new(FormattableString.Invariant($"games/{ModIoClient.DeepRockGalacticGameId}/mods"));

    public static ModRoute Mod(long id) => new(id);

    public ModIoQuery WithIds(IEnumerable<long> ids) =>
        With("id-in", string.Join(',', ids.Select(id => id.ToString(CultureInfo.InvariantCulture))));

    internal readonly record struct ModRoute(long Id)
    {
        public ModIoQuery Details { get; } = new(Mods.Path + "/" + Id.ToString(CultureInfo.InvariantCulture));
        public ModIoQuery Files => new(Details.Path + "/files");
        public ModIoQuery File(long id) => new(Files.Path + "/" + id.ToString(CultureInfo.InvariantCulture));
        public ModIoQuery Download(long id) => new(File(id).Path + "/download");
        public ModIoQuery Dependencies => new(Details.Path + "/dependencies");
    }

    public ModIoQuery With(string name, string? value) =>
        string.IsNullOrEmpty(value) ? this : Append(name + "=" + Uri.EscapeDataString(value));

    public ModIoQuery Page(int limit, int? offset = null) =>
        Append(offset.HasValue
            ? FormattableString.Invariant($"_limit={limit}&_offset={offset}")
            : FormattableString.Invariant($"_limit={limit}"));

    private ModIoQuery Append(string parameters) => new(Path + (Path.Contains('?') ? '&' : '?') + parameters);
}
