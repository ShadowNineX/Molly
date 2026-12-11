using System.Net;
using System.Text.Json;
using Molly.Core.ModIo;
using Molly.Core.Profiles;

namespace Molly.Presentation;

public sealed partial class MainPageViewModel
{
    private readonly Dictionary<long, string?> _legacyModSummaries = [];
    private readonly SemaphoreSlim _profileArtwork = new(1, 1);

    internal string? GetProfileModSummary(ProfileMod mod) =>
        mod.Summary ?? (mod.ModIoId is long id ? _legacyModSummaries.GetValueOrDefault(id) : null);

    internal async Task LoadMissingProfileModSummariesAsync()
    {
        if (!HasApiKey && !HasOAuthToken) return;

        var pending = ProfileMods.Where(mod => mod is { ModIoId: > 0, Summary: null })
            .Where(mod => _legacyModSummaries.TryAdd(mod.ModIoId!.Value, null))
            .ToArray();
        if (pending.Length == 0) return;

        try
        {
            using var client = await OpenModIoClientAsync();
            foreach (var mod in pending)
            {
                try
                {
                    var remote = await client.GetModAsync(mod.ModIoId!.Value);
                    _legacyModSummaries[remote.Id] = remote.Summary;
                    // A late metadata response must not recreate artwork after a profile was deleted.
                    await _profileArtwork.WaitAsync();
                    try
                    {
                        if (ProfileMods.Contains(mod)) await client.CacheThumbnailAsync(remote, mod.ArchivePath);
                    }
                    finally
                    {
                        _profileArtwork.Release();
                    }
                }
                catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException)
                {
                    // Description and artwork are optional for an existing profile entry.
                }
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // Credentials may be removed or unavailable while a profile is open.
        }

        Notify(nameof(ProfileMods));
    }

    private async Task<ModProfile> RefreshApprovalCategoriesAsync(ModProfile profile)
    {
        var enabled = profile.Mods.Where(mod => mod.Enabled).ToArray();
        if (enabled.Length == 0 || enabled.Any(mod => mod is not { ModIoId: > 0, ModIoFileId: > 0 }) ||
            (!HasApiKey && !HasOAuthToken)) return profile;

        Status = "Checking mod.io approval categories…";
        using var client = await OpenModIoClientAsync();
        var categories = new Dictionary<long, ModIoApprovalCategory?>();
        foreach (var id in enabled.OrderBy(mod => mod.ApprovalCategory is null or ModIoApprovalCategory.Verified)
            .Select(mod => mod.ModIoId!.Value).Distinct())
        {
            try
            {
                categories[id] = (await client.GetModAsync(id)).ApprovalCategory;
            }
            catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException)
            {
                categories[id] = null;
            }

            if (categories[id] != ModIoApprovalCategory.Verified) break;
        }

        return profile with
        {
            Mods = profile.Mods.Select(mod => mod.Enabled && mod.ModIoId is long id && categories.TryGetValue(id, out var category)
                ? mod with { ApprovalCategory = category } : mod).ToList()
        };
    }

    internal Task DownloadCatalogModAsync(long modId, long? fileId, Action<long?> onFailure) => RunAsync(async () =>
    {
        using var client = await OpenModIoClientAsync();
        Status = "Resolving mod version…";
        try
        {
            var selection = await client.ResolveAsync(modId, fileId);
            fileId = selection.File.Id;
            await AddSelectionAsync(client, selection, savePendingDownload: true, onFailure: () => onFailure(selection.File.Id));
        }
        catch (ModIoException exception) when (exception.StatusCode == HttpStatusCode.TooManyRequests)
        {
            onFailure(fileId);
            throw;
        }
    });

    public async Task<ModIoCatalogPage> FetchCatalogPageAsync(string query, ModIoCatalogSort sort,
        ModIoApprovalCategory category, int offset, CancellationToken cancellationToken,
        IProgress<TimeSpan>? rateLimitProgress = null)
    {
        using var client = await OpenModIoClientAsync(rateLimitProgress);
        return await client.BrowseAsync(query, sort, category, offset, cancellationToken);
    }

    public async Task<ModIoCatalogPage> ConnectCatalogWithApiKeyAsync(string key, string query,
        ModIoCatalogSort sort, ModIoApprovalCategory category, CancellationToken cancellationToken)
    {
        using var client = new ModIoClient(new ModIoCredential(ModIoCredentialKind.ApiKey, key));
        var page = await client.BrowseAsync(query, sort, category, cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await SaveCredentialAsync(ModIoCredentialKind.ApiKey, key, cancellationToken);
        return page;
    }
}
