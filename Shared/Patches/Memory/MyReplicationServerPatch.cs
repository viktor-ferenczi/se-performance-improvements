using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.Network;

namespace Shared.Patches
{
    // The replication server (dedicated server and the host of a multiplayer game) walks all
    // its clients for every state group marked dirty in the tick
    // (MyReplicationServer.ApplyDirtyGroups). Each walk is a foreach over a
    // ConcurrentDictionary, which allocates an enumerator, so a world with many changing
    // blocks (inventories, production) allocates one per changed group per tick, also when
    // no player is connected.
    //
    // This takes the clients once per call into a reused list and walks that for every
    // group. The client types are internal to VRage, so a transpiler swaps the dictionary's
    // GetEnumerator for the reused enumerator, typed by reflection.
    [HarmonyPatch(typeof(MyReplicationServer))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyReplicationServerPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyReplicationServerPatch),
            () => Config.Enabled && Config.FixMemory
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        [HarmonyPrefix]
        [HarmonyPatch("ApplyDirtyGroups")]
        [EnsureCode("7ac30215")]
        private static void ApplyDirtyGroupsPrefix() => ReusedSnapshot.NewPass();

        [HarmonyTranspiler]
        [HarmonyPatch("ApplyDirtyGroups")]
        [EnsureCode("7ac30215")]
        private static IEnumerable<CodeInstruction> ApplyDirtyGroupsTranspiler(
            IEnumerable<CodeInstruction> instructions,
            MethodBase patchedMethod
        )
        {
            var il = instructions.ToList();
            il.RecordOriginalCode(patchedMethod);

            var i = il.FindIndex(ci =>
                ci.opcode == OpCodes.Callvirt
                && ci.operand is MethodInfo { Name: "GetEnumerator" } m
                && m.DeclaringType is { IsGenericType: true } t
                && t.GetGenericTypeDefinition() == typeof(ConcurrentDictionary<,>)
            );
            if (i < 0)
                throw new CodeInstructionNotFound("ConcurrentDictionary.GetEnumerator");

            var args = ((MethodInfo)il[i].operand).DeclaringType!.GetGenericArguments();
            il[i].opcode = OpCodes.Call;
            il[i].operand = typeof(ReusedSnapshot<,>)
                .MakeGenericType(args)
                .GetMethod(nameof(ReusedSnapshot<int, int>.Enumerate));

            il.RecordPatchedCode(patchedMethod);
            return il;
        }
    }
}
