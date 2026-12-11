using Microsoft.UI.Xaml;
using Molly.Core.Profiles;

namespace Molly.Presentation;

public sealed record ProfileModRow(ProfileMod Mod, bool CanRetryDownload)
{
    public Visibility RetryVisibility => CanRetryDownload ? Visibility.Visible : Visibility.Collapsed;
    public string RetryLabel => $"Retry download for {Mod.Name}";
    public override string ToString() => Mod.Name;
}
