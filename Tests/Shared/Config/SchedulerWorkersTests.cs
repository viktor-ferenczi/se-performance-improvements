using System;
using Shared.Config;
using Xunit;

namespace Tests.Shared.Config;

public class SchedulerWorkersTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void UnsetLeavesTheGameAlone(string text) =>
        Assert.Null(SchedulerWorkers.Parse(text, 16, false));

    [Fact]
    public void ReadsThreeCounts()
    {
        Assert.Equal(new[] { 4, 4, 8 }, SchedulerWorkers.Parse("4, 4,8", 16, false));
        Assert.Equal(new[] { 14, 14, 28 }, SchedulerWorkers.Parse("14,14,28", 16, false));
    }

    [Theory]
    [InlineData("8")]
    [InlineData("8,8")]
    [InlineData("8,8,16,1")]
    [InlineData("8,0,16")]
    [InlineData("8,-1,16")]
    [InlineData("8,x,16")]
    [InlineData("14,14,29")]
    [InlineData("1,2147483647,2147483647")]
    [InlineData("15,8,16")]
    public void RefusesBadValues(string text) =>
        Assert.Throws<FormatException>(() => SchedulerWorkers.Parse(text, 16, false));

    [Fact]
    public void TheHighestGroupLimitIsForClients() =>
        Assert.Equal(new[] { 15, 8, 16 }, SchedulerWorkers.Parse("15,8,16", 16, true));
}
