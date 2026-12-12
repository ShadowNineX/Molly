using Molly.Core.ModIo;

namespace Molly.Core.Tests.ModIo;

public sealed class ModIoLinkTests
{
    [Theory]
    [InlineData("  https://www.mod.io/g/drg/m/Sample-1_2/?tag=foo#comments  ", null, null)]
    [InlineData("https://MOD.IO:443/g/drg/m/Sample-1_2", null, null)]
    [InlineData("https://mod.io/g/drg/m/Sample-1_2#42", 42L, null)]
    [InlineData("https://mod.io/g/drg/m/Sample-1_2#42/81", 42L, 81L)]
    [InlineData("https://mod.io/g/drg/m/Sample-1_2#9223372036854775807/9223372036854775807", long.MaxValue, long.MaxValue)]
    public void ReadsOptionalPinsAndReturnsACanonicalPage(string input, long? modId, long? fileId)
    {
        var link = ModIoLink.Parse(input);
        Assert.Equal(new ModIoLink("Sample-1_2", modId, fileId), link);
        Assert.Equal("https://mod.io/g/drg/m/Sample-1_2", ModIoLink.ModPageUrl(link.Slug));
    }

    [Theory]
    [InlineData("http")]
    [InlineData("ftp")]
    public void ModPageRequiresHttpsEvenOnTheOfficialHost(string scheme)
    {
        var page = ModIoLink.ModPageUrl("fixture");
        Assert.Equal("fixture", ModIoLink.Parse(page).Slug);
        var alternate = new UriBuilder(page) { Scheme = scheme, Port = -1 };
        Assert.Throws<ArgumentException>(() => ModIoLink.Parse(alternate.Uri.AbsoluteUri));
    }

    [Theory]
    [InlineData("https://mod.io:8443/g/drg/m/a")]
    [InlineData("https://user@mod.io/g/drg/m/a")]
    [InlineData("https://mod.io.invalid/g/drg/m/a")]
    [InlineData("https://mod.io/g/other/m/a")]
    [InlineData("https://mod.io/g/drg/m/")]
    [InlineData("https://mod.io/g/drg/m/a/b")]
    [InlineData("https://mod.io/g/drg/m/a%2Fb")]
    [InlineData("https://mod.io/g/drg/m/a%20b")]
    [InlineData("https://mod.io/g/drg/m/a#0")]
    [InlineData("https://mod.io/g/drg/m/a#-1")]
    [InlineData("https://mod.io/g/drg/m/a#9223372036854775808")]
    [InlineData("https://mod.io/g/drg/m/a#42/")]
    [InlineData("https://mod.io/g/drg/m/a#42/0")]
    [InlineData("https://mod.io/g/drg/m/a#42/81/2")]
    [InlineData("https://mod.io/g/drg/m/a#42/9223372036854775808")]
    public void RejectsWrongOriginInvalidPathsAndBrokenPins(string input)
    {
        Assert.Throws<ArgumentException>(() => ModIoLink.Parse(input));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(200)]
    public void SupportedSlugLengthsRoundTrip(int length)
    {
        string slug = new('a', length);
        Assert.Equal(slug, ModIoLink.Parse(ModIoLink.ModPageUrl(slug)).Slug);
    }

    [Fact]
    public void RejectsOverlongSlugWithoutTruncatingIt()
    {
        string url = "https://mod.io/g/drg/m/" + new string('a', 201);
        Assert.Throws<ArgumentException>(() => ModIoLink.Parse(url));
    }
}
