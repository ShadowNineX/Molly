using Molly.Unreal.Runtime;

namespace Molly.Unreal.Tests.Runtime;

public sealed class LobbyTitleEndpointTests
{
    [Theory]
    [InlineData("00000000-abcd-1234-9876-123456789abc")]
    [InlineData("00004e1f-abcd-1234-9876-123456789abc")]
    [InlineData("00004e20-abcd-1234-9876-123456789abc")]
    public void WidgetAndPipeShareTheSameSession(string value)
    {
        var endpoint = new LobbyTitleEndpoint(Guid.Parse(value));
        var session = value.Replace("-", "");
        Assert.Equal($"Molly.DRG.{session}", endpoint.PipeName);
        Assert.Equal($"{session}:", endpoint.Prefix);
    }

    [Fact]
    public void DistinctProfilesHaveIndependentChannels()
    {
        var first = new LobbyTitleEndpoint(new("eeeeeeee-1234-4000-8000-000000000001"));
        var second = new LobbyTitleEndpoint(new("eeeeeeee-1234-4000-8000-000000000002"));

        Assert.NotEqual(first.PipeName, second.PipeName);
        Assert.NotEqual(first.Prefix, second.Prefix);
    }
}
