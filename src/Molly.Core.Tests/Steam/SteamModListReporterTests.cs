using System.Text;
using System.Text.Json;
using Molly.Core.Integration;
using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class SteamModListReporterTests
{
    [Fact]
    public void ReportsEnabledBundleModIoIdsAndVersionsWithoutPrivateNames()
    {
        var payload = SteamModListReporter.BuildPayload([
            new BundleMod(@"C:\private\local.zip", null, null),
            new BundleMod("Test name", "2.1", 42),
            new BundleMod("Duplicate copy", "1.0", 42),
            new BundleMod("Other mod", null, 73)
        ]);

        Assert.Equal("""[{"name":"42","version":"2.1","category":3},{"name":"73","version":"","category":3}]""", payload);
    }

    [Fact]
    public void LeavesTheStockModMetadataAloneForLocalOnlyBundles()
    {
        Assert.Null(SteamModListReporter.BuildPayload([new BundleMod("Local file", "1.0", null)]));
    }

    [Fact]
    public void KeepsThePublishedJsonWithinSteamsMetadataLimit()
    {
        var mods = Enumerable.Range(1, 200).Select(index => new BundleMod($"Fixture {index}", new string('é', 50), index));
        var payload = Assert.IsType<string>(SteamModListReporter.BuildPayload(mods));

        Assert.InRange(Encoding.UTF8.GetByteCount(payload), 1, 8191);
        using var report = JsonDocument.Parse(payload);
        Assert.InRange(report.RootElement.GetArrayLength(), 1, 199);
    }
}
