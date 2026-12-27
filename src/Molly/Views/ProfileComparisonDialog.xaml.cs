using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Molly.Core.Profiles;
using Molly.Presentation;

namespace Molly.Views;

public sealed partial class ProfileComparisonDialog : ContentDialog
{
    private IReadOnlyList<ProfileModComparison> _rows = [];
    private bool _initializing = true;

    internal ProfileComparisonDialog(IReadOnlyList<SavedModProfile> profiles, Guid activeId, XamlRoot root)
    {
        InitializeComponent();
        XamlRoot = root;
        LeftProfile.ItemsSource = profiles;
        RightProfile.ItemsSource = profiles;
        LeftProfile.SelectedItem = profiles.Single(profile => profile.Id == activeId);
        RightProfile.SelectedItem = profiles.First(profile => profile.Id != activeId);
        Filter.SelectedIndex = (int)ProfileComparisonFilter.Differences;
        _initializing = false;
        Compare();
        SizeToWindow();
        Opened += (_, _) => root.Changed += OnRootChanged;
        Closed += (_, _) => root.Changed -= OnRootChanged;
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => SizeToWindow();

    private void SizeToWindow()
    {
        Layout.Width = Math.Clamp(XamlRoot.Size.Width - 76, 240, 784);
        Layout.Height = Math.Clamp(XamlRoot.Size.Height - 220, 210, 510);
    }

    // Keep the profile pickers aligned with the two values below each mod.
    private void OnComparisonSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var grid = (Grid)sender;
        if (grid.Children is not [StackPanel mod, FrameworkElement left, FrameworkElement right]) return;

        bool compact = Layout.Width < 560;
        grid.ColumnDefinitions[0].Width = compact ? new GridLength(0) : new GridLength(2, GridUnitType.Star);
        grid.RowSpacing = compact ? 6 : 0;
        grid.ColumnSpacing = compact ? 6 : 12;
        Grid.SetColumnSpan(mod, compact ? 3 : 1);
        Grid.SetRow(left, compact ? 1 : 0);
        Grid.SetRow(right, compact ? 1 : 0);
        if (mod == ModHeader)
        {
            ModHeading.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            LeftProfile.MinHeight = RightProfile.MinHeight = compact ? 50 : 32;
        }
    }

    private void OnProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || sender is not ComboBox { SelectedItem: SavedModProfile selected } picker) return;
        var other = picker == LeftProfile ? RightProfile : LeftProfile;
        if (other.SelectedItem is SavedModProfile current && current.Id == selected.Id)
        {
            // Choosing the opposite column's profile swaps the pair without switching the active profile.
            _initializing = true;
            other.SelectedItem = e.RemovedItems.FirstOrDefault() ??
                picker.Items.OfType<SavedModProfile>().First(profile => profile.Id != selected.Id);
            _initializing = false;
        }
        Compare();
    }

    private void Compare()
    {
        if (LeftProfile.SelectedItem is not SavedModProfile left || RightProfile.SelectedItem is not SavedModProfile right) return;
        _rows = left.CompareWith(right);
        ToolTipService.SetToolTip(LeftProfile, left.Name);
        ToolTipService.SetToolTip(RightProfile, right.Name);
        int leftOnly = _rows.Count(row => row.Right is null);
        int rightOnly = _rows.Count(row => row.Left is null);
        int shared = _rows.Count - leftOnly - rightOnly;
        LeftCount.Text = CountLabel(left.Mods.Count, rightOnly);
        RightCount.Text = CountLabel(right.Mods.Count, leftOnly);
        Differences.Content = $"Differences ({_rows.Count(row => row.IsDifferent)})";
        LeftOnly.Content = $"Only in {left.Name} ({leftOnly})";
        RightOnly.Content = $"Only in {right.Name} ({rightOnly})";
        Shared.Content = $"In both ({shared})";
        AllMods.Content = $"All mods ({_rows.Count})";
        RefreshResults();
    }

    private static string CountLabel(int installed, int missing) =>
        $"{installed} {(installed == 1 ? "mod" : "mods")} · {missing} missing";

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => RefreshResults();
    private void OnFilterChanged(object sender, SelectionChangedEventArgs e) => RefreshResults();

    private void RefreshResults()
    {
        if (_initializing || Filter.SelectedIndex < 0) return;
        var filter = (ProfileComparisonFilter)Filter.SelectedIndex;
        var visible = _rows.FilterBy(filter, Search.Text).OrderBy(row => row.Left?.Name ?? row.Right!.Name,
            StringComparer.CurrentCultureIgnoreCase).Select(row => new ProfileComparisonRow(row)).ToArray();
        Results.ItemsSource = visible;
        MatchCount.Text = $"{visible.Length} of {_rows.Count} {(_rows.Count == 1 ? "mod" : "mods")} shown";
        EmptyMessage.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyMessage.Text = (_rows.Count, string.IsNullOrWhiteSpace(Search.Text), filter) switch
        {
            (0, _, _) => "Both profiles are empty.",
            (_, false, _) => "No mods match this search and filter.",
            (_, _, ProfileComparisonFilter.Differences) => "Both profiles have the same mods, versions and enabled states.",
            (_, _, ProfileComparisonFilter.Shared) => "These profiles have no mods in common.",
            _ => "No mods are unique to this profile."
        };
    }
}
