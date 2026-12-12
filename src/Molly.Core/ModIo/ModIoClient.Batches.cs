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
            if (!batches.TryGetValue(id, out var batch)) throw new ArgumentOutOfRangeException(nameof(id));

            while (true)
            {
                token.ThrowIfCancellationRequested();
                Task<Dictionary<long, ModIoMod>> request;
                bool owner;
                lock (requests)
                {
                    owner = !requests.TryGetValue(batch, out request!) || request.IsCanceled;
                    if (owner)
                    {
                        request = ReadBatchAsync(batch, token);
                        requests[batch] = request;
                    }
                }

                try
                {
                    var results = await request.WaitAsync(token).ConfigureAwait(false);
                    return results.TryGetValue(id, out var mod) ? mod :
                        throw new ModIoException("This mod is unavailable on mod.io.", HttpStatusCode.NotFound);
                }
                catch (OperationCanceledException) when (!owner && request.IsCanceled && !token.IsCancellationRequested)
                {
                    // The original caller canceled. Live readers share the replacement batch.
                }
            }
        };
    }

    private async Task<Dictionary<long, ModIoMod>> ReadBatchAsync(long[] ids, CancellationToken token)
    {
        // Explicit update and approval checks must bypass the short display cache.
        var sequence = _limits.Metadata.BeginRead();
        var results = new Dictionary<long, ModIoMod>();
        if (ids.Length == 1)
        {
            results.Add(ids[0], await ReadModAsync(ModIoQuery.Mod(ids[0]), token).ConfigureAwait(false));
        }
        else
        {
            var filter = string.Join(',', ids.Select(id => id.ToString(CultureInfo.InvariantCulture)));
            var query = ModIoQuery.Mods.With("id-in", filter).Page(ids.Length);
            var page = await GetPageAsync<ModIoModResponse>(query, token).ConfigureAwait(false);
            foreach (var row in page.Data)
            {
                if (!IsValidMod(row) || !ids.Contains(row.Id)) continue;
                if (!results.TryAdd(row.Id, ToMod(row))) throw InvalidMetadata();
            }
        }

        foreach (var mod in results.Values) _limits.Metadata.RememberMod(_cacheScope, mod, sequence);
        return results;
    }
}
