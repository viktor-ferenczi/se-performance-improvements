using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
    public void PrepareCompilesWithoutRunning()
    {
        var methods = TypePrecompiler.NewMethods(typeof(Arriving), new HashSet<Type>(), _ => false);
        var prepared = TypePrecompiler.Prepare(methods, CancellationToken.None);
        Assert.Equal(methods.Count, prepared);
        Assert.Equal(0, TypePrecompiler.Prepare(methods, new CancellationToken(true)));
    }
}
