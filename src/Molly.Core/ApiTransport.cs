namespace Molly.Core;

public static class ApiTransport
{
    // Keep distinct connection pools. Each API validates its own redirect hosts.
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };
}
