using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Molly.Core.ModIo;
using Windows.UI;

namespace Molly.Views;

public sealed class ApprovalBadge : UserControl
{
    private readonly TextBlock _label = new() { FontSize = 12, FontWeight = FontWeights.SemiBold };
    private readonly Border _background = new() { Padding = new Thickness(7, 1, 7, 1), CornerRadius = new CornerRadius(5) };

    public ApprovalBadge()
    {
        _background.Child = _label;
        Content = _background;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;
        Visibility = Visibility.Collapsed;
    }

    public ModIoApprovalCategory Category
    {
        get;
        set
        {
            field = value;
            string? resource = value switch
            {
                ModIoApprovalCategory.Verified => "MollyVerifiedBrush",
                ModIoApprovalCategory.Approved => "MollyApprovedBrush",
                ModIoApprovalCategory.Sandbox => "MollySandboxBrush",
                _ => null
            };
            Visibility = resource is null ? Visibility.Collapsed : Visibility.Visible;
            if (resource is null) return;

            var brush = (SolidColorBrush)Application.Current.Resources[resource];
            _label.Text = value.ToString();
            _label.Foreground = brush;
            var color = brush.Color;
            _background.Background = new SolidColorBrush(Color.FromArgb(30, color.R, color.G, color.B));
        }
    }
}
