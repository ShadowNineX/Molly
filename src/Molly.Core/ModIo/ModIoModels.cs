using System.Net;

namespace Molly.Core.ModIo;

public sealed record ModIoMod(
    long Id,
    string Name,
    string Slug,
    string Summary,
    string ProfileUrl,
    long? LatestFileId,
    string? Version)
{
    internal string? ThumbnailUrl { get; init; }
}

public sealed record ModIoFile(long Id, string Name, string? Version, long? Size);

public sealed record ModIoResolvedMod(ModIoMod Mod, ModIoFile File, IReadOnlyList<long> DependencyIds);

public sealed class ModIoException(string message, HttpStatusCode? statusCode = null)
    : HttpRequestException(message, null, statusCode)
{
}
