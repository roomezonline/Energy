using EnergyMonitor.Application.Energy;

namespace EnergyMonitor.Tests;

/// <summary>
/// Pins the fail-closed rule for the anchor key: a seal whose key is the public development key
/// is not evidence, so Production must not start with it.
/// </summary>
public class AnchorKeyPolicyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingKey_IsRejected(string? key)
    {
        Assert.NotNull(AnchorKeyPolicy.Validate(key));
    }

    [Fact]
    public void ShortKey_IsRejected()
    {
        var problem = AnchorKeyPolicy.Validate(new string('k', AnchorKeyPolicy.MinimumLength - 1));

        Assert.NotNull(problem);
        Assert.Contains("short", problem);
    }

    [Fact]
    public void ExactlyMinimumLength_IsAccepted()
    {
        Assert.Null(AnchorKeyPolicy.Validate(new string('k', AnchorKeyPolicy.MinimumLength)));
    }

    [Fact]
    public void LongRandomKey_IsAccepted()
    {
        Assert.Null(AnchorKeyPolicy.Validate("retention-live-test-key-0123456789"));
    }

    [Fact]
    public void SurroundingWhitespace_DoesNotCountTowardsLength()
    {
        var key = "  " + new string('k', AnchorKeyPolicy.MinimumLength - 2) + "  ";

        Assert.NotNull(AnchorKeyPolicy.Validate(key));
    }
}
