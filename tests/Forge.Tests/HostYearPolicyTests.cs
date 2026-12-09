using Forge.Shared;
using Xunit;

namespace Forge.Tests;

public class HostYearPolicyTests
{
    [Theory]
    [InlineData("24.0.47.0", 2021)]
    [InlineData("R24.0 (LMS Tech)", 2021)]
    [InlineData("25.0.171.0.0", 2025)]
    [InlineData("R25.0 (LMS Tech)", 2025)]
    [InlineData("25.1.0.0", 2026)]
    [InlineData("24.3.1.0", 2024)]
    public void TryMapHostYear_MapsKnownVersions(string versionText, int expected)
    {
        var ok = HostYearPolicy.TryMapHostYear(versionText, out var year);

        Assert.True(ok);
        Assert.Equal(expected, year);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("")]
    [InlineData("AutoCAD")]
    [InlineData("26.0")]
    public void TryMapHostYear_RefusesUnmappedVersions(string versionText)
    {
        Assert.False(HostYearPolicy.TryMapHostYear(versionText, out _));
    }

    [Fact]
    public void SameYear_Allows()
    {
        var (allowed2025, code2025, _) = HostYearPolicy.Check(2025, 2025, "25.0.171.0.0");
        Assert.True(allowed2025);
        Assert.Null(code2025);

        var (allowed2021, code2021, _) = HostYearPolicy.Check(2021, 2021, "24.0.47.0");
        Assert.True(allowed2021);
        Assert.Null(code2021);
    }

    [Fact]
    public void Mismatch_RefusesNamed_BothYearsInMessage()
    {
        var (allowed, code, message) = HostYearPolicy.Check(2026, 2025, "25.0.171.0.0");

        Assert.False(allowed);
        Assert.Equal(HostYearPolicy.MismatchCode, code);
        Assert.Contains("2026", message);
        Assert.Contains("2025", message);

        var (allowed24on21, code24on21, msg24on21) = HostYearPolicy.Check(2024, 2021, "24.0.47.0");
        Assert.False(allowed24on21);
        Assert.Equal(HostYearPolicy.MismatchCode, code24on21);
        Assert.Contains("2024", msg24on21);
        Assert.Contains("2021", msg24on21);
    }

    [Fact]
    public void MissingStamp_RefusesNamed()
    {
        var (allowed, code, _) = HostYearPolicy.Check(null, 2025, "25.0.171.0.0");

        Assert.False(allowed);
        Assert.Equal(HostYearPolicy.StampMissingCode, code);
    }

    [Fact]
    public void UnknownHostYear_RefusesNamed_WithRawVersion()
    {
        var (allowed, code, message) = HostYearPolicy.Check(2025, null, "some-future-build");

        Assert.False(allowed);
        Assert.Equal(HostYearPolicy.HostYearUnknownCode, code);
        Assert.Contains("some-future-build", message);
    }

    [Fact]
    public void ProvenPair_Allows()
    {
        var (allowed, code, _) = HostYearPolicy.Check(
            2026, 2025, "25.0.171.0.0", new[] { (Target: 2026, Host: 2025) });

        Assert.True(allowed);
        Assert.Null(code);
    }
}
