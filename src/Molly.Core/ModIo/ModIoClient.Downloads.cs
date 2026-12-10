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

        if (!Uri.TryCreate(mod.ThumbnailUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            !uri.IdnHost.EndsWith(".modcdn.io", StringComparison.OrdinalIgnoreCase) ||
            ModIoThumbnail.ReadCached(archivePath) is not null)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var cachePath = ModIoThumbnail.CachePath(archivePath);
        var temporaryPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await SendAsync(request, timeout.Token).ConfigureAwait(false);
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
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    public async Task DownloadAsync(
        ModIoResolvedMod mod,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(mod.Mod.Id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(mod.File.Id);

        try
        {
            await DownloadAsync(mod, destinationPath, _credential, cancellationToken).ConfigureAwait(false);
        }
        catch (ModIoException exception) when (_credential.Kind == ModIoCredentialKind.ApiKey
            && exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            if (_oauthFallback is null)
            {
                throw ResponseError(exception.StatusCode.Value, downloading: true);
            }

            await DownloadAsync(mod, destinationPath, _oauthFallback, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DownloadAsync(
        ModIoResolvedMod mod,
        string destinationPath,
        ModIoCredential credential,
        CancellationToken cancellationToken)
    {
        // Request the selected file again because the returned download URI can expire.
        var metadata = await GetFileAsync(mod.Mod.Id, mod.File.Id, credential, cancellationToken)
            .ConfigureAwait(false);
        if (!Uri.TryCreate(metadata.Download?.BinaryUrl, UriKind.Absolute, out var uri))
        {
            throw new ModIoException("mod.io did not provide a download for this file.");
        }

        var downloadPath = "/" + FilePath(mod.Mod.Id, mod.File.Id) + "/download";
        using var response = await OpenDownloadAsync(uri, downloadPath, credential, cancellationToken)
            .ConfigureAwait(false);
        if (metadata.Filesize is > 0 && response.Content.Headers.ContentLength is long length && length != metadata.Filesize)
        {
            throw new ModIoException("The mod.io download length does not match the selected file.");
        }

        await SaveDownloadAsync(response, metadata, destinationPath, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> OpenDownloadAsync(
        Uri uri,
        string downloadPath,
        ModIoCredential credential,
        CancellationToken cancellationToken)
    {
        const int maxRedirects = 5;
        var apiDownloadPath = "/v1" + downloadPath;

        for (var redirects = 0; redirects <= maxRedirects; redirects++)
        {
            if (!IsModIoDownloadUri(uri))
            {
                throw new ModIoException("mod.io returned a download location outside its trusted HTTPS hosts.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (credential.Kind == ModIoCredentialKind.OAuthToken
                && uri.IdnHost is ("api.mod.io" or "g-2475.modapi.io")
                && (uri.AbsolutePath == apiDownloadPath
                    || uri.AbsolutePath.StartsWith(apiDownloadPath + "/", StringComparison.Ordinal)))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Value);
            }

            var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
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

    private static async Task SaveDownloadAsync(
        HttpResponseMessage response,
        ModIoFileResponse metadata,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        var expectedSize = metadata.Filesize is > 0 ? metadata.Filesize : response.Content.Headers.ContentLength;
        var expectedHash = ParseExpectedHash(metadata.Filehash?.Md5);
        using var digest = expectedHash is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        var destination = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(destination)
            ?? throw new ArgumentException("Choose a destination file for the download.", nameof(destinationPath));
        Directory.CreateDirectory(directory);

        var temporary = Path.Combine(directory, $".molly-{Guid.NewGuid():N}.part");
        var ownsTemporary = false;
        try
        {
            await using (var output = new FileStream(
                temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsTemporary = true;
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var buffer = new byte[81920];
                long total = 0;
                while (true)
                {
                    var read = await input.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                    if (total > expectedSize)
                    {
                        throw new ModIoException("The mod.io download is larger than the selected file.");
                    }

                    digest?.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                if (total == 0 || (expectedSize is long size && total != size))
                {
                    throw new ModIoException("The mod.io download is empty or incomplete.");
                }
            }

            if (digest is not null && !CryptographicOperations.FixedTimeEquals(digest.GetHashAndReset(), expectedHash))
            {
                throw new ModIoException("The mod.io download did not match the published checksum.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
            ownsTemporary = false;
        }
        catch (HttpRequestException exception) when (exception is not ModIoException)
        {
            throw new ModIoException("The connection to the mod.io download was interrupted.");
        }
        catch (HttpIOException)
        {
            throw new ModIoException("The connection to the mod.io download was interrupted.");
        }
        finally
        {
            if (ownsTemporary)
            {
                File.Delete(temporary);
            }
        }
    }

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
