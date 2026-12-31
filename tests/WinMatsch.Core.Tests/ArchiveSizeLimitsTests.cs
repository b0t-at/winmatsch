using Xunit;

namespace WinMatsch.Core.Tests;

public class ArchiveSizeLimitsTests
{
    [Fact]
    public void Defaults_fit_into_a_single_array()
    {
        Assert.Equal(ArchiveSizeLimits.MaxConfigurableBytes, Array.MaxLength);
        Assert.Equal(536_870_912, ArchiveSizeLimits.DefaultMaxEntryBytes);
        Assert.Equal(2_147_483_591, ArchiveSizeLimits.DefaultMaxExpandedArchiveBytes);
    }

    [Theory]
    [InlineData(null, ArchiveSizeLimits.DefaultMaxEntryBytes)]
    [InlineData("", ArchiveSizeLimits.DefaultMaxEntryBytes)]
    [InlineData("not-a-number", ArchiveSizeLimits.DefaultMaxEntryBytes)]
    [InlineData("-5", ArchiveSizeLimits.DefaultMaxEntryBytes)]
    [InlineData("0", ArchiveSizeLimits.DefaultMaxEntryBytes)]
    [InlineData("2147483648", ArchiveSizeLimits.DefaultMaxEntryBytes)]
    [InlineData("1048576", 1_048_576L)]
    [InlineData("2147483647", ArchiveSizeLimits.MaxConfigurableBytes)]
    public void Configured_limits_are_read_from_the_environment(string? value, long expected)
    {
        const string variable = "WINMATSCH_TEST_LIMIT_VARIABLE";
        string? original = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, value);

            Assert.Equal(
                expected,
                ArchiveSizeLimits.ReadConfiguredLimit(variable, ArchiveSizeLimits.DefaultMaxEntryBytes));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }
}
