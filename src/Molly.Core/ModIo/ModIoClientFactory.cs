namespace Molly.Core.ModIo;

// One factory per application. Operations share the connection pool and request
// budget, but a newly opened client always uses the current credentials.
public sealed class ModIoClientFactory : IDisposable
{
    private readonly Func<ModIoCredentialKind, Task<ModIoCredential?>> _readCredential;
    private readonly HttpMessageHandler _handler;
    private readonly ModIoRequestLimiter _limits;

    public ModIoClientFactory(Func<ModIoCredentialKind, Task<ModIoCredential?>> readCredential)
        : this(readCredential, ApiTransport.CreateHandler(), TimeProvider.System)
    {
    }

    internal ModIoClientFactory(Func<ModIoCredentialKind, Task<ModIoCredential?>> readCredential,
        HttpMessageHandler handler, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(readCredential);
        _readCredential = readCredential;
        _handler = handler;
        _limits = new(clock);
    }

    public async Task<ModIoClient?> TryOpenAsync(IProgress<TimeSpan>? progress = null)
    {
        var key = await _readCredential(ModIoCredentialKind.ApiKey);
        var token = await _readCredential(ModIoCredentialKind.OAuthToken);
        if ((key ?? token) is not { } primary) return null;
        return new ModIoClient(primary, key is null ? null : token, _handler, _limits) { RateLimitProgress = progress };
    }

    // Test a new key in isolation before saving it. Never fall back to a stored token.
    public ModIoClient OpenWithApiKey(string key) =>
        new(new ModIoCredential(ModIoCredentialKind.ApiKey, key), null, _handler, _limits);

    public void Dispose() => _handler.Dispose();
}
