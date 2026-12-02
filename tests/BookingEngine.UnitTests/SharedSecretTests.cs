using BookingEngine.Api.Common.Authentication;

namespace BookingEngine.UnitTests;

public sealed class SharedSecretTests
{
    [Theory]
    [InlineData(null, "key")]
    [InlineData("key", null)]
    [InlineData("", "key")]
    [InlineData("key", "")]
    [InlineData("configured", "incorrect")]
    public void Matches_WhenEitherSecretIsMissingOrDifferent_ReturnsFalse(string? configured, string? supplied)
    {
        Assert.False(SharedSecret.Matches(configured, supplied));
    }

    [Fact]
    public void Matches_WhenSecretsAreEqual_ReturnsTrue()
    {
        Assert.True(SharedSecret.Matches("configured-secret", "configured-secret"));
    }
}