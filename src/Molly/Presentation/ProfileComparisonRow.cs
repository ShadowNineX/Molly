using Microsoft.UI.Xaml;
using Molly.Core.ModIo;
using Molly.Core.Profiles;

namespace Molly.Presentation;

public sealed class ProfileComparisonRow(ProfileModComparison pair)
{
    public string Name { get; } = (pair.Left ?? pair.Right!).Name;
    public string? AlternateName { get; } = pair.InBoth && pair.Left!.Name != pair.Right!.Name ? pair.Right.Name : null;
    public Visibility AlternateVisibility => AlternateName is null ? Visibility.Collapsed : Visibility.Visible;

    public ModIoApprovalCategory ApprovalCategory { get; } = SavedCategory(pair);
    private static ModIoApprovalCategory SavedCategory(ProfileModComparison pair)
    {
        var left = pair.Left?.ApprovalCategory;
        var right = pair.Right?.ApprovalCategory;
        if (left.HasValue && right.HasValue && left != right) return default;
        return (left ?? right).GetValueOrDefault();
    }

    public string Difference { get; } = (pair.InBoth, pair.VersionDiffers, pair.EnabledDiffers) switch
    {
        (false, _, _) => (pair.Left ?? pair.Right!).ModIoId is null ? "Local archive" : string.Empty,
        (_, true, true) => "Different version and state",
        (_, true, false) => "Different version",
        (_, false, true) => "Different enabled state",
        _ => "In both"
    };

    public ComparisonCell Left { get; } = new(pair.Left, pair.VersionDiffers);
    public ComparisonCell Right { get; } = new(pair.Right, pair.VersionDiffers);
    public override string ToString() => $"{Name}, {Left.State}, {Right.State}";
}

public sealed class ComparisonCell(ProfileMod? mod, bool showFileId)
{
    public string State => mod is null ? "Missing" : mod.Enabled ? "Enabled" : "Disabled";
    public Visibility MissingVisibility => mod is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PresentVisibility => mod is null ? Visibility.Collapsed : Visibility.Visible;
    public string Version { get; } = DescribeVersion(mod, showFileId);
    public Visibility VersionVisibility => Version.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    private static string DescribeVersion(ProfileMod? mod, bool showFileId)
    {
        if (mod is null) return string.Empty;
        var version = string.IsNullOrWhiteSpace(mod.Version) ? null : mod.Version.Trim();
        if (mod.ModIoFileId is long fileId && (showFileId || version is null))
            return version is null ? $"File #{fileId}" : $"{version} · #{fileId}";
        return version ?? (mod.ModIoId is > 0 ? "Version unknown" : string.Empty);
    }
}
