using Molly.Unreal.Drg;

namespace Molly.Unreal.Tests.Drg;

public sealed class DrgProfileScreenTests
{
    [Theory]
    [InlineData("Cavern Workshop", 1, "Cavern Workshop   •   1 mod")]
    [InlineData(" Ridge\nCrew ", 36, "Ridge Crew   •   36 mods")]
    public void HeadingFitsOneLineAndShowsModCount(string profile, int count, string expected)
    {
        Assert.Equal(expected, DrgProfileScreen.ProfileHeading(profile, count));
    }
}
