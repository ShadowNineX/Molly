namespace Molly.Core.ModIo;

// Relative paths only. Authentication is added later, outside cache keys.
internal readonly record struct ModIoQuery(string Path)
{
    public static ModIoQuery Mods { get; } =
        new(FormattableString.Invariant($"games/{ModIoClient.DeepRockGalacticGameId}/mods"));

    public ModIoQuery With(string name, string? value) =>
        string.IsNullOrEmpty(value) ? this : Append(name + "=" + Uri.EscapeDataString(value));

    public ModIoQuery Page(int limit, int? offset = null) =>
        Append(offset.HasValue
            ? FormattableString.Invariant($"_limit={limit}&_offset={offset}")
            : FormattableString.Invariant($"_limit={limit}"));

    private ModIoQuery Append(string parameters) => new(Path + (Path.Contains('?') ? '&' : '?') + parameters);
}
