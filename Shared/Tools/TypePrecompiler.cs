using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Shared.Tools;

// Compiles every method of a type ahead of its first call, with RuntimeHelpers.PrepareMethod.
// Used for the classes of blocks and mod game logic a grid brings into the world (SE-2586).
public static class TypePrecompiler
{
    private const BindingFlags Declared =
        BindingFlags.DeclaredOnly
        | BindingFlags.Instance
        | BindingFlags.Static
        | BindingFlags.Public
        | BindingFlags.NonPublic;

    // The methods of the types and of their base types, up to the first one which is done
    // already or where stop says so, together with those of their nested types (the compiler
    // puts lambdas, closures and iterators there). With fieldDepth above zero the types of their
    // fields are walked the same way, to that depth: the components and helpers a block
    // creates. One list per level, nearest first, built only when the caller gets to it, so the
    // methods most likely to run first can be compiled first. The types walked are added to
    // done.
    public static IEnumerable<List<MethodBase>> Levels(
        IEnumerable<Type> types,
        HashSet<Type> done,
        Func<Type, bool> stop,
        int fieldDepth = 0
    )
    {
        var next = new List<Type>(types);
        for (var depth = 0; depth <= fieldDepth && next.Count != 0; depth++)
        {
            var methods = new List<MethodBase>();
            var walked = new List<Type>();
            foreach (var root in next)
            {
                for (var t = root; t != null && !stop(t) && done.Add(t); t = t.BaseType)
                {
                    walked.Add(t);
                    AddMethods(t, methods, done, walked);
                }
            }

            if (methods.Count != 0)
                yield return methods;

            next = new List<Type>();
            if (depth == fieldDepth)
                break;

            foreach (var t in walked)
            {
                foreach (var field in t.GetFields(Declared))
                {
                    var fieldType = field.FieldType;
                    if (HasCode(fieldType) && !done.Contains(fieldType))
                        next.Add(fieldType);
                }
            }
        }
    }

    public static List<MethodBase> NewMethods(
        Type type,
        HashSet<Type> done,
        Func<Type, bool> stop,
        int fieldDepth = 0
    ) => Levels(new[] { type }, done, stop, fieldDepth).SelectMany(level => level).ToList();

    // Classes and structs with methods of their own, not arrays, pointers, interfaces,
    // delegates, enums or primitives
    private static bool HasCode(Type type) =>
        !type.IsInterface
        && !type.IsArray
        && !type.IsPointer
        && !type.IsByRef
        && !type.IsEnum
        && !type.IsPrimitive
        && !typeof(Delegate).IsAssignableFrom(type);

    private static void AddMethods(
        Type type,
        List<MethodBase> methods,
        HashSet<Type> done,
        List<Type> walked
    )
    {
        // Open generic types can't be compiled without type arguments
        if (type.ContainsGenericParameters)
            return;

        foreach (var method in type.GetMethods(Declared))
        {
            if (CanPrepare(method))
                methods.Add(method);
        }

        // Not the static constructor: the runtime runs it at its own time
        foreach (var constructor in type.GetConstructors(Declared & ~BindingFlags.Static))
        {
            if (CanPrepare(constructor))
                methods.Add(constructor);
        }

        foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (done.Add(nested))
            {
                walked.Add(nested);
                AddMethods(nested, methods, done, walked);
            }
        }
    }

    private static bool CanPrepare(MethodBase method)
    {
        if (method.IsAbstract || method.ContainsGenericParameters)
            return false;

        if ((method.Attributes & MethodAttributes.PinvokeImpl) != 0)
            return false;

        var implementation = method.GetMethodImplementationFlags();
        return (
                implementation
                & (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime)
            ) == 0;
    }

    // Compiles the methods, in their order, on the calling thread and threads - 1 thread pool
    // threads. One which is compiled already costs a lookup. Returns how many compiled without
    // an error.
    public static int Prepare(
        IReadOnlyList<MethodBase> methods,
        CancellationToken cancel,
        int threads = 1
    )
    {
        var next = -1;
        var prepared = 0;

        void Run()
        {
            int i;
            while (
                !cancel.IsCancellationRequested
                && (i = Interlocked.Increment(ref next)) < methods.Count
            )
            {
                if (TryPrepare(methods[i]))
                    Interlocked.Increment(ref prepared);
            }
        }

        if (threads <= 1 || methods.Count < 100)
        {
            Run();
            return prepared;
        }

        using (var helpers = new CountdownEvent(threads - 1))
        {
            for (var k = 1; k < threads; k++)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        Run();
                    }
                    finally
                    {
                        helpers.Signal();
                    }
                });
            }

            Run();
            helpers.Wait();
        }

        return prepared;
    }

    private static bool TryPrepare(MethodBase method)
    {
        try
        {
            Prepare(method.MethodHandle, method.DeclaringType);
            return true;
        }
        catch (Exception)
        {
            // A missing dependency or a method the runtime won't compile on its own: it
            // compiles on its first call as before
            return false;
        }
    }

    // RuntimeHelpers.PrepareMethod, made to work for every method. On .NET it does nothing for
    // a method which has no stable entry point yet, like an interface method implemented by a
    // final (not overriding) method of a class, which is most of a block class's interface
    // properties and methods: the first call compiles those as if nothing had been prepared.
    // Asking for the function pointer first creates the entry point.
    public static void Prepare(RuntimeMethodHandle handle, Type declaringType)
    {
        handle.GetFunctionPointer();

        // A method of a closed generic class needs the class's type arguments
        if (declaringType != null && declaringType.IsGenericType)
            RuntimeHelpers.PrepareMethod(
                handle,
                Array.ConvertAll(declaringType.GetGenericArguments(), t => t.TypeHandle)
            );
        else
            RuntimeHelpers.PrepareMethod(handle);
    }
}
