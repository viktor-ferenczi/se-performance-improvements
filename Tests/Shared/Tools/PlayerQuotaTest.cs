using System.Collections.Generic;
using Shared.Tools;
using Xunit;

namespace Tests.Shared.Tools;

public class PlayerQuotaTest
{
    private sealed class Pb
    {
        public string Name;
        public long Owner;

        // The script instance; a new one starts a new warm-up
        public object Instance = new object();

        public override string ToString() => Name;
    }

    private const long Soft = 10;
    private const long Hard = 25;

    private readonly PlayerQuota<Pb> quota = new PlayerQuota<Pb>();
    private readonly HashSet<long> exempt = new HashSet<long>();

    private List<PlayerQuota<Pb>.Offence> EndFrame(bool checkHard = true)
    {
        var offences = new List<PlayerQuota<Pb>.Offence>();
        quota.EndFrame(pb => pb.Owner, exempt.Contains, Soft, Hard, checkHard, offences);
        return offences;
    }

    private void Run(Pb pb, long ticks) => quota.Add(pb, pb.Instance, ticks);

    // A PB past its warm-up runs, whose runs count
    private Pb Make(string name, long owner)
    {
        var pb = Fresh(name, owner);
        for (var i = 0; i < PlayerQuota<Pb>.WarmUpRuns; i++)
            Run(pb, 0);
        return pb;
    }

    private static Pb Fresh(string name, long owner) => new Pb { Name = name, Owner = owner };

    [Fact]
    public void WarmUpRunsOfANewInstanceDoNotCount()
    {
        var a = Fresh("a", 1);
        for (var i = 0; i < PlayerQuota<Pb>.WarmUpRuns; i++)
        {
            Run(a, 10 * Hard);
            Assert.Empty(EndFrame());
        }

        Run(a, 10 * Hard);
        Assert.True(Assert.Single(EndFrame()).Hard);
    }

    [Fact]
    public void NewInstanceWarmsUpAgain()
    {
        var a = Make("a", 1);
        a.Instance = new object();
        for (var i = 0; i < PlayerQuota<Pb>.WarmUpRuns; i++)
        {
            Run(a, 10 * Hard);
            Assert.Empty(EndFrame());
        }

        Run(a, 10 * Hard);
        Assert.Single(EndFrame());
    }

    [Fact]
    public void UnderTheLimitsNothingHappens()
    {
        var a = Make("a", 1);
        for (var i = 0; i < 10; i++)
        {
            Run(a, Soft);
            Assert.Empty(EndFrame());
        }
    }

    [Fact]
    public void HardLimitTurnsOffTheMostExpensiveAtOnce()
    {
        var a = Make("a", 1);
        var b = Make("b", 1);
        Run(a, 10);
        Run(b, 12);
        Run(a, 5);

        var offence = Assert.Single(EndFrame());

        Assert.True(offence.Hard);
        Assert.Same(a, offence.Item);
        Assert.Equal(1, offence.Owner);
        Assert.Equal(27, offence.OwnerTicks);
        Assert.Equal(15, offence.ItemTicks);
    }

    [Fact]
    public void SoftLimitNeedsThreeFramesInARow()
    {
        var a = Make("a", 1);
        var b = Make("b", 1);
        for (var i = 0; i < PlayerQuota<Pb>.SoftLimitFrames - 1; i++)
        {
            Run(a, 6);
            Run(b, 5);
            Assert.Empty(EndFrame());
        }

        Run(a, 4);
        Run(b, 7);
        var offence = Assert.Single(EndFrame());

        Assert.False(offence.Hard);
        Assert.Same(b, offence.Item);

        // The count starts over after an offence
        Run(a, 11);
        Assert.Empty(EndFrame());
    }

    [Fact]
    public void FrameUnderTheSoftLimitResetsTheCount()
    {
        var a = Make("a", 1);
        Run(a, 11);
        EndFrame();
        Run(a, 11);
        EndFrame();
        Run(a, 9);
        EndFrame();
        Run(a, 11);
        Assert.Empty(EndFrame());
        Run(a, 11);
        Assert.Empty(EndFrame());
        Run(a, 11);
        Assert.Single(EndFrame());
    }

    [Fact]
    public void FrameWithoutRunsKeepsTheCount()
    {
        var a = Make("a", 1);
        Run(a, 11);
        EndFrame();
        Run(a, 11);
        EndFrame();
        Assert.Empty(EndFrame());
        Assert.Empty(EndFrame());
        Run(a, 11);
        Assert.Single(EndFrame());
    }

    [Fact]
    public void PlayersAreCountedApart()
    {
        Run(Make("a", 1), 20);
        Run(Make("b", 2), 20);
        Assert.Empty(EndFrame());

        // Together they would be over the hard limit, each alone is not
        Run(Make("c", 3), 30);
        var offence = Assert.Single(EndFrame());
        Assert.Equal(3, offence.Owner);
    }

    [Fact]
    public void AtMostOnePbPerPlayerAndFrame()
    {
        Run(Make("a", 1), 100);
        Run(Make("b", 1), 90);
        Assert.Single(EndFrame());
    }

    [Fact]
    public void ExemptOwnersAreNotLimited()
    {
        exempt.Add(1);
        Run(Make("a", 1), 100);
        Assert.Empty(EndFrame());
        Assert.Equal(0, quota.OwnerCount);
    }

    [Fact]
    public void HardLimitSkippedStillCountsSoft()
    {
        var a = Make("a", 1);
        Run(a, 100);
        Assert.Empty(EndFrame(checkHard: false));
        Run(a, 100);
        Assert.Empty(EndFrame(checkHard: false));
        Run(a, 100);
        var offence = Assert.Single(EndFrame(checkHard: false));
        Assert.False(offence.Hard);
    }

    [Fact]
    public void IdleOwnersAreForgotten()
    {
        Run(Make("a", 1), 1);
        EndFrame();
        Assert.Equal(1, quota.OwnerCount);
        // Checked once per ForgetFrames, so it takes up to twice that
        for (var i = 0; i < 2 * PlayerQuota<Pb>.ForgetFrames; i++)
            EndFrame();
        Assert.Equal(0, quota.OwnerCount);
    }
}
