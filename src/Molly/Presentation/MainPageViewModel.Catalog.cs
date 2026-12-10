using Molly.Core.ModIo;

namespace Molly.Presentation;

public sealed partial class MainPageViewModel
{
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
