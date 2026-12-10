using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Molly.Core.ModIo;

namespace Molly.Views;

public sealed partial class ModsView
{
    private async void ReviewModUpdates(object sender, RoutedEventArgs e)
    {
        await _owner!.RunAsync(async () =>
        {
            var review = await ViewModel.CheckModUpdatesAsync();
            if (review.Updates.Count == 0 && review.Issues.Count == 0) return;

            var selected = await ChooseModUpdatesAsync(review);
            if (selected.Count == 0) return;

            var failures = await ViewModel.UpdateModsAsync(selected);
            if (failures.Count == 0) return;

            var report = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Some mod updates could not finish",
                Content = ScrollDialogContent(string.Join(Environment.NewLine, failures)),
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close,
            };
            await report.ShowAsync();
        }, "Molly could not check for mod updates. Check your mod.io credentials and try again.");
    }

    private async Task<IReadOnlyList<ModIoUpdateCandidate>> ChooseModUpdatesAsync(ModIoUpdateReviewResult review)
    {
        var rows = new StackPanel { Spacing = 6 };
        var content = new StackPanel { Spacing = 10 };
        var choices = new List<(CheckBox Box, ModIoUpdateCandidate Update)>();
        var selectAll = new Button { Content = "Select all updates" };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Review mod updates",
            PrimaryButtonText = review.Updates.Count > 0 ? "Update selected" : string.Empty,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
        };

        if (review.Updates.Count > 0)
        {
            selectAll.Click += (_, _) =>
            {
                bool selected = choices.Any(choice => choice.Box.IsChecked != true);
                foreach (var choice in choices) choice.Box.IsChecked = selected;
            };
            content.Children.Add(selectAll);

            foreach (var update in review.Updates)
            {
                var current = FormatModVersion(update.Mod.Version, update.Mod.ModIoFileId);
                var available = FormatModVersion(update.File.Version, update.File.Id);
                var selection = new CheckBox
                {
                    Content = new TextBlock { Text = $"{update.Mod.Name}\n{current} → {available}", TextWrapping = TextWrapping.Wrap },
                };
                selection.Checked += (_, _) => RefreshSelection();
                selection.Unchecked += (_, _) => RefreshSelection();
                choices.Add((selection, update));
                rows.Children.Add(selection);
            }
        }

        foreach (var issue in review.Issues)
        {
            rows.Children.Add(new TextBlock { Text = $"{issue.Mod.Name}\n{issue.Message}", TextWrapping = TextWrapping.Wrap });
        }

        content.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 350 });
        dialog.Content = content;
        return await dialog.ShowAsync() == ContentDialogResult.Primary
            ? choices.Where(choice => choice.Box.IsChecked == true).Select(choice => choice.Update).ToArray()
            : [];

        void RefreshSelection()
        {
            dialog.IsPrimaryButtonEnabled = choices.Any(choice => choice.Box.IsChecked == true);
            selectAll.Content = choices.All(choice => choice.Box.IsChecked == true) ? "Clear selection" : "Select all updates";
        }
    }

    private static string FormatModVersion(string? version, long? id) =>
        string.IsNullOrWhiteSpace(version) ? $"File {id}" : version;

    private static ScrollViewer ScrollDialogContent(string text) => new()
    {
        Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
        MaxHeight = 350,
    };
}
