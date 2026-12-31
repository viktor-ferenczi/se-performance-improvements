using System;
using System.Diagnostics;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using Mono.Cecil;
using Shared.Patches;
using Xunit;

namespace Tests.Shared.Patches;

// Patches the game's VRage.Library.dll in memory and checks that two scripts counting on two
// threads no longer share their instruction counter. Skipped when the game is not installed;
// SE_BIN64 overrides the Bin64 folder.
public class IlInjectorPrepatchTest
{
    private static readonly string Bin64 =
        Environment.GetEnvironmentVariable("SE_BIN64")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            OperatingSystem.IsWindows()
                ? @"C:\Program Files (x86)\Steam\steamapps\common\SpaceEngineers\Bin64"
                : ".steam/steam/steamapps/common/SpaceEngineers/Bin64"
        );

    private static Type LoadPatched()
    {
        var path = Path.Combine(Bin64, "VRage.Library.dll");
        if (!File.Exists(path))
            return null;

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Bin64);
        using var assembly = AssemblyDefinition.ReadAssembly(
            path,
            new ReaderParameters { AssemblyResolver = resolver }
        );
        IlInjectorPrepatch.Prepatch(assembly);
        Assert.StartsWith("applied", IlInjectorPrepatch.Result);

        var image = new MemoryStream();
        assembly.Write(image);
        // Not collectible, as on a server. The class writes its thread statics in its static
        // constructor, and .NET 10.0.11 and 10.0.12 leave a dangling entry in the thread's list
        // when such an assembly unloads. The test process then crashed or hung (SE-3393).
        var context = new AssemblyLoadContext("IlInjectorPrepatchTest");
        context.Resolving += (c, name) =>
        {
            var file = Path.Combine(Bin64, name.Name + ".dll");
            return File.Exists(file) ? c.LoadFromAssemblyPath(file) : null;
        };
        image.Position = 0;
        return context.LoadFromStream(image).GetType("VRage.Library.Compiler.IlInjector", true);
    }

    [Fact]
    public void CountersArePerThread()
    {
        var injector = LoadPatched();
        if (injector == null)
            return;

        var begin = injector.GetMethod("BeginRunBlock");
        var count = (Action)
            Delegate.CreateDelegate(typeof(Action), injector.GetMethod("CountInstructions"));
        var isDead =
            (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), injector.GetMethod("IsDead"));
        var within =
            (Func<bool>)
                Delegate.CreateDelegate(typeof(Func<bool>), injector.GetMethod("IsWithinRunBlock"));

        // Both threads hold an open run block at the same time
        using var bothStarted = new Barrier(2);
        using var overflowDone = new ManualResetEventSlim();
        Exception smallError = null;
        bool smallDead = false,
            bigDead = true;
        int bigCount = -1,
            bigDepth = -1;

        var big = new Thread(() =>
        {
            var handle = (IDisposable)begin.Invoke(null, new object[] { 1000, 10000, false });
            bothStarted.SignalAndWait();
            for (var i = 0; i < 500; i++)
                count();
            overflowDone.Wait();
            for (var i = 0; i < 400; i++)
                count();
            bigDead = isDead();
            bigCount = (int)handle.GetType().GetProperty("InstructionCount").GetValue(handle);
            bigDepth = (int)handle.GetType().GetProperty("Depth").GetValue(handle);
            handle.Dispose();
        });
        var small = new Thread(() =>
        {
            var handle = (IDisposable)begin.Invoke(null, new object[] { 100, 10000, false });
            bothStarted.SignalAndWait();
            try
            {
                for (var i = 0; i < 200; i++)
                    count();
            }
            catch (Exception e)
            {
                smallError = e;
            }
            smallDead = isDead();
            handle.Dispose();
            overflowDone.Set();
        });
        big.Start();
        small.Start();
        big.Join();
        small.Join();

        Assert.Equal("ScriptOutOfInstructionsException", smallError?.GetType().Name);
        Assert.True(smallDead);
        Assert.False(bigDead);
        Assert.Equal(900, bigCount);
        Assert.Equal(1, bigDepth);
        // The test thread never began a run block
        Assert.False(within());
    }

    [Fact]
    public void TimeLimitIsWritable()
    {
        var injector = LoadPatched();
        if (injector == null)
            return;

        var field = injector.GetField(
            "m_maxAllowedTicks",
            BindingFlags.NonPublic | BindingFlags.Static
        );
        field.SetValue(null, 1234L);
        Assert.Equal(1234L, field.GetValue(null));
    }

    // The plugin's way to the per-thread limit: compiled field access, see ScriptRunner
    private static (Func<long> Get, Action<long> Set) LimitOf(Type injector)
    {
        var field = injector.GetField(
            "m_maxAllowedTicks",
            BindingFlags.NonPublic | BindingFlags.Static
        );
        Assert.True(field.IsDefined(typeof(ThreadStaticAttribute), false));
        var value = Expression.Parameter(typeof(long));
        return (
            Expression.Lambda<Func<long>>(Expression.Field(null, field)).Compile(),
            Expression
                .Lambda<Action<long>>(
                    Expression.Assign(Expression.Field(null, field), value),
                    value
                )
                .Compile()
        );
    }

    // SE-2665: each thread has its own limit, so ScriptRunner sets it before every run
    [Fact]
    public void TimeLimitIsPerThread()
    {
        var injector = LoadPatched();
        if (injector == null)
            return;

        var (get, set) = LimitOf(injector);
        long seen = -1,
            kept = -1;
        var thread = new Thread(() =>
        {
            set(1234L);
            var other = new Thread(() =>
            {
                seen = get();
                set(5678L);
            });
            other.Start();
            other.Join();
            kept = get();
        });
        thread.Start();
        thread.Join();

        // A thread that did not load the type starts at 0
        Assert.Equal(0L, seen);
        Assert.Equal(1234L, kept);
    }

    // A run block with the time check on stops at the calling thread's limit
    [Fact]
    public void TimeLimitStopsAtTheThreadsLimit()
    {
        var injector = LoadPatched();
        if (injector == null)
            return;

        var (_, set) = LimitOf(injector);
        var begin = injector.GetMethod("BeginRunBlock");
        var count = (Action)
            Delegate.CreateDelegate(typeof(Action), injector.GetMethod("CountInstructions"));

        // Milliseconds until the block was stopped, -1 if it ran out its 200 ms
        double Run(double limitMs)
        {
            double stoppedAfter = -1;
            var thread = new Thread(() =>
            {
                set((long)(limitMs * Stopwatch.Frequency / 1000));
                var handle = (IDisposable)
                    begin.Invoke(null, new object[] { int.MaxValue, 10000, true });
                var watch = Stopwatch.StartNew();
                try
                {
                    while (watch.ElapsedMilliseconds < 200)
                        count();
                }
                catch (Exception e) when (e.GetType().Name == "ScriptOutOfTimeException")
                {
                    stoppedAfter = watch.Elapsed.TotalMilliseconds;
                }
                handle.Dispose();
            });
            thread.Start();
            thread.Join();
            return stoppedAfter;
        }

        Assert.InRange(Run(20), 19, 150);
        Assert.Equal(-1, Run(1000));
    }
}
