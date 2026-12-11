using Molly.Core.ModIo;

namespace Molly.Core.Profiles;

public sealed record ProfileMod(
    Guid Id,
    string Name,
    string ArchivePath,
    bool Enabled = true,
    long? ModIoId = null,
    long? ModIoFileId = null,
    string? Version = null,
    string? ModIoUrl = null,
    long[]? RequiredModIoIds = null,
    ModIoApprovalCategory? ApprovalCategory = null)
{
    public string? Summary { get; init; }
    public string SourceLabel => ModIoId.HasValue ? "mod.io" : "Local archive";

    internal ProfileMod CopyForProfile() => this with
    {
        Id = Guid.NewGuid(),
        RequiredModIoIds = RequiredModIoIds?.ToArray(),
    };
}
