using System;
using System.Collections.Generic;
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

    // The methods of the type and of its base types, up to the first one which is done already
    // or where stop says so, together with those of their nested types (the compiler puts
    // lambdas, closures and iterators there). The types walked are added to done.
    public static List<MethodBase> NewMethods(Type type, HashSet<Type> done, Func<Type, bool> stop)
    {
        var methods = new List<MethodBase>();
        for (var t = type; t != null && !stop(t) && done.Add(t); t = t.BaseType)
            AddMethods(t, methods, done);
        return methods;
    }

    private static void AddMethods(Type type, List<MethodBase> methods, HashSet<Type> done)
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
                AddMethods(nested, methods, done);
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

    // Compiles the methods; one which is compiled already costs a lookup. Returns how many
    // compiled without an error.
    public static int Prepare(IEnumerable<MethodBase> methods, CancellationToken cancel)
    {
        var prepared = 0;
        foreach (var method in methods)
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                RuntimeHelpers.PrepareMethod(method.MethodHandle);
                prepared++;
            }
            catch (Exception)
            {
                // A missing dependency or a method the runtime won't compile on its own: it
                // compiles on its first call as before
            }
        }

        return prepared;
    }
}
