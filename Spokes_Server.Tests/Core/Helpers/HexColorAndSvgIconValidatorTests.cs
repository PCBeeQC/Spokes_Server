using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;
using Xunit;

namespace Spokes_Server.Tests.Core.Helpers;

public sealed class HexColorAndSvgIconValidatorTests
{
    [Theory]
    [InlineData("#abc", "#AABBCC")]
    [InlineData(" #7e6fff ", "#7E6FFF")]
    [InlineData("#112233cc", "#112233")]
    public void HexColorHelper_TryNormalizeHex_NormalizesValidHex(string input, string expected)
    {
        Assert.True(HexColorHelper.TryNormalizeHex(input, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("#123456; background: url(https://attacker.test/x)")]
    [InlineData("red")]
    [InlineData("#zzzzzz")]
    [InlineData("#12345")]
    public void HexColorHelper_TryNormalizeHex_RejectsCssInjectionAndInvalidValues(string? input)
    {
        Assert.False(HexColorHelper.TryNormalizeHex(input, out _));
        Assert.Equal("#5C6BC0", HexColorHelper.NormalizeOrDefault(input, "#5C6BC0"));
    }

    [Fact]
    public void SvgIconValidator_AcceptsBuiltInAndGeometryOnlySvg()
    {
        Assert.True(SvgIconValidator.IsValidIconSvg(SiloConstants.DefaultIcon));
        Assert.True(SvgIconValidator.IsValidIconSvg("<path d=\"M10 20v-6h4v6h5v-8h3L12 3 2 12h3v8z\"/>"));
        Assert.True(SvgIconValidator.IsValidIconSvg("<g><circle cx=\"12\" cy=\"12\" r=\"8\" fill=\"currentColor\"/></g>"));
    }

    [Theory]
    [InlineData("<svg onload=\"alert(1)\"><path d=\"M0 0\"/></svg>")]
    [InlineData("<path d=\"M0 0\" onclick=\"alert(1)\"/>")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<foreignObject><img src=x onerror=alert(1)/></foreignObject>")]
    [InlineData("<a href=\"javascript:alert(1)\"><path d=\"M0 0\"/></a>")]
    [InlineData("<!DOCTYPE svg [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><svg/>")]
    [InlineData("<path d=\"M0 0\" style=\"background:url(javascript:alert(1))\"/>")]
    public void SvgIconValidator_RejectsActiveAndDangerousSvgPayloads(string payload)
    {
        Assert.False(SvgIconValidator.IsValidIconSvg(payload));
        Assert.Equal(SiloConstants.DefaultIcon, SiloConstants.ResolveIcon(payload));
    }
}
