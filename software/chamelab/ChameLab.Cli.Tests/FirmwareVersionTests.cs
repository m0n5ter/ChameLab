using ChameLab.Protocol;
using Xunit;

namespace ChameLab.Cli.Tests;

public sealed class FirmwareVersionTests
{
    [Theory]
    [InlineData("v2.4.46-cl.dev.1", "v2.4.46-cl.dev.1")]
    [InlineData("v2.4.46-cl.dev.1-dirty", "v2.4.46-cl.dev.1")]
    [InlineData("v2.4.46-cl.dev.1-2-gabcdef-dirty", "v2.4.46-cl.dev.1+2")]
    public void DescribePrefersTheLocalDevelopmentVersion(string gitVersion, string expected)
    {
        Assert.Equal(expected, FirmwareVersion.Describe(gitVersion, "v2.4"));
    }
}
