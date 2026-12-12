using System.Text.Json;

namespace Molly.Core.ModIo;

internal sealed record LobbyModName(long Id, string Name);

internal sealed record LobbyNameIndex(string Scope, DateTimeOffset RefreshAfter,
    Dictionary<long, string> Catalog, Dictionary<long, string> Exact)
{
    internal const int ExactLimit = 256;
    internal const int PagesPerCategory = 6;
    private const int MaxBytes = 2 * 1024 * 1024;

    internal static async Task<LobbyNameIndex?> ReadAsync(string path, string scope, CancellationToken token)
    {
        try
        {
            if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return null;
            await using var stream = File.OpenRead(path);
            if (stream.Length > MaxBytes) return null;
            var index = await JsonSerializer.DeserializeAsync(stream, ModIoJsonContext.Default.LobbyNameIndex, token)
                .ConfigureAwait(false);
            return index is { Catalog.Count: <= 1300, Exact.Count: <= ExactLimit } && index.Scope == scope &&
                index.Catalog.Concat(index.Exact).All(p => p.Key > 0 && p.Value is { Length: > 0 and <= 256 })
                ? index : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal async Task SaveAsync(string path, CancellationToken token)
    {
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(this, ModIoJsonContext.Default.LobbyNameIndex);
            if (bytes.Length > MaxBytes) return;
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes, token).ConfigureAwait(false);
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The profile can still use the in-memory results if this optional cache is read-only.
        }
    }
}

public sealed partial class ModIoClient
{
    // Resolve public catalog IDs before cooking the PAK. Never send a server name, player or lobby ID.
    public async Task<IReadOnlyDictionary<long, string>> GetLobbyModNamesAsync(string dataDirectory,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = Path.Combine(dataDirectory, "lobby-names.json");
        var saved = await LobbyNameIndex.ReadAsync(path, _cacheScope, cancellationToken).ConfigureAwait(false);
        var now = _limits.Clock.GetUtcNow();
        var refresh = saved is null || saved.RefreshAfter <= now || saved.RefreshAfter > now.AddDays(1);
        var catalog = saved?.Catalog ?? [];
        var next = saved?.RefreshAfter ?? now;
        if (refresh)
        {
            var fresh = new Dictionary<long, string>();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                await ReadLobbyCatalogAsync(fresh, timeout.Token).ConfigureAwait(false);
                if (fresh.Count == 0) throw InvalidMetadata();
                catalog = fresh;
                next = now.AddDays(1);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                ex is HttpRequestException or JsonException or OperationCanceledException or IOException)
            {
                // Keep the previous snapshot on interrupted refresh. Avoid hammering an offline endpoint.
                if (catalog.Count == 0) catalog = fresh;
                next = now.AddMinutes(10);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var recent = _limits.Metadata.LobbyNames(_cacheScope, exactOnly: true);
        var exact = recent.Concat(saved?.Exact ?? []).DistinctBy(p => p.Key).Take(LobbyNameIndex.ExactLimit)
            .ToDictionary();
        if (refresh || !exact.SequenceEqual(saved!.Exact))
            await new LobbyNameIndex(_cacheScope, next, catalog, exact).SaveAsync(path, cancellationToken).ConfigureAwait(false);

        // Explicit searches come first, even when the caller must cap the number of cooked names.
        return exact.Concat(_limits.Metadata.LobbyNames(_cacheScope)).Concat(catalog).DistinctBy(p => p.Key).ToDictionary();
    }

    private async Task ReadLobbyCatalogAsync(Dictionary<long, string> names, CancellationToken token)
    {
        // Alternate categories so a slow connection still gets both kinds of modded lobbies.
        int? approved = 0, sandbox = 0;
        for (int page = 0; page < LobbyNameIndex.PagesPerCategory && (approved != null || sandbox != null); page++)
        {
            if (page == 0) await ReadPageAsync(null, 0).ConfigureAwait(false);
            if (approved is int a) approved = await ReadPageAsync("Approved", a).ConfigureAwait(false);
            if (sandbox is int s) sandbox = await ReadPageAsync("Sandbox", s).ConfigureAwait(false);
        }

        async Task<int?> ReadPageAsync(string? category, int offset)
        {
            var query = ModIoQuery.Mods.Page(PageSize, offset).With("_sort", "-downloads_total").With("tags-in", category);
            var (rows, total) = await GetPageAsync<LobbyModName>(query, token).ConfigureAwait(false);
            if (rows.Length > PageSize) throw InvalidMetadata();
            foreach (var row in rows)
                if (row is { Id: > 0, Name.Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(row.Name))
                    names.TryAdd(row.Id, row.Name);

            int next = offset + rows.Length;
            return rows.Length > 0 && (total is int count ? next < count : rows.Length == PageSize) ? next : null;
        }
    }
}
