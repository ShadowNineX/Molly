using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Molly.Core.ModIo;

public sealed partial class ModIoClient : IDisposable
{
    public const long DeepRockGalacticGameId = 2475;
    public const int MaximumParallelDownloads = 3;

    private const int PageSize = 100;
    private const int MaximumMetadataBytes = 16 * 1024 * 1024;
    private static readonly Uri ApiBase = new("https://api.mod.io/v1/");
    private static readonly Dictionary<string, ModIoApprovalCategory> ApprovalCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        [nameof(ModIoApprovalCategory.Verified)] = ModIoApprovalCategory.Verified,
        [nameof(ModIoApprovalCategory.Approved)] = ModIoApprovalCategory.Approved,
        [nameof(ModIoApprovalCategory.Sandbox)] = ModIoApprovalCategory.Sandbox,
    };
    private static readonly SocketsHttpHandler SharedHandler = new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };
    private static readonly ModIoRequestLimiter SharedLimits = new(TimeProvider.System);

    private readonly ModIoCredential _credential;
    private readonly ModIoCredential? _oauthFallback;
    private readonly HttpClient _http;
    private readonly ModIoRequestLimiter _limits;

    public IProgress<TimeSpan>? RateLimitProgress { get; set; }

    public ModIoClient(ModIoCredential credential, ModIoCredential? oauthFallback = null)
        : this(credential, oauthFallback, SharedHandler, SharedLimits)
    {
    }

    internal ModIoClient(ModIoCredential credential, ModIoCredential? oauthFallback, HttpMessageHandler handler,
        ModIoRequestLimiter? limits = null)
    {
        ArgumentNullException.ThrowIfNull(credential);
        if (oauthFallback is not null && oauthFallback.Kind != ModIoCredentialKind.OAuthToken)
        {
            throw new ArgumentException("The fallback credential must be a mod.io OAuth token.", nameof(oauthFallback));
        }

        _credential = credential;
        _oauthFallback = oauthFallback;
        _limits = limits ?? new(TimeProvider.System);
        _http = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromSeconds(45)
        };
    }

    public Task<IReadOnlyList<ModIoMod>> SearchAsync(string query, CancellationToken cancellationToken = default) =>
        SearchPageAsync(query, 0, cancellationToken);

    public async Task<IReadOnlyList<ModIoMod>> SearchPageAsync(
        string query,
        int offset,
        CancellationToken cancellationToken = default)
    {
        var page = await BrowseAsync(query, ModIoCatalogSort.Relevance, offset, cancellationToken)
            .ConfigureAwait(false);
        return page.Mods;
    }

    public Task<ModIoCatalogPage> BrowseAsync(
        string query,
        ModIoCatalogSort sort,
        int offset = 0,
        CancellationToken cancellationToken = default) =>
        BrowseAsync(query, sort, ModIoApprovalCategory.All, offset, cancellationToken);

    public async Task<ModIoCatalogPage> BrowseAsync(
        string query,
        ModIoCatalogSort sort,
        ModIoApprovalCategory category,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        const int catalogPageSize = 50;
        var term = query.Trim();
        var sortField = sort switch
        {
            ModIoCatalogSort.MostDownloaded => "-downloads_total",
            ModIoCatalogSort.TrendingToday => "-downloads_today",
            ModIoCatalogSort.TopRated => "-ratings_weighted_aggregate",
            ModIoCatalogSort.RecentlyUpdated => "-date_updated",
            ModIoCatalogSort.Newest => "-date_live",
            ModIoCatalogSort.Relevance => term.Length == 0 ? "-downloads_total" : null,
            _ => throw new ArgumentOutOfRangeException(nameof(sort)),
        };
        var categoryTag = category switch
        {
            ModIoApprovalCategory.All => null,
            ModIoApprovalCategory.Verified or ModIoApprovalCategory.Approved or ModIoApprovalCategory.Sandbox => category.ToString(),
            _ => throw new ArgumentOutOfRangeException(nameof(category)),
        };

        var relativeUrl = string.Create(CultureInfo.InvariantCulture,
            $"games/{DeepRockGalacticGameId}/mods?_limit={catalogPageSize}&_offset={offset}");
        if (term.Length > 0)
        {
            relativeUrl += "&_q=" + Uri.EscapeDataString(term);
        }

        if (sortField is not null)
        {
            relativeUrl += "&_sort=" + sortField;
        }

        if (categoryTag is not null)
        {
            relativeUrl += "&tags-in=" + categoryTag;
        }

        var page = await GetAsync<ModIoPage<ModIoModResponse>>(relativeUrl, _credential, cancellationToken)
            .ConfigureAwait(false);
        var rows = page.Data ?? [];
        // The API offsets count all returned rows, including any Molly cannot display.
        var nextPosition = (long)offset + rows.Length;
        var hasMore = rows.Length > 0 && nextPosition <= int.MaxValue &&
            (page.ResultTotal is int total ? nextPosition < total : rows.Length >= catalogPageSize);
        return new ModIoCatalogPage(rows.Where(IsValidMod).Select(ToMod).ToArray(), hasMore ? (int)nextPosition : null);
    }

    public async Task<ModIoResolvedMod> ResolveAsync(string modUrl, CancellationToken cancellationToken = default)
    {
        var link = ModIoLink.Parse(modUrl);
        if (link.ModId is long modId)
        {
            return await ResolveAsync(modId, link.FileId, cancellationToken).ConfigureAwait(false);
        }

        var relativeUrl = string.Create(CultureInfo.InvariantCulture,
            $"games/{DeepRockGalacticGameId}/mods?name_id={Uri.EscapeDataString(link.Slug)}&_limit=1");
        var page = await GetAsync<ModIoPage<ModIoModResponse>>(relativeUrl, _credential, cancellationToken)
            .ConfigureAwait(false);
        var mod = (page.Data ?? []).FirstOrDefault(candidate =>
            IsValidMod(candidate) && string.Equals(candidate.NameId, link.Slug, StringComparison.OrdinalIgnoreCase));
        if (mod is null)
        {
            throw new ModIoException("This Deep Rock Galactic mod was not found on mod.io.", HttpStatusCode.NotFound);
        }

        return await ResolveAsync(mod, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ModIoResolvedMod> ResolveAsync(
        long modId,
        long? fileId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(modId);
        if (fileId is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fileId));
        }

        var mod = await GetModResponseAsync(modId, cancellationToken).ConfigureAwait(false);
        return await ResolveAsync(mod, fileId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ModIoMod> GetModAsync(long modId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(modId);
        return ToMod(await GetModResponseAsync(modId, cancellationToken).ConfigureAwait(false));
    }

    private async Task<ModIoModResponse> GetModResponseAsync(long modId, CancellationToken cancellationToken)
    {
        var mod = await GetAsync<ModIoModResponse>(ModPath(modId), _credential, cancellationToken)
            .ConfigureAwait(false);
        if (mod.Id != modId || !IsValidMod(mod))
        {
            throw InvalidMetadata();
        }

        return mod;
    }

    public async Task<IReadOnlyList<ModIoFile>> GetFilesAsync(long modId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(modId);

        var files = new List<ModIoFile>();
        await foreach (var file in ReadPagesAsync<ModIoFileResponse>($"{ModPath(modId)}/files?_sort=-date_added", cancellationToken))
        {
            if (file.Id > 0 && (file.ModId == 0 || file.ModId == modId) && IsWindowsFile(file))
            {
                files.Add(ToFile(file));
            }
        }

        return files;
    }

    private async Task<ModIoResolvedMod> ResolveAsync(
        ModIoModResponse mod,
        long? fileId,
        CancellationToken cancellationToken)
    {
        var file = fileId is long selectedFileId
            ? ToFile(await GetFileAsync(mod.Id, selectedFileId, _credential, cancellationToken).ConfigureAwait(false))
            : await GetLatestWindowsFileAsync(mod, cancellationToken).ConfigureAwait(false);
        var dependencies = new List<long>();
        var seen = new HashSet<long> { mod.Id };
        await foreach (var dependency in ReadPagesAsync<ModIoDependencyResponse>(
            $"{ModPath(mod.Id)}/dependencies?recursive=true", cancellationToken))
        {
            if (dependency.ModId > 0 && seen.Add(dependency.ModId))
            {
                dependencies.Add(dependency.ModId);
            }
        }

        return new(ToMod(mod), file, dependencies);
    }

    private async Task<ModIoFile> GetLatestWindowsFileAsync(ModIoModResponse mod, CancellationToken cancellationToken)
    {
        if (LatestWindowsFileId(mod) is long latest)
        {
            try
            {
                var file = await GetFileAsync(mod.Id, latest, _credential, cancellationToken, requireWindows: false)
                    .ConfigureAwait(false);
                if (IsWindowsFile(file)) return ToFile(file);
            }
            catch (ModIoException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                // The live file may change between the mod and file lookups.
            }
        }

        var files = await GetFilesAsync(mod.Id, cancellationToken).ConfigureAwait(false);
        return files.FirstOrDefault() ?? throw new ModIoException("This mod does not have a published Windows file.");
    }

    private async Task<ModIoFileResponse> GetFileAsync(
        long modId,
        long fileId,
        ModIoCredential credential,
        CancellationToken cancellationToken,
        bool requireWindows = true)
    {
        var file = await GetAsync<ModIoFileResponse>(FilePath(modId, fileId), credential, cancellationToken)
            .ConfigureAwait(false);
        if (file.Id != fileId || (file.ModId != 0 && file.ModId != modId))
        {
            throw InvalidMetadata();
        }

        if (requireWindows && !IsWindowsFile(file))
        {
            throw new ModIoException("This version is not available for Windows on mod.io.");
        }

        return file;
    }

    private async IAsyncEnumerable<T> ReadPagesAsync<T>(
        string relativeUrl,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var offset = 0;
        while (true)
        {
            var args = string.Create(CultureInfo.InvariantCulture, $"&_limit={PageSize}&_offset={offset}");
            var page = await GetAsync<ModIoPage<T>>(relativeUrl + args, _credential, cancellationToken)
                .ConfigureAwait(false);
            var rows = page.Data ?? [];
            foreach (var row in rows)
            {
                if (row is not null)
                {
                    yield return row;
                }
            }

            offset += rows.Length;
            if (rows.Length == 0 || (page.ResultTotal is int total ? offset >= total : rows.Length < PageSize))
            {
                yield break;
            }
        }
    }

    private async Task<T> GetAsync<T>(
        string relativeUrl,
        ModIoCredential credential,
        CancellationToken cancellationToken)
    {
        var uri = new Uri(ApiBase, relativeUrl);
        using var response = await SendAsync(() => CreateApiRequest(uri, credential), cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw ResponseError(response.StatusCode, downloading: false);
        }

        // ResponseHeadersRead ends HttpClient's timeout before the JSON body arrives.
        using var timeout = new CancellationTokenSource(_http.Timeout, _limits.Clock);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            await response.Content.LoadIntoBufferAsync(MaximumMetadataBytes, read.Token).ConfigureAwait(false);
            var result = await response.Content.ReadFromJsonAsync(
                ModIoJsonContext.Default.Options.GetTypeInfo<T>(), read.Token).ConfigureAwait(false);
            return result is null ? throw InvalidMetadata() : result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new ModIoException("mod.io did not return the metadata in time.") { Retryable = true };
        }
        catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new ModIoException("The metadata response from mod.io was too large.");
        }
        catch (JsonException)
        {
            throw InvalidMetadata();
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException and not ModIoException)
        {
            throw new ModIoException("The connection to mod.io was interrupted.") { Retryable = true };
        }
    }

    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> createRequest,
        CancellationToken cancellationToken, bool retryRateLimit = true)
    {
        try
        {
            int attempt = 1;
            while (true)
            {
                using var request = createRequest();
                var response = await SendOnceAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.TooManyRequests || !retryRateLimit || attempt >= 3)
                {
                    return response;
                }

                response.Dispose();
                attempt++;
            }
        }
        catch (HttpRequestException)
        {
            throw new ModIoException("Could not reach mod.io. Check your connection and try again.") { Retryable = true };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ModIoException("mod.io did not respond in time.") { Retryable = true };
        }
    }

    private async Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var isApi = request.RequestUri?.IdnHost is "api.mod.io" or "g-2475.modapi.io";
        var oauth = request.Headers.Authorization?.Scheme == "Bearer";
        while (true)
        {
            TimeSpan wait;
            if (isApi) await _limits.ApiRequests.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_limits.TryStart(isApi, oauth, out wait))
                {
                    var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        .ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.TooManyRequests) _limits.Pause(response);
                    return response;
                }
            }
            finally
            {
                if (isApi) _limits.ApiRequests.Release();
            }

            RateLimitProgress?.Report(wait);
            // Task.Delay has a finite maximum; recheck the limit before each request.
            await Task.Delay(TimeSpan.FromTicks(Math.Min(wait.Ticks, TimeSpan.FromHours(1).Ticks)),
                _limits.Clock, cancellationToken).ConfigureAwait(false);
        }
    }

    private static HttpRequestMessage CreateApiRequest(Uri uri, ModIoCredential credential)
    {
        if (credential.Kind == ModIoCredentialKind.ApiKey)
        {
            // mod.io uses a query parameter for keys. Keep the authenticated URI inside this client.
            var builder = new UriBuilder(uri);
            var parameter = "api_key=" + Uri.EscapeDataString(credential.Value);
            builder.Query = builder.Query.Length == 0 ? parameter : builder.Query[1..] + "&" + parameter;
            uri = builder.Uri;
        }

        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add("X-Modio-Platform", "windows");
        if (credential.Kind == ModIoCredentialKind.OAuthToken)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Value);
        }

        return request;
    }

    private static ModIoException ResponseError(HttpStatusCode status, bool downloading)
    {
        var message = status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when downloading =>
                "mod.io denied access to the file. Try a read-only OAuth token from an account that can access this mod.",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                "mod.io rejected the credential or denied access. Check your mod.io settings.",
            HttpStatusCode.NotFound => "The requested mod or file is no longer available on mod.io.",
            HttpStatusCode.TooManyRequests => "mod.io is still rate limiting requests. Try again after the cooldown.",
            _ => $"mod.io returned HTTP {(int)status}."
        };

        return new ModIoException(message, status)
        {
            Retryable = status is HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError or
                HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout,
        };
    }

    private static bool IsValidMod(ModIoModResponse? mod) =>
        mod is { Id: > 0 } && !string.IsNullOrWhiteSpace(mod.Name) && ModIoLink.IsSlug(mod.NameId ?? "");

    private static long? LatestWindowsFileId(ModIoModResponse mod)
    {
        var windows = mod.Platforms?.FirstOrDefault(platform => platform is { ModfileLive: > 0 } &&
            string.Equals(platform.Platform, "windows", StringComparison.OrdinalIgnoreCase));
        if (windows is not null) return windows.ModfileLive;
        return mod.Modfile is { Id: > 0 } file && IsWindowsFile(file) ? file.Id : null;
    }

    private static ModIoMod ToMod(ModIoModResponse mod)
    {
        var latest = LatestWindowsFileId(mod);
        return new(mod.Id, mod.Name, mod.NameId, mod.Summary ?? "", ModIoLink.ModPageUrl(mod.NameId),
            latest, mod.Modfile is { } file && file.Id == latest ? file.Version : null)
        {
            ThumbnailUrl = mod.Logo?.Thumbnail,
            Description = string.IsNullOrWhiteSpace(mod.DescriptionPlaintext) ? null : mod.DescriptionPlaintext.Trim(),
            Author = TrimDisplayText(mod.SubmittedBy?.Username, 128),
            UpdatedAt = mod.DateUpdated is long unixSeconds && unixSeconds is > 0 and <= 253_402_300_799
                ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds) : null,
            DownloadCount = mod.Stats?.DownloadsTotal is >= 0 ? mod.Stats.DownloadsTotal : null,
            PopularityRank = mod.Stats?.PopularityRankPosition is > 0 ? mod.Stats.PopularityRankPosition : null,
            PositiveRatingPercent = mod.Stats is { RatingsTotal: not 0, RatingsPercentagePositive: >= 0 and <= 100 }
                ? mod.Stats.RatingsPercentagePositive : null,
            RatingCount = mod.Stats?.RatingsTotal is >= 0 ? mod.Stats.RatingsTotal : null,
            Screenshots = ReadScreenshots(mod.Media),
            MediaLinks = ReadMediaLinks(mod.Media),
            ApprovalCategory = ReadApprovalCategory(mod.Tags),
        };
    }

    private static ModIoScreenshot[] ReadScreenshots(ModIoMedia? media)
    {
        var images = new List<ModIoScreenshot>();
        foreach (var image in media?.Images ?? [])
        {
            var original = ModIoMod.TrustedMediaUri(image?.Original);
            var preview = ModIoMod.TrustedMediaUri(image?.Preview) ??
                ModIoMod.TrustedMediaUri(image?.Thumbnail) ?? original;
            if (preview is not null) images.Add(new(preview, original ?? preview));
        }

        return images.DistinctBy(image => image.Original).ToArray();
    }

    private static Uri[] ReadMediaLinks(ModIoMedia? media) =>
        (media?.Youtube ?? []).Concat(media?.Sketchfab ?? []).Select(address =>
            Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            uri.IdnHost is ("www.youtube.com" or "youtube.com" or "youtu.be" or "sketchfab.com" or "www.sketchfab.com")
                ? uri : null).OfType<Uri>().Distinct().ToArray();

    private static ModIoApprovalCategory? ReadApprovalCategory(ModIoTag?[]? tags)
    {
        ModIoApprovalCategory? category = null;
        foreach (var tag in tags ?? [])
        {
            if (tag?.Name is not { } name || !ApprovalCategories.TryGetValue(name, out var match))
            {
                continue;
            }

            if (category is not null && category != match)
            {
                return null;
            }

            category = match;
        }

        return category;
    }

    private static string? TrimDisplayText(string? value, int maxLength)
    {
        var trimmed = value.AsSpan().Trim();
        if (trimmed.IsEmpty)
        {
            return null;
        }

        if (trimmed.Length > maxLength)
        {
            var length = char.IsHighSurrogate(trimmed[maxLength - 1]) ? maxLength - 1 : maxLength;
            return trimmed[..length].TrimEnd().ToString();
        }

        return trimmed.Length == value?.Length ? value : trimmed.ToString();
    }

    private static ModIoFile ToFile(ModIoFileResponse file)
    {
        var filename = Path.GetFileName(file.Filename?.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(filename))
        {
            filename = string.Create(CultureInfo.InvariantCulture, $"mod-{file.Id}.zip");
        }

        return new(file.Id, filename, file.Version, file.Filesize);
    }

    private static bool IsWindowsFile(ModIoFileResponse file)
    {
        if (file.Platforms is not { Length: > 0 } platforms)
        {
            return true;
        }

        var platform = platforms.FirstOrDefault(entry => string.Equals(entry?.Platform, "windows", StringComparison.OrdinalIgnoreCase))
            ?? platforms.FirstOrDefault(entry => string.Equals(entry?.Platform, "all", StringComparison.OrdinalIgnoreCase));
        return platform?.Status == 1;
    }

    private static string ModPath(long modId) =>
        string.Create(CultureInfo.InvariantCulture, $"games/{DeepRockGalacticGameId}/mods/{modId}");

    private static string FilePath(long modId, long fileId) =>
        ModPath(modId) + "/files/" + fileId.ToString(CultureInfo.InvariantCulture);

    private static ModIoException InvalidMetadata() =>
        new("mod.io returned file or mod metadata that Molly could not read.");

    public void Dispose() => _http.Dispose();
}
