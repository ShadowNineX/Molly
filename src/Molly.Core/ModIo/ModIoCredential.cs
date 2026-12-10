namespace Molly.Core.ModIo;

public enum ModIoCredentialKind
{
    OAuthToken,
    ApiKey
}

public sealed class ModIoCredential
{
    public ModIoCredential(ModIoCredentialKind kind, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (kind is not (ModIoCredentialKind.OAuthToken or ModIoCredentialKind.ApiKey))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        value = value.Trim();
        if (value.Length == 0 || value.Any(character => !char.IsAscii(character) || char.IsWhiteSpace(character) || char.IsControl(character)))
        {
            throw new ArgumentException("Enter a valid mod.io credential.", nameof(value));
        }

        Kind = kind;
        Value = value;
    }

    public ModIoCredentialKind Kind { get; }

    internal string Value { get; }
}
