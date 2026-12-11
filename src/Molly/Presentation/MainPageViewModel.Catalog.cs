using System.Net;
using Molly.Core.ModIo;

namespace Molly.Presentation;

public sealed partial class MainPageViewModel
{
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
