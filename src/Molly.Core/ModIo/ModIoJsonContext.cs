using System.Text.Json.Serialization;

namespace Molly.Core.ModIo;

internal sealed class ModIoPage<T>
{
    public T[]? Data { get; init; }
    public int? ResultOffset { get; init; }
    public int? ResultCount { get; init; }
    public int? ResultLimit { get; init; }
    public int? ResultTotal { get; init; }
}

internal sealed class ModIoModResponse
{
    public long Id { get; init; }
    public string Name { get; init; } = "";
    public string NameId { get; init; } = "";
    public string Summary { get; init; } = "";
    public string? DescriptionPlaintext { get; init; }
    public ModIoUser? SubmittedBy { get; init; }
    public long? DateUpdated { get; init; }
    public ModIoStats? Stats { get; init; }
    public ModIoTag?[]? Tags { get; init; }
    public ModIoFileResponse? Modfile { get; init; }
    public ModIoLogo? Logo { get; init; }
    public ModIoMedia? Media { get; init; }
    public ModIoLivePlatform?[]? Platforms { get; init; }
}

internal sealed class ModIoTag
{
    public string? Name { get; init; }
}

internal sealed class ModIoUser
{
    public string? Username { get; init; }
}

internal sealed class ModIoStats
{
    public long? DownloadsTotal { get; init; }
    public int? PopularityRankPosition { get; init; }
    public int? RatingsTotal { get; init; }
    public int? RatingsPercentagePositive { get; init; }
}

internal sealed class ModIoLogo
{
    [JsonPropertyName("thumb_320x180")]
    public string? Thumbnail { get; init; }
}

internal sealed class ModIoMedia
{
    public ModIoMediaImage?[]? Images { get; init; }
    public string?[]? Youtube { get; init; }
    public string?[]? Sketchfab { get; init; }
}

internal sealed class ModIoMediaImage
{
    public string? Original { get; init; }
    [JsonPropertyName("thumb_1280x720")]
    public string? Preview { get; init; }
    [JsonPropertyName("thumb_320x180")]
    public string? Thumbnail { get; init; }
}

internal sealed class ModIoFileResponse
{
    public long Id { get; init; }
    public long ModId { get; init; }
    public string? Filename { get; init; }
    public string? Version { get; init; }
    public long? Filesize { get; init; }
    public ModIoFileHash? Filehash { get; init; }
    public ModIoDownload? Download { get; init; }
    public ModIoPlatform?[]? Platforms { get; init; }
}

internal sealed class ModIoFileHash
{
    public string? Md5 { get; init; }
}

internal sealed class ModIoDownload
{
    public string? BinaryUrl { get; init; }
}

internal sealed class ModIoPlatform
{
    public string Platform { get; init; } = "";
    public int Status { get; init; }
}

internal sealed class ModIoLivePlatform
{
    public string? Platform { get; init; }
    public long ModfileLive { get; init; }
}

internal sealed class ModIoDependencyResponse
{
    public long ModId { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ModIoPage<ModIoModResponse>))]
[JsonSerializable(typeof(ModIoPage<ModIoFileResponse>))]
[JsonSerializable(typeof(ModIoPage<ModIoDependencyResponse>))]
[JsonSerializable(typeof(ModIoModResponse))]
[JsonSerializable(typeof(ModIoFileResponse))]
internal sealed partial class ModIoJsonContext : JsonSerializerContext
{
}
