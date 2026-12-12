using System.Globalization;
using System.Net;

namespace Molly.Core.ModIo;

public sealed partial class ModIoClient
{
    // One lookup per profile operation. Fetch only the batches the caller actually
    // needs, so an early stop (e.g. a non-Verified mod) skips all remaining pages.
    public Func<long, CancellationToken, Task<ModIoMod>> CreateBatchLookup(IEnumerable<long> modIds)
    {
        const int batchSize = 50;
        var batches = new Dictionary<long, long[]>();
        foreach (var batch in modIds.Distinct().Chunk(batchSize))
        {
            foreach (var id in batch)
            {
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
                batches.Add(id, batch);
            }
        }

        var requests = new Dictionary<long[], Task<Dictionary<long, ModIoMod>>>();
        return async (id, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (!batches.TryGetValue(id, out var batch)) throw new ArgumentOutOfRangeException(nameof(id));

            Task<Dictionary<long, ModIoMod>> request;
            lock (requests)
            {
                if (!requests.TryGetValue(batch, out request!))
                {
                    request = ReadBatchAsync(batch, token);
                    requests.Add(batch, request);
                }
            }

            var results = await request.WaitAsync(token).ConfigureAwait(false);
            return results.TryGetValue(id, out var mod) ? mod :
                throw new ModIoException("This mod is unavailable on mod.io.", HttpStatusCode.NotFound);
        };
    }

    private async Task<Dictionary<long, ModIoMod>> ReadBatchAsync(long[] ids, CancellationToken token)
    {
        // Explicit update and approval checks must bypass the short display cache.
        var results = new Dictionary<long, ModIoMod>();
        if (ids.Length == 1)
        {
            results.Add(ids[0], await ReadModAsync(ids[0], token).ConfigureAwait(false));
        }
        else
        {
            var filter = string.Join(',', ids.Select(id => id.ToString(CultureInfo.InvariantCulture)));
            var query = ModIoQuery.Mods.With("id-in", filter).Page(ids.Length);
            var page = await GetPageAsync<ModIoModResponse>(query, token).ConfigureAwait(false);
            if (page.Data is null) throw InvalidMetadata();

            foreach (var row in page.Data)
            {
                if (!IsValidMod(row) || !ids.Contains(row.Id)) continue;
                if (!results.TryAdd(row.Id, ToMod(row))) throw InvalidMetadata();
            }
        }

        foreach (var (id, mod) in results) _limits.Metadata.Remember(_cacheScope, ModPath(id), mod);
        return results;
    }
}
