using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Shared.Patches;

// Decides from a compiled script's IL whether the script can run on a worker thread (SE-626).
//
// Every method the script calls is looked up: one of the game's (not of the .NET libraries or
// of the script itself) must have the pass, queue or standin policy, unless its type is plain
// data (a value type, VRageMath, the ini and command line parsers). A call on a game object the
// script holds without a proxy must also not hand out one it could use through a script
// interface (DIS-0170). A script calling anything else keeps running on the main thread. The
// mechanisms (StandIn) the policies of its calls rely on are collected in Needs: the script runs
// on a worker thread only while all of them are on.
// Every PB loads its own copy of a script's assembly, so the results are kept by a hash of the
// script's source when the caller knows it: the IL is read once per distinct script.
public static class ScriptEligibility
{
    public sealed class Result
    {
        public bool OffMain;

        // The members that keep the script on the main thread, at most MaxListed of them
        public string[] Blocking;

        // Whether the script reads MyGridProgram.IGC
        public bool UsesIgc;

        // The mechanisms the script needs on a worker thread
        public StandIn Needs;

        // The members needing them, at most MaxListed per mechanism, like "Terminal: GetProperty"
        public string[] Needing;

        // How long the scan took
        public double Milliseconds;
    }

    private const int MaxListed = 5;

    private static readonly ConditionalWeakTable<Assembly, Result> Results =
        new ConditionalWeakTable<Assembly, Result>();

    // Value types with methods that act on game objects; every other value type is plain data
    private static readonly HashSet<string> GameValueTypes = new HashSet<string>
    {
        "VRage.Game.GUI.TextPanel.MySpriteDrawFrame",
    };

    // Classes of plain data or parsers, used freely. MemorySafeTypes are the collections the
    // game's compiler puts in place of the .NET ones in scripts; they count memory through the
    // per-thread counter and size types through a ConcurrentDictionary.
    private static readonly string[] PlainNamespaces =
    {
        "VRageMath",
        "VRage.Game.ModAPI.Ingame.Utilities",
        "VRage.Scripting.MemorySafeTypes",
    };

    // Results by the SHA-256 of the script source, kept while the game runs
    private static readonly Dictionary<string, Result> BySource = new Dictionary<string, Result>();

    public static Result Of(Assembly assembly, string source = null) =>
        Results.GetValue(assembly, a => source == null ? Scan(a) : OfSource(a, source));

    private static Result OfSource(Assembly assembly, string source)
    {
        string key;
        using (var sha = SHA256.Create())
            key = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(source)));
        lock (BySource)
        {
            if (!BySource.TryGetValue(key, out var result))
                BySource[key] = result = Scan(assembly);
            return result;
        }
    }

    // The number of scans so far, to tell a scan from a cached result
    public static int Scans;

    private static Result Scan(Assembly assembly)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Interlocked.Increment(ref Scans);
        var blocking = new SortedSet<string>();
        var needing = new SortedDictionary<StandIn, SortedSet<string>>();
        var needs = StandIn.None;
        var usesIgc = false;
        try
        {
            foreach (var type in assembly.GetTypes())
            foreach (
                var method in type.GetMethods(Everything)
                    .Cast<MethodBase>()
                    .Concat(type.GetConstructors(Everything))
            )
            {
                if (method.DeclaringType != type)
                    continue;
                foreach (var called in Calls(method))
                {
                    usesIgc |=
                        called.Name == "get_IGC"
                        && called.DeclaringType?.FullName == "Sandbox.ModAPI.Ingame.MyGridProgram";
                    if (!Allowed(called, assembly, out var calledNeeds))
                        blocking.Add(
                            $"{ScriptPolicy.TypeName(called.DeclaringType)}.{called.Name}"
                        );
                    else if (calledNeeds != StandIn.None)
                    {
                        needs |= calledNeeds;
                        if (!needing.TryGetValue(calledNeeds, out var members))
                            needing[calledNeeds] = members = new SortedSet<string>();
                        members.Add($"{called.DeclaringType.Name}.{called.Name}");
                    }
                }
            }
        }
        catch (Exception e)
        {
            blocking.Add($"(unreadable: {e.GetType().Name})");
        }

        return new Result
        {
            OffMain = blocking.Count == 0,
            Blocking = blocking.Take(MaxListed).ToArray(),
            UsesIgc = usesIgc,
            Needs = needs,
            Needing = needing
                .Select(n => $"{n.Key}: {string.Join(", ", n.Value.Take(MaxListed))}")
                .ToArray(),
            Milliseconds = watch.Elapsed.TotalMilliseconds,
        };
    }

    private const BindingFlags Everything =
        BindingFlags.Public
        | BindingFlags.NonPublic
        | BindingFlags.Instance
        | BindingFlags.Static
        | BindingFlags.DeclaredOnly;

    private static bool Allowed(MethodBase called, Assembly script, out StandIn needs)
    {
        needs = StandIn.None;
        var type = called.DeclaringType;
        if (type == null || type.Assembly == script || IsLibrary(type.Assembly))
            return true;

        var name = ScriptPolicy.TypeName(type);
        if (type.IsValueType && !GameValueTypes.Contains(name))
            return true;
        if (
            PlainNamespaces.Any(ns =>
                type.Namespace == ns || type.Namespace?.StartsWith(ns + ".") == true
            )
        )
            return true;
        // The script's own base class: Echo, Storage and the roots, which hand out proxies
        if (name == "Sandbox.ModAPI.Ingame.MyGridProgram")
            return true;
        // The instruction counting the game compiles into every script, per thread with
        // FixScriptCounter, which the parallel phase needs anyway
        if (name.StartsWith("VRage.Library.Compiler.IlInjector"))
            return true;
        // Since 1.211.017 the compiler sends static Regex calls and Regex constructors with a
        // timeout to this wrapper, which caps the match timeout (RegexTimeoutRewriter). It is
        // stateless over the thread-safe BCL Regex. Only this type: ModPerfCounter shares its
        // namespace.
        if (name == "VRage.Scripting.CompilerMethods.MyScriptRegex")
            return true;

        var policy = called is MethodInfo method
            ? ScriptProxies.PolicyOf(method)
            : ScriptPolicy.Of(called);
        if (policy == MemberPolicy.Main || HandsOutRawScriptObjects(called))
            return false;
        needs = ScriptPolicy.NeedsOf(called);
        return true;
    }

    // Whether a call on a game object the script holds without a proxy can give the script a game
    // object it may use through a script interface, past the proxies (DIS-0170). The script gets
    // such raw objects from members typed by a game class or by an interface that is no script
    // interface, like the component container of IMyEntity.Components. Their instance methods
    // return raw objects too: TryGet<IMyDestroyBlockComponent> hands out the separation charge's
    // component itself, and Detach on it runs the game's detach on the worker thread.
    // Static members are not covered: the table allows them only over proxied arguments.
    private static bool HandsOutRawScriptObjects(MethodBase called)
    {
        if (
            called.IsStatic
            || called.IsConstructor
            || called.DeclaringType.IsInterface
                && ScriptProxies.IsScriptInterface(called.DeclaringType)
        )
            return false;
        return called is MethodInfo method && MayHoldScriptObject(method.ReturnType)
            || called
                .GetParameters()
                .Any(p => p.ParameterType.IsByRef && MayHoldScriptObject(p.ParameterType));
    }

    // A value of this type may be a game object with script interfaces: a type parameter, object,
    // an interface, an abstract class (MyComponentBase) or a class with script interfaces. A
    // concrete game class without any (MyResourceSinkComponent) is used through its own members,
    // which the scan looks up one by one.
    private static bool MayHoldScriptObject(Type type)
    {
        if (type.IsByRef)
            type = type.GetElementType();
        if (type.IsGenericParameter)
            return true;
        if (type.IsValueType || type == typeof(string))
            return false;
        return type == typeof(object)
            || type.IsInterface
            || type.IsAbstract
            || type.GetInterfaces().Any(ScriptProxies.IsScriptInterface);
    }

    private static bool IsLibrary(Assembly assembly)
    {
        var name = assembly.GetName().Name;
        return name == "mscorlib"
            || name == "netstandard"
            || name == "System"
            || name.StartsWith("System.")
            || name.StartsWith("Microsoft.");
    }

    // The methods a method body refers to: calls, constructors and delegate targets
    public static IEnumerable<MethodBase> Calls(MethodBase method)
    {
        var body = method.GetMethodBody()?.GetILAsByteArray();
        if (body == null)
            yield break;

        var typeArgs =
            method.DeclaringType?.IsGenericType == true
                ? method.DeclaringType.GetGenericArguments()
                : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var module = method.Module;

        for (var i = 0; i < body.Length; )
        {
            OpCode op;
            if (body[i] == 0xFE)
            {
                op = TwoByte[body[i + 1]];
                i += 2;
            }
            else
            {
                op = OneByte[body[i]];
                i += 1;
            }

            if (op.OperandType == OperandType.InlineMethod)
            {
                // A call the resolver cannot bind throws, and the scan counts the script as blocked
                yield return module.ResolveMethod(
                    BitConverter.ToInt32(body, i),
                    typeArgs,
                    methodArgs
                );
            }
            i += OperandSize(op, body, i);
        }
    }

    private static int OperandSize(OpCode op, byte[] body, int at)
    {
        switch (op.OperandType)
        {
            case OperandType.InlineNone:
                return 0;
            case OperandType.ShortInlineBrTarget:
            case OperandType.ShortInlineI:
            case OperandType.ShortInlineVar:
                return 1;
            case OperandType.InlineVar:
                return 2;
            case OperandType.InlineI8:
            case OperandType.InlineR:
                return 8;
            case OperandType.InlineSwitch:
                return 4 + 4 * BitConverter.ToInt32(body, at);
            default:
                return 4;
        }
    }

    private static readonly OpCode[] OneByte = new OpCode[256];
    private static readonly OpCode[] TwoByte = new OpCode[256];

    static ScriptEligibility()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var op = (OpCode)field.GetValue(null);
            var value = (ushort)op.Value;
            if (op.Size == 1)
                OneByte[value] = op;
            else
                TwoByte[value & 0xFF] = op;
        }
    }
}
