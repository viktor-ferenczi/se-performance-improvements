using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Shared.Tools;

// A script compiler for one queued request: the shared one with its own copy of the conditional
// symbols. Pulsar adds and removes symbols around each client mod while the workers still compile
// other mods, so the shared set can't be read there (DIS-275). Everything that takes the symbols
// from the compiler instance, such as the cache key and other plugins' patches, sees the copy.
// Take it on the thread that submits the request.
internal static class SymbolSnapshot<TCompiler>
    where TCompiler : class
{
    private static readonly Func<object, object> Clone = AccessTools.MethodDelegate<
        Func<object, object>
    >(AccessTools.Method(typeof(object), nameof(MemberwiseClone)));

    private static readonly FieldInfo Symbols =
        AccessTools.Field(typeof(TCompiler), "m_conditionalCompilationSymbols")
        ?? throw new MissingFieldException(
            typeof(TCompiler).Name,
            "m_conditionalCompilationSymbols"
        );

    internal static TCompiler Take(TCompiler compiler)
    {
        var copy = (TCompiler)Clone(compiler);
        Symbols.SetValue(copy, new HashSet<string>((HashSet<string>)Symbols.GetValue(compiler)));
        return copy;
    }
}
