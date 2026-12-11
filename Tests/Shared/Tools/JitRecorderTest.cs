using System.Runtime.CompilerServices;
using System.Threading;
using Shared.Tools;
using Xunit;

namespace Tests.Shared.Tools;

// JIT events are process-wide: tests running in parallel would add their own compiles
[CollectionDefinition(nameof(JitRecorderTests), DisableParallelization = true)]
public class JitRecorderCollection { }

[Collection(nameof(JitRecorderTests))]
public class JitRecorderTests
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int FirstCalledWhileRecording(int x) => x * 7;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static T Generic<T>(T x) => x;

    [Fact]
    public void RecordsFirstCompilesOfNonGenericMethods()
    {
        var method = typeof(JitRecorderTests).GetMethod(nameof(FirstCalledWhileRecording))!;
        var expected = new MethodRef(method.Module.ModuleVersionId, method.MetadataToken);

        using var recorder = new JitRecorder();
        FirstCalledWhileRecording(1);
        Generic(1);
        Generic("x");

        // The events arrive on the runtime's dispatch thread, about once a second
        var list = new MethodList();
        for (var i = 0; i < 100 && !list.Contains(expected); i++)
        {
            Thread.Sleep(100);
            recorder.DrainInto(list);
        }

        Assert.True(list.Contains(expected));
        var generic = typeof(JitRecorderTests).GetMethod(nameof(Generic))!;
        Assert.False(
            list.Contains(new MethodRef(generic.Module.ModuleVersionId, generic.MetadataToken))
        );
        // Draining takes every event queued so far
        recorder.DrainInto(list);
        Assert.Equal(0, recorder.Count);
    }
}
