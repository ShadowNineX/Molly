using System.Text.Json.Serialization;

namespace Molly.Core.ModIo;

internal sealed class ModIoPage<T>
{
    public T[]? Data { get; init; }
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
}

internal sealed class ModIoLogo
{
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
    public ModIoPlatform[]? Platforms { get; init; }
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
