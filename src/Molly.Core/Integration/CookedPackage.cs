using UAssetAPI;
using UAssetAPI.UnrealTypes;

namespace Molly.Core.Integration;

internal static class CookedPackage
{
    public const string AssetExtension = ".uasset";
    public const string ExportsExtension = ".uexp";

    public static UAsset Read(byte[] header, byte[]? exports)
    {
        using var joined = new MemoryStream(checked(header.Length + (exports?.Length ?? 0)));
        joined.Write(header);
        if (exports is not null)
        {
            joined.Write(exports);
        }

        joined.Position = 0;
        using var reader = new AssetBinaryReader(joined);
        return new UAsset(reader, EngineVersion.VER_UE4_27, useSeparateBulkDataFiles: exports is not null);
    }
}
