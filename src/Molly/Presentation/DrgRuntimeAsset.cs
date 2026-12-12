namespace Molly.Presentation;

internal static class DrgRuntimeAsset
{
    private const string ResourceName = "Molly.Runtime.dll";

    internal static byte[] Read()
    {
        using var stream = typeof(DrgRuntimeAsset).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("Molly's UE4SS mod was not included in this build.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }
}
