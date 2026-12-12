using Microsoft.UI.Xaml;
using Molly.Core.ModIo;
using Molly.Core.Profiles;

namespace Molly.Presentation;

public sealed record ProfileModRow(ProfileMod Mod, bool CanRetryDownload, string? Summary, string? Requirements,
    ModIoApprovalCategory ApprovalCategory)
{
    public Uri? ThumbnailUri { get; } =
        Mod.ModIoId is not null && ModIoArchiveCache.FindThumbnail(Mod.ArchivePath) is { } path &&
        Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile ? uri : null;
    public string VersionLabel => string.IsNullOrWhiteSpace(Mod.Version)
        ? Mod.SourceLabel
        : $"{Mod.SourceLabel} · {Mod.Version}";
    public Visibility SummaryVisibility => ShowWhen(Summary);
    public Visibility RequirementsVisibility => ShowWhen(Requirements);
    public Visibility RetryVisibility => CanRetryDownload ? Visibility.Visible : Visibility.Collapsed;
    public string RetryLabel => $"Retry download for {Mod.Name}";
    public string ActionsLabel => $"Actions for {Mod.Name}";
    public string RemoveLabel => $"Remove {Mod.Name} from profile";
    public override string ToString() => Mod.Name;

    private static Visibility ShowWhen(string? text) =>
        string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
}
