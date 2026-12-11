using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Shared.Tools;
using Xunit;

namespace Tests.Shared.Tools;

public class TypePrecompilerTests
{
    public abstract class Root
    {
        public void RootMethod() { }
    }

    public class Seen : Root
    {
        public virtual int SeenMethod() => 1;
    }

    public class Arriving : Seen
    {
        private readonly Func<int, int> twice = x => x * 2;

        static Arriving() { }

        public override int SeenMethod() => twice(2);

        public static int Helper(int x) => x + 1;

        private int Property => 3;

        public T Generic<T>(T x) => x;

        public class Inner
        {
            public void InnerMethod() { }
        }

        public class OpenGeneric<T>
        {
            public void Method() { }
        }

        [DllImport("libc")]
        private static extern int getpid();
    }

    public class Component
    {
        private readonly Part part = new Part();

        public int Run() => part.Work();
    }

    public class Part
    {
        private readonly Deeper deeper = new Deeper();

        public int Work() => deeper.Value + 1;
    }

    public class Deeper
    {
        public int Value = 1;
    }

    public class Holder
    {
        private Component component = new Component();
        private System.Collections.Generic.List<Part> parts = new();
        private Action callback;
        private IDisposable handle;

        public int Use() => component.Run() + parts.Count;
    }

    public class Box<T>
    {
        public T Value;

        public T Get() => Value;
    }

    public class GenericHolder
    {
        private Box<string> strings = new Box<string>();
        private Box<int> ints = new Box<int>();

        public int Count() => ints.Get();
    }

    public interface IFresh
    {
        int Fresh();
    }

    // Untouched by any other test: plain PrepareMethod skips its interface method
    public sealed class FreshImpl : IFresh
    {
        private int x;

        public int Fresh() => x + 11;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CallFresh(IFresh fresh) => fresh.Fresh();

    public abstract class AbstractArriving : Seen
    {
        public abstract void Abstract();

        public void Concrete() { }
    }

    private static HashSet<string> Names(IEnumerable<MethodBase> methods) =>
        methods.Select(m => $"{m.DeclaringType!.Name}::{m.Name}").ToHashSet();

    [Fact]
    public void WalksUpToTheFirstDoneBaseClass()
    {
        var done = new HashSet<Type> { typeof(Seen) };
        var names = Names(TypePrecompiler.NewMethods(typeof(Arriving), done, _ => false));

        Assert.Contains("Arriving::SeenMethod", names);
        Assert.Contains("Arriving::Helper", names);
        Assert.Contains("Arriving::get_Property", names);
        Assert.Contains("Arriving::.ctor", names);
        Assert.Contains("Inner::InnerMethod", names);
        // The lambda lives in a compiler-generated nested class
        Assert.Contains(names, n => n.Contains("<.ctor>") || n.Contains("<>c"));
        Assert.DoesNotContain("Seen::SeenMethod", names);
        Assert.DoesNotContain("Root::RootMethod", names);
        // Not compilable on their own, and the static constructor runs at the runtime's time
        Assert.DoesNotContain("Arriving::Generic", names);
        Assert.DoesNotContain("OpenGeneric`1::Method", names);
        Assert.DoesNotContain("Arriving::getpid", names);
        Assert.DoesNotContain("Arriving::.cctor", names);

        Assert.Contains(typeof(Arriving), done);
        Assert.Contains(typeof(Arriving.Inner), done);
    }

    [Fact]
    public void StopsWhereToldAndSkipsAbstractMethods()
    {
        var done = new HashSet<Type>();
        var names = Names(
            TypePrecompiler.NewMethods(typeof(AbstractArriving), done, t => t == typeof(Root))
        );

        Assert.Contains("AbstractArriving::Concrete", names);
        Assert.Contains("Seen::SeenMethod", names);
        Assert.DoesNotContain("AbstractArriving::Abstract", names);
        Assert.DoesNotContain("Root::RootMethod", names);
        Assert.DoesNotContain(typeof(Root), done);
    }

    [Fact]
    public void ASecondArrivalOfTheSameClassHasNothingNew()
    {
        var done = new HashSet<Type>();
        Assert.NotEmpty(TypePrecompiler.NewMethods(typeof(Arriving), done, _ => false));
        Assert.Empty(TypePrecompiler.NewMethods(typeof(Arriving), done, _ => false));
    }

    [Fact]
    public void FollowsFieldTypesToTheGivenDepth()
    {
        bool Bcl(Type t) => t.Assembly == typeof(object).Assembly;

        var shallow = Names(TypePrecompiler.NewMethods(typeof(Holder), new HashSet<Type>(), Bcl));
        Assert.Contains("Holder::Use", shallow);
        Assert.DoesNotContain("Component::Run", shallow);

        var done = new HashSet<Type>();
        var deep = Names(TypePrecompiler.NewMethods(typeof(Holder), done, Bcl, fieldDepth: 2));
        Assert.Contains("Component::Run", deep);
        Assert.Contains("Part::Work", deep);
        Assert.DoesNotContain("Deeper::.ctor", deep);
        // The runtime's own classes and delegates and interfaces are not followed
        Assert.DoesNotContain(typeof(System.Collections.Generic.List<Part>), done);
        Assert.DoesNotContain(typeof(Action), done);
    }

    [Fact]
    public void PreparesMethodsOfClosedGenericClasses()
    {
        var methods = TypePrecompiler.NewMethods(
            typeof(GenericHolder),
            new HashSet<Type>(),
            _ => false,
            fieldDepth: 1
        );
        var names = Names(methods);
        Assert.Contains("Box`1::Get", names);
        Assert.Equal(methods.Count, TypePrecompiler.Prepare(methods, CancellationToken.None));
    }

    [Fact]
    public void LevelsListTheTypesBeforeTheirFields()
    {
        bool Bcl(Type t) => t.Assembly == typeof(object).Assembly;
        var levels = TypePrecompiler
            .Levels(new[] { typeof(Holder), typeof(GenericHolder) }, new HashSet<Type>(), Bcl, 2)
            .Select(Names)
            .ToList();

        Assert.Equal(3, levels.Count);
        Assert.Contains("Holder::Use", levels[0]);
        Assert.Contains("GenericHolder::Count", levels[0]);
        Assert.Contains("Component::Run", levels[1]);
        Assert.Contains("Box`1::Get", levels[1]);
        Assert.Contains("Part::Work", levels[2]);
    }

    [Fact]
    public void PrepareOnSeveralThreadsCompilesEveryMethodOnce()
    {
        var methods = TypePrecompiler.NewMethods(
            typeof(System.Xml.XmlDocument),
            new HashSet<Type>(),
            _ => false
        );
        Assert.True(methods.Count > 100);
        var prepared = TypePrecompiler.Prepare(methods, CancellationToken.None, threads: 4);
        Assert.InRange(prepared, methods.Count * 9 / 10, methods.Count);
    }

    [Fact]
    public void PreparesInterfaceMethodsImplementedByFinalMethods()
    {
        RuntimeHelpers.PrepareMethod(
            typeof(TypePrecompilerTests)
                .GetMethod(nameof(CallFresh), BindingFlags.NonPublic | BindingFlags.Static)!
                .MethodHandle
        );
        var fresh = new FreshImpl();
        var method = typeof(FreshImpl).GetMethod(nameof(FreshImpl.Fresh))!;
        Assert.True(method.IsFinal && method.IsVirtual);

        var before = JitInfo.GetCompiledMethodCount(true);
        TypePrecompiler.Prepare(method.MethodHandle, typeof(FreshImpl));
        Assert.Equal(1, JitInfo.GetCompiledMethodCount(true) - before);

        before = JitInfo.GetCompiledMethodCount(true);
        Assert.Equal(11, CallFresh(fresh));
        Assert.Equal(0, JitInfo.GetCompiledMethodCount(true) - before);
    }

    [Fact]
    public void PrepareCompilesWithoutRunning()
    {
        var methods = TypePrecompiler.NewMethods(typeof(Arriving), new HashSet<Type>(), _ => false);
        var prepared = TypePrecompiler.Prepare(methods, CancellationToken.None);
        Assert.Equal(methods.Count, prepared);
        Assert.Equal(0, TypePrecompiler.Prepare(methods, new CancellationToken(true)));
    }
}
