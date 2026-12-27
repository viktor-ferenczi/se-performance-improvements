// Not tested on .NET Framework, so it is left out there
#if NETCOREAPP
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Sandbox.Game.World;
using Shared.Plugin;
using VRage.Scripting;

namespace ClientPlugin.Patches;

// Contributed by Fabi_137 (SE Join Loader).
//
// MyScriptManager.Compile reads the script files of a mod and adapts their text to API changes,
// one after the other on the game thread. This runs the game's own function for each file on
// several threads. The scripts keep their order, which the compilation cache key depends on.
// ReSharper disable once UnusedType.Global
[HarmonyPatch(typeof(MyScriptManager))]
internal static class ParallelModScriptsPatch
{
    // ReSharper disable once UnusedMember.Local
    [HarmonyTranspiler]
    [HarmonyPatch("Compile")]
    private static IEnumerable<CodeInstruction> CompileTranspiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        var code = instructions.ToList();
        var select = code.Find(i =>
            i.operand is MethodInfo { Name: nameof(Enumerable.Select) } method
            && method.DeclaringType == typeof(Enumerable)
            && method.ReturnType == typeof(IEnumerable<Script>)
        );
        if (select == null)
            Common.Logger.Warning("Reading mod scripts in parallel is off: the game has changed");
        else
            select.operand = AccessTools.Method(typeof(ParallelModScriptsPatch), nameof(Read));
        return code;
    }

    private static IEnumerable<Script> Read(IEnumerable<string> files, Func<string, Script> read)
    {
        var config = Config.Current;
        return config.Enabled && config.ReadModScriptsInParallel
            ? ParallelReader.Read(files, read)
            : files.Select(read);
    }
}
#endif
