using Shared.Tools;
using Xunit;

namespace Tests.Shared.Tools;

// SE-2665: the grace runs of a script instance the server loaded
public class RunGraceTest
{
    private sealed class Pb { }

    private readonly RunGrace<Pb> grace = new RunGrace<Pb>();
    private readonly Pb pb = new Pb();
    private readonly object instance = new object();

    [Fact]
    public void NoGraceWithoutLoad()
    {
        Assert.False(grace.InGrace(pb, null));
        Assert.False(grace.InGrace(pb, instance));
    }

    [Fact]
    public void LoadedInstanceGetsItsFirstRuns()
    {
        grace.Loaded(pb);

        // The run that makes the instance, then the instance's own runs
        Assert.True(grace.InGrace(pb, null));
        for (var i = 0; i < RunGrace<Pb>.GraceRuns; i++)
        {
            Assert.True(grace.InGrace(pb, instance));
            grace.Ran(pb, instance, false, i);
        }

        Assert.False(grace.InGrace(pb, instance));
        Assert.False(grace.InGrace(pb, null));
    }

    [Fact]
    public void RunsWithoutAnInstanceAreNotCounted()
    {
        grace.Loaded(pb);
        for (var i = 0; i < 2 * RunGrace<Pb>.GraceRuns; i++)
            grace.Ran(pb, null, false, i);

        Assert.True(grace.InGrace(pb, instance));
    }

    [Fact]
    public void RecompileTakesTheGraceBack()
    {
        grace.Loaded(pb);
        Assert.True(grace.InGrace(pb, instance));
        grace.Recompiled(pb);

        Assert.False(grace.InGrace(pb, instance));
        Assert.False(grace.InGrace(pb, new object()));
    }

    [Fact]
    public void RecompileBeforeTheFirstRunTakesItBackToo()
    {
        grace.Loaded(pb);
        grace.Recompiled(pb);

        Assert.False(grace.InGrace(pb, null));
        Assert.False(grace.InGrace(pb, instance));
    }

    [Fact]
    public void OnlyTheFirstInstanceGetsGrace()
    {
        grace.Loaded(pb);
        Assert.True(grace.InGrace(pb, instance));

        // Another instance without a load or a recompile seen, say a mod's
        Assert.False(grace.InGrace(pb, new object()));
        Assert.False(grace.InGrace(pb, instance));
    }

    [Fact]
    public void ALoadAgainStartsOver()
    {
        grace.Loaded(pb);
        for (var i = 0; i < RunGrace<Pb>.GraceRuns; i++)
            grace.Ran(pb, grace.InGrace(pb, instance) ? instance : null, false, i);
        Assert.False(grace.InGrace(pb, instance));

        grace.Loaded(pb);
        var next = new object();
        Assert.True(grace.InGrace(pb, next));
    }

    [Fact]
    public void HoldsTheOtherGraceRunsOfAFrameAfterAnOverRun()
    {
        var other = new Pb();
        var third = new Pb();
        grace.Loaded(pb);
        grace.Loaded(other);

        // A grace run under the normal limit holds nothing
        grace.InGrace(pb, instance);
        grace.Ran(pb, instance, false, 1);
        Assert.False(grace.Hold(other, null, 1));

        // One over it holds the others of that frame, not runs without grace
        grace.Ran(pb, instance, true, 1);
        Assert.True(grace.Hold(other, null, 1));
        Assert.True(grace.Hold(pb, instance, 1));
        Assert.False(grace.Hold(third, null, 1));

        // The next frame starts free
        Assert.False(grace.Hold(other, null, 2));
    }
}
