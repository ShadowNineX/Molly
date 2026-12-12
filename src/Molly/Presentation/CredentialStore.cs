using System.Security.Cryptography;
using System.Text;
using Molly.Core.ModIo;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;

namespace Molly.Presentation;

internal sealed class CredentialStore(string directory)
{
    public bool Contains(ModIoCredentialKind kind) => File.Exists(GetPath(kind));

    internal async Task<string?> ReadValueAsync(ModIoCredentialKind kind)
    {
        var credential = await ReadAsync(kind);
        return credential?.Value;
    }

    public async Task StoreAsync(ModIoCredentialKind kind, string value, CancellationToken cancellationToken = default)
    {
        _ = new ModIoCredential(kind, value);
        Directory.CreateDirectory(directory);
        var plain = Encoding.UTF8.GetBytes(value.Trim());
        var path = GetPath(kind);
        var temporaryPath = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            var protector = new DataProtectionProvider("LOCAL=user");
            var protectedBuffer = await protector.ProtectAsync(CryptographicBuffer.CreateFromByteArray(plain));
            CryptographicBuffer.CopyToByteArray(protectedBuffer, out var protectedBytes);
            await File.WriteAllBytesAsync(temporaryPath, protectedBytes, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            File.Delete(temporaryPath);
        }
    }

    public async Task<ModIoCredential?> ReadAsync(ModIoCredentialKind kind)
    {
        if (!Contains(kind)) return null;

        var protectedBytes = await File.ReadAllBytesAsync(GetPath(kind));
        try
        {
            var protector = new DataProtectionProvider();
            var plain = await protector.UnprotectAsync(CryptographicBuffer.CreateFromByteArray(protectedBytes));
            CryptographicBuffer.CopyToByteArray(plain, out var plainBytes);
            try
            {
                return new ModIoCredential(kind, Encoding.UTF8.GetString(plainBytes));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException)
        {
            throw new InvalidOperationException("Windows could not read the saved mod.io credential. Save it again in Settings.");
        }
    }

    public void Remove(ModIoCredentialKind kind) => File.Delete(GetPath(kind));

    private string GetPath(ModIoCredentialKind kind) => Path.Combine(directory, kind switch
    {
        ModIoCredentialKind.OAuthToken => "oauth.protected",
        ModIoCredentialKind.ApiKey => "api-key.protected",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    });
}
