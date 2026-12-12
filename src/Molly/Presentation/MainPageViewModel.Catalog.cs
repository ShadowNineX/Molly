using System.Net;
using System.Text.Json;
using Molly.Core.ModIo;
using Molly.Core.Profiles;

namespace Molly.Presentation;

public sealed partial class MainPageViewModel
{
    private readonly Dictionary<long, (string? Summary, ModIoApprovalCategory? Category)?> _profileMetadata = [];
    private readonly SemaphoreSlim _profileArtwork = new(1, 1);
    private HashSet<long> _profileModIds = [];

    internal bool IsInActiveProfile(long modId) => _profileModIds.Contains(modId);

    internal ProfileModRow CreateModRow(ProfileMod mod, string? requirements)
    {
        var metadata = mod.ModIoId is long id ? _profileMetadata.GetValueOrDefault(id) : null;
        var category = mod.ModIoId is > 0 ? mod.ApprovalCategory ?? metadata?.Category : null;
        return new(mod, CanRetryModDownload(mod), mod.Summary ?? metadata?.Summary, requirements, category.GetValueOrDefault());
    }

    internal async Task LoadMissingProfileMetadataAsync()
    {
        if (!HasApiKey && !HasOAuthToken) return;

        var pending = ProfileMods.Where(mod => mod.ModIoId is > 0 && (mod.Summary is null || mod.ApprovalCategory is null))
            .Where(mod => _profileMetadata.TryAdd(mod.ModIoId!.Value, null))
            .ToArray();
        if (pending.Length == 0) return;

        try
        {
            using var client = await OpenModIoClientAsync();
            var lookup = client.CreateBatchLookup(pending.Select(mod => mod.ModIoId!.Value));
            foreach (var mod in pending)
            {
                try
                {
                    var remote = await lookup(mod.ModIoId!.Value, CancellationToken.None);
                    _profileMetadata[remote.Id] = (remote.Summary, remote.ApprovalCategory);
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
                catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests)
                {
                    break;
                }
                catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException)
                {
                    // Description, category and artwork are optional for an existing profile entry.
                }
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // Credentials may be removed or unavailable while a profile is open.
        }

        Notify(nameof(ProfileMods));
    }

    private async Task<ModIoClient?> TryOpenMetadataClientAsync()
    {
        try { return await _modIo.TryOpenAsync(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Required downloads already succeeded. An unreadable credential shouldn't block local archives.
            return null;
        }
    }

    private async Task<ModProfile> RefreshApprovalCategoriesAsync(ModProfile profile, ModIoClient? client)
    {
        var enabled = profile.Mods.Where(mod => mod.Enabled).ToArray();
        if (client is null || enabled.Length == 0 ||
            enabled.Any(mod => mod is not { ModIoId: > 0, ModIoFileId: > 0 })) return profile;

        Status = "Checking mod.io approval categories…";
        var categories = new Dictionary<long, ModIoApprovalCategory?>();
        var ids = enabled.OrderBy(mod => mod.ApprovalCategory is null or ModIoApprovalCategory.Verified)
            .Select(mod => mod.ModIoId!.Value).Distinct().ToArray();
        var lookup = client.CreateBatchLookup(ids);
        foreach (var id in ids)
        {
            try
            {
                categories[id] = (await lookup(id, CancellationToken.None)).ApprovalCategory;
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

    public async Task<ModIoCatalogPage> FetchCatalogPageAsync(ModIoCatalogQuery query,
        int offset, CancellationToken cancellationToken,
        IProgress<TimeSpan>? rateLimitProgress = null)
    {
        using var client = await OpenModIoClientAsync(rateLimitProgress);
        return await query.FetchAsync(client, offset, cancellationToken);
    }

    public async Task<ModIoCatalogPage> ConnectCatalogWithApiKeyAsync(string key, ModIoCatalogQuery query,
        CancellationToken cancellationToken)
    {
        using var client = _modIo.OpenWithApiKey(key);
        var page = await query.FetchAsync(client, cancellationToken: cancellationToken, refresh: true);
        cancellationToken.ThrowIfCancellationRequested();
        await SaveCredentialAsync(ModIoCredentialKind.ApiKey, key, cancellationToken);
        return page;
    }
}
