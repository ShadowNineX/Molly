using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Molly.Core.ModIo;

public sealed partial class ModIoClient
{
    public async Task CacheThumbnailAsync(ModIoMod mod, string archivePath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);

        if (mod.ThumbnailUri is not { } uri || ModIoThumbnail.ReadCached(archivePath) is not null)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var cachePath = ModIoThumbnail.CachePath(archivePath);
        var temporaryPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, uri),
                timeout.Token, retryRateLimit: false).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return;

            var image = await ModIoThumbnail.ReadAsync(response.Content, timeout.Token).ConfigureAwait(false);
            if (image is null) return;
            await File.WriteAllBytesAsync(temporaryPath, image, timeout.Token).ConfigureAwait(false);
            File.Move(temporaryPath, cachePath, overwrite: true);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Thumbnails are optional. Missing artwork uses the stock fallback in-game.
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Removing temporary artwork is best-effort.
            }
        }
    }

    public Task DownloadAsync(
        ModIoResolvedMod mod,
        string destinationPath,
        CancellationToken cancellationToken = default) =>
        DownloadWithRetriesAsync(mod, destinationPath, validateArchive: false, cancellationToken);

    public Task DownloadArchiveAsync(ModIoResolvedMod mod, string destinationPath, CancellationToken cancellationToken = default) =>
        DownloadWithRetriesAsync(mod, destinationPath, validateArchive: true, cancellationToken);

    private async Task DownloadWithRetriesAsync(ModIoResolvedMod mod, string destinationPath, bool validateArchive,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(mod.Mod.Id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(mod.File.Id);

        await _limits.Downloads.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var credential = _credential;
            var attempt = 1;
            while (true)
            {
                try
                {
                    await DownloadOnceAsync(mod, destinationPath, credential, validateArchive, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
                catch (ModIoException exception) when (credential.Kind == ModIoCredentialKind.ApiKey &&
                    exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    credential = _oauthFallback ?? throw ResponseError(exception.StatusCode.Value, downloading: true);
                }
                catch (ModIoException exception) when (attempt < 3 && exception.Retryable)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), _limits.Clock, cancellationToken)
                        .ConfigureAwait(false);
                    attempt++;
                }
            }
        }
        finally
        {
            _limits.Downloads.Release();
        }
    }

    private async Task DownloadOnceAsync(
        ModIoResolvedMod mod,
        string destinationPath,
        ModIoCredential credential,
        bool validateArchive,
        CancellationToken cancellationToken)
    {
        // Request the selected file again because the returned download URI can expire.
        var metadata = await GetFileAsync(mod.Mod.Id, mod.File.Id, credential, cancellationToken)
            .ConfigureAwait(false);
        if (!Uri.TryCreate(metadata.Download?.BinaryUrl, UriKind.Absolute, out var uri))
        {
            throw new ModIoException("mod.io did not provide a download for this file.");
        }

        var expectedHash = ParseExpectedHash(metadata.Filehash?.Md5);
        var download = ModIoQuery.Mod(mod.Mod.Id).Download(mod.File.Id);
        var downloadPath = new Uri(ApiBase, download.Path).AbsolutePath;
        using var response = await OpenDownloadAsync(uri, downloadPath, credential, cancellationToken)
            .ConfigureAwait(false);
        if (metadata.Filesize is > 0 && response.Content.Headers.ContentLength is long length && length != metadata.Filesize)
        {
            throw TransferError("The mod.io download length does not match the selected file.");
        }

        var expectedSize = metadata.Filesize is > 0 ? metadata.Filesize : response.Content.Headers.ContentLength;
        await SaveDownloadAsync(response, expectedSize, expectedHash, destinationPath, validateArchive, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> OpenDownloadAsync(
        Uri uri,
        string apiDownloadPath,
        ModIoCredential credential,
        CancellationToken cancellationToken)
    {
        const int maxRedirects = 5;
        for (var redirects = 0; redirects <= maxRedirects; redirects++)
        {
            if (!IsModIoDownloadUri(uri))
            {
                throw new ModIoException("mod.io returned a download location outside its trusted HTTPS hosts.");
            }

            var response = await SendAsync(() => CreateDownloadRequest(uri, apiDownloadPath, credential),
                cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                {
                    throw ResponseError(response.StatusCode, downloading: true);
                }

                if (response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out var redirected))
                {
                    throw new ModIoException("mod.io returned an invalid download redirect.");
                }

                uri = redirected;
            }
        }

        throw new ModIoException("mod.io returned too many download redirects.");
    }

    private static HttpRequestMessage CreateDownloadRequest(Uri uri, string apiDownloadPath, ModIoCredential credential)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (credential.Kind == ModIoCredentialKind.OAuthToken
            && uri.IdnHost is ("api.mod.io" or "g-2475.modapi.io")
            && (uri.AbsolutePath == apiDownloadPath
                || uri.AbsolutePath.StartsWith(apiDownloadPath + "/", StringComparison.Ordinal)))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Value);
        }

        return request;
    }

    private async Task SaveDownloadAsync(
        HttpResponseMessage response,
        long? expectedSize,
        byte[]? expectedHash,
        string destinationPath,
        bool validateArchive,
        CancellationToken cancellationToken)
    {
        using var digest = expectedHash is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        var destination = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(destination)
            ?? throw new ArgumentException("Choose a destination file for the download.", nameof(destinationPath));
        Directory.CreateDirectory(directory);

        var temporary = Path.Combine(directory, $".molly-{Guid.NewGuid():N}.part" +
            (validateArchive ? Path.GetExtension(destination) : ""));
        var ownsTemporary = false;
        try
        {
            await using (var output = new FileStream(
                temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsTemporary = true;
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await CopyDownloadAsync(input, output, expectedSize, digest, cancellationToken).ConfigureAwait(false);
            }

            if (digest is not null && !CryptographicOperations.FixedTimeEquals(digest.GetHashAndReset(), expectedHash))
            {
                throw TransferError("The mod.io download did not match the published checksum.");
            }

            if (validateArchive)
            {
                if (!await Task.Run(() => ModIoArchiveCache.IsReadableArchive(temporary, cancellationToken),
                    cancellationToken).ConfigureAwait(false))
                {
                    throw TransferError("The downloaded file does not contain a readable DRG mod PAK.");
                }

                await ModIoArchiveCache.PublishAsync(temporary, destination, cancellationToken).ConfigureAwait(false);
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
            ownsTemporary = false;
        }
        catch (HttpRequestException exception) when (exception is not ModIoException)
        {
            throw TransferError("The connection to the mod.io download was interrupted.");
        }
        catch (HttpIOException)
        {
            throw TransferError("The connection to the mod.io download was interrupted.");
        }
        finally
        {
            if (ownsTemporary)
            {
                File.Delete(temporary);
            }
        }
    }

    private static async Task CopyDownloadAsync(Stream input, Stream output, long? expectedSize, IncrementalHash? digest,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[81920];
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        long total = 0;
        while (true)
        {
            int read;
            try
            {
                readTimeout.CancelAfter(TimeSpan.FromSeconds(45));
                read = await input.ReadAsync(buffer.AsMemory(), readTimeout.Token).ConfigureAwait(false);
                readTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw TransferError("The mod.io download stopped responding.");
            }
            catch (IOException)
            {
                throw TransferError("The connection to the mod.io download was interrupted.");
            }

            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > expectedSize)
            {
                throw TransferError("The mod.io download is larger than the selected file.");
            }

            digest?.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        if (total == 0 || (expectedSize is long size && total != size))
        {
            throw TransferError("The mod.io download is empty or incomplete.");
        }
    }

    private static ModIoException TransferError(string message) => new(message) { Retryable = true };

    private static byte[]? ParseExpectedHash(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (value.Length != 32 || !value.All(char.IsAsciiHexDigit))
        {
            throw new ModIoException("mod.io returned an invalid file checksum.");
        }

        // Match mod.io's published transfer checksum. It is not a signature.
        return Convert.FromHexString(value);
    }

    private static bool IsModIoDownloadUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
        {
            return false;
        }

        var host = uri.IdnHost;
        return host is "mod.io" or "modcdn.io" or "g-2475.modapi.io"
            || host.EndsWith(".mod.io", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".modcdn.io", StringComparison.OrdinalIgnoreCase);
    }
}
