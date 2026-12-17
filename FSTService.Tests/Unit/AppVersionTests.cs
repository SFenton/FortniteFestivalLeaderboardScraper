using FSTService.Sync;

namespace FSTService.Tests.Unit;

public sealed class AppVersionTests
{
    [Theory]
    [InlineData("0", "0.0.0.0")]
    [InlineData("1.0", "1.0.0.0")]
    [InlineData("2612.09.01", "2612.9.1.0")]
    [InlineData("999999999.9.8.7", "999999999.9.8.7")]
    public void TryParse_normalizes_missing_components(
        string input,
        string expected)
    {
        Assert.True(AppVersion.TryParse(input, out var version));
        Assert.Equal(expected, version.ToString());
    }

    [Fact]
    public void Missing_components_and_leading_zeroes_compare_equal()
    {
        Assert.True(AppVersion.TryParse("1.0", out var shortVersion));
        Assert.True(
            AppVersion.TryParse(
                "1.00.000.0",
                out var longVersion));

        Assert.Equal(shortVersion, longVersion);
        Assert.True(shortVersion >= longVersion);
        Assert.True(shortVersion <= longVersion);
    }

    [Fact]
    public void Compare_orders_each_component_numerically()
    {
        Assert.True(AppVersion.TryParse("0.1.0", out var minimum));
        Assert.True(
            AppVersion.TryParse(
                "2612.9.1",
                out var current));

        Assert.True(minimum < current);
        Assert.True(current > minimum);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" 1.0")]
    [InlineData("1.0 ")]
    [InlineData("1.")]
    [InlineData(".1")]
    [InlineData("1.2.3.4.5")]
    [InlineData("1000000000")]
    [InlineData("1.-2")]
    [InlineData("1.a")]
    public void TryParse_rejects_invalid_versions(string? input)
    {
        Assert.False(AppVersion.TryParse(input, out _));
    }

    [Fact]
    public void TryParse_rejects_values_over_32_characters()
    {
        Assert.False(
            AppVersion.TryParse(
                "111111111.222222222.333333333.444444444",
                out _));
    }
}
