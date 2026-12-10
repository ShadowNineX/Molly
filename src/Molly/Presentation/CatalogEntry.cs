using Microsoft.UI.Xaml;
using Molly.Core.ModIo;

namespace Molly.Presentation;

public sealed record CatalogEntry(ModIoMod Remote)
{
    public string Name => Remote.Name;
    public string Summary => Remote.Summary;
    public Uri ProfileUrl => new(Remote.ProfileUrl);
    public Uri? ThumbnailUri => Remote.ThumbnailUri;
    public string Description => Remote.Description ?? Remote.Summary;
    public string? Author => Remote.Author;
    public string? Byline => Author is { Length: > 0 } author ? $"By {author}" : null;
    public Visibility BylineVisibility => Byline is null ? Visibility.Collapsed : Visibility.Visible;
    public string? ApprovalLabel => Remote.ApprovalCategory?.ToString();
    public Visibility ApprovalVisibility => Remote.ApprovalCategory is null ? Visibility.Collapsed : Visibility.Visible;

    public override string ToString() => Name;
}
