using Shared.Config;
using Xunit;

namespace Tests.Shared;

public class ClusterPaddingTest
{
    [Theory]
    [InlineData(500)]
    [InlineData(1875)]
    [InlineData(10000)]
    public void ReadsAValidReplyButDoesNotTreatItAsARequest(int padding)
    {
        var payload = ClusterPadding.Reply(padding);
        Assert.False(ClusterPadding.IsRequest(payload));
        Assert.True(ClusterPadding.TryReadReply(payload, out int decoded));
        Assert.Equal(padding, decoded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(499)]
    [InlineData(10001)]
    [InlineData(65535)]
    public void RejectsRepliesOutsideTheSupportedRange(int padding)
    {
        Assert.False(ClusterPadding.TryReadReply(ClusterPadding.Reply(padding), out _));
        Assert.Equal(10000, ClusterPadding.LocalValue(true, padding));
    }

    [Fact]
    public void RequiresTheExpectedMessageLengthAndVersion()
    {
        Assert.True(ClusterPadding.IsRequest(ClusterPadding.Request));
        Assert.False(ClusterPadding.TryReadReply(ClusterPadding.Request, out _));
        Assert.False(ClusterPadding.TryReadReply(null, out _));
        var badVersion = ClusterPadding.Reply(500);
        badVersion[3]++;
        Assert.False(ClusterPadding.TryReadReply(badVersion, out _));
    }

    [Fact]
    public void DefaultsToThePaddingThePlanetReserveNeeds()
    {
        Assert.Equal(500, ClusterPadding.Default);
        Assert.Equal(500, ClusterPadding.LocalValue(true, ClusterPadding.Default));
    }

    [Theory]
    [InlineData(10000, false, 500)]
    [InlineData(10000, true, 10000)]
    [InlineData(2000, false, 2000)]
    [InlineData(500, false, 500)]
    public void MovesOnlyAnUnmigratedVanillaPaddingToTheDefault(
        int saved,
        bool migrated,
        int expected
    )
    {
        Assert.Equal(expected, ClusterPadding.Migrate(saved, migrated));
    }

    [Fact]
    public void ADisabledPluginUsesVanillaPadding()
    {
        Assert.Equal(10000, ClusterPadding.LocalValue(false, 500));
    }
}
