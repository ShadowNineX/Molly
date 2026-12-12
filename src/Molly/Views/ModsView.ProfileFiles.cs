using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using Molly.Core.ModIo;
using Molly.Core.Profiles;
using Molly.Presentation;

namespace Molly.Views;

public sealed partial class ModsView
{
    private async void ImportProfileFile(object sender, RoutedEventArgs e) =>
        await ImportSharedFileAsync("Import a Molly profile", ".json",
            "Molly could not import this profile. Choose a Molly profile JSON file.", async input =>
            {
                var profile = await ProfileExchange.ReadAsync(input);
                var local = await PickLocalArchivesAsync(profile.Mods.Select(mod => (mod.ArchiveFileName, mod.ArchiveSha256)));
                if (local is not null) await ViewModel.ImportProfileAsync(profile, local);
            });

    private async void ImportModListFile(object sender, RoutedEventArgs e) =>
        await ImportSharedFileAsync("Import a mod list into this profile", ".txt",
            "Molly could not import this mod list. Check the file and your mod.io connection.", async input =>
            {
                var list = await ModListExchange.ReadAsync(input);
                var local = await PickLocalArchivesAsync(list.Select(mod => (mod.ArchiveFileName, mod.ArchiveSha256)));
                if (local is not null) await ViewModel.ImportModListAsync(list, local);
            });

    private Task ImportSharedFileAsync(string title, string extension, string error, Func<Stream, Task> import)
    {
        return _owner!.RunAsync(async () =>
        {
            var picker = MainPage.CreatePicker(title, extension);
            if (await picker.PickSingleFileAsync() is not { } chosen) return;

            try
            {
                await using var input = File.OpenRead(chosen.Path);
                await import(input);
            }
            catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
            {
                _owner.ViewError = exception.Message;
            }
        }, error);
    }

    private async void ExportProfileFile(object sender, RoutedEventArgs e) =>
        await ExportSharedFileAsync("Export this Molly profile", "Molly profile", ".json", ViewModel.ExportProfileAsync);

    private async void ExportModListFile(object sender, RoutedEventArgs e) =>
        await ExportSharedFileAsync("Export this mod list", "Mod list", ".txt", ViewModel.ExportModListAsync);

    private async Task ExportSharedFileAsync(string title, string fileType, string extension, Func<string, Task> export)
    {
        await _owner!.RunAsync(async () =>
        {
            var owner = App.MainWindow ?? throw new InvalidOperationException("The Molly window is unavailable.");
            var invalid = Path.GetInvalidFileNameChars().ToHashSet();
            var name = new string(ViewModel.ActiveProfileName.Select(character => invalid.Contains(character) ? '-' : character).ToArray())
                .TrimEnd('.', ' ');
            var picker = new FileSavePicker(owner.AppWindow.Id)
            {
                Title = title,
                SuggestedFileName = name.Length == 0 ? "Molly" : name,
            };
            picker.FileTypeChoices.Add(fileType, new List<string> { extension });
            if (await picker.PickSaveFileAsync() is { } result) await export(result.Path);
        }, "Molly could not export the file. Choose a writable location.");
    }

    private static async Task<Dictionary<int, string>?> PickLocalArchivesAsync(IEnumerable<(string? Name, string? Hash)> entries)
    {
        var files = new Dictionary<int, string>();
        int index = 0;
        foreach (var (name, hash) in entries)
        {
            if (name is not null && (MainPageViewModel.FindSharedLocalArchive(name, hash) is not { } cached ||
                !await Task.Run(() => ModIoArchiveCache.IsUsable(cached))))
            {
                var picker = MainPage.CreatePicker($"Locate {name}", Path.GetExtension(name));
                if (await picker.PickSingleFileAsync() is not { } chosen) return null;

                files.Add(index, chosen.Path);
            }

            index++;
        }

        return files;
    }
}
