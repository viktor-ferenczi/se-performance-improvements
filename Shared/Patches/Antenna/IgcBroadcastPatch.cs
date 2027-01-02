using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.SessionComponents;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game.Entity;

namespace Shared.Patches;

// Once per frame the game hands out the queued IGC broadcasts. For each sender and listener it
// asks whether the listener's grid hears one of the sender's antennas, and each question walks the
// whole relay network from the listener's grid. N programmable blocks broadcasting to each other
// cost N * N walks over N antennas.
//
// The network can't change while the messages are handed out, and the walk depends only on the
// listener's logical grid group and the sender's identity. So one walk per group and identity
// answers all questions of the frame.
//
// The results live only for that loop. The callbacks of the message listeners run after it in the
// same method, and their scripts may change antennas, so they get the game's own answer, like
// everything outside the method.
//
// The game hands out messages on the main thread. Another thread asking meanwhile gets the game's
// own answer, and so do other plugins' patches of UpdateBeforeSimulation.
[HarmonyPatch]
[SuppressMessage("ReSharper", "InconsistentNaming")]
[SuppressMessage("ReSharper", "UnusedMember.Local")]
[SuppressMessage("ReSharper", "UnusedType.Global")]
public static class IgcBroadcastPatch
{
    // Applied only while the option is on, see OptionalPatch
    private static readonly OptionalPatch Optional = new OptionalPatch(
        typeof(IgcBroadcastPatch),
        () => Common.Config.Enabled && Common.Config.FixIgcBroadcasts && GameCodeKnown.Value
    );

    private static bool Prepare() => Optional.Prepare();

    public static void Update() => Optional.Update();

    // Not EnsureCode, which turns off the whole plugin: if the game changes these methods, only
    // this fix stays off and the game's own code runs.
    private static readonly Lazy<bool> GameCodeKnown = new Lazy<bool>(() =>
        IsKnown(
            typeof(MyIGCSystemSessionComponent),
            nameof(MyIGCSystemSessionComponent.UpdateBeforeSimulation),
            "30f0fd22"
        )
        && IsKnown(
            typeof(MyAntennaSystem),
            nameof(MyAntennaSystem.CheckConnection),
            "da354bca",
            typeof(MyEntity),
            typeof(MyDataBroadcaster),
            typeof(long),
            typeof(bool)
        )
    );

    private static bool IsKnown(Type type, string name, string known, params Type[] arguments)
    {
        var found = AccessTools.DeclaredMethod(type, name, arguments)?.HashBody().ToString("x8");
        if (found == known)
            return true;

        Common.Logger.Warning(
            $"FixIgcBroadcasts stays off: the game's {type.Name}.{name} has changed (expected {known}, found {found ?? "no such method"})"
        );
        return false;
    }

    private static volatile bool forgetsBeforeCallbacks;

    // The thread handing out the messages, 0 while none does
    private static volatile int deliveryThread;

    // The antennas each grid group hears with the access rights of an identity
    private static readonly Dictionary<
        (object Group, long Identity),
        HashSet<MyDataBroadcaster>
    > Heard = new Dictionary<(object, long), HashSet<MyDataBroadcaster>>();

    private static readonly Stack<HashSet<MyDataBroadcaster>> Spare =
        new Stack<HashSet<MyDataBroadcaster>>();

    private static void Forget()
    {
        deliveryThread = 0;
        foreach (var heard in Heard.Values)
        {
            heard.Clear();
            Spare.Push(heard);
        }
        Heard.Clear();
    }

    [HarmonyPrefix]
    [HarmonyPriority(Priority.Last)]
    [HarmonyPatch(
        typeof(MyIGCSystemSessionComponent),
        nameof(MyIGCSystemSessionComponent.UpdateBeforeSimulation)
    )]
    private static void UpdateBeforeSimulationPrefix()
    {
        if (forgetsBeforeCallbacks)
            deliveryThread = Environment.CurrentManagedThreadId;
    }

    [HarmonyPostfix]
    [HarmonyPriority(Priority.First)]
    [HarmonyPatch(
        typeof(MyIGCSystemSessionComponent),
        nameof(MyIGCSystemSessionComponent.UpdateBeforeSimulation)
    )]
    private static void UpdateBeforeSimulationPostfix() => Forget();

    // For exceptions
    [HarmonyFinalizer]
    [HarmonyPatch(
        typeof(MyIGCSystemSessionComponent),
        nameof(MyIGCSystemSessionComponent.UpdateBeforeSimulation)
    )]
    private static void UpdateBeforeSimulationFinalizer() => Forget();

    // Forgets the results after the last message, before the callbacks. Not a patch of
    // InvokeSinglePendingCallback, which is small enough for the JIT to inline.
    [HarmonyTranspiler]
    [HarmonyPatch(
        typeof(MyIGCSystemSessionComponent),
        nameof(MyIGCSystemSessionComponent.UpdateBeforeSimulation)
    )]
    private static IEnumerable<CodeInstruction> UpdateBeforeSimulationTranspiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        var callbacks = AccessTools.Field(
            typeof(MyIGCSystemSessionComponent),
            nameof(MyIGCSystemSessionComponent.m_contextsWithPendingCallbacks)
        );
        var matcher = new CodeMatcher(instructions).MatchStartForward(
            new CodeMatch(OpCodes.Ldarg_0),
            new CodeMatch(OpCodes.Ldfld, callbacks)
        );
        forgetsBeforeCallbacks = matcher.IsValid;
        if (forgetsBeforeCallbacks)
            matcher.Insert(CodeInstruction.Call(typeof(IgcBroadcastPatch), nameof(Forget)));
        else
            Common.Logger.Warning(
                "FixIgcBroadcasts has no effect: another plugin changed MyIGCSystemSessionComponent.UpdateBeforeSimulation"
            );
        return matcher.InstructionEnumeration();
    }

    [HarmonyPrefix]
    [HarmonyPatch(
        typeof(MyAntennaSystem),
        nameof(MyAntennaSystem.CheckConnection),
        typeof(MyEntity),
        typeof(MyDataBroadcaster),
        typeof(long),
        typeof(bool)
    )]
    private static bool CheckConnectionPrefix(
        MyAntennaSystem __instance,
        MyEntity receivingEntity,
        MyDataBroadcaster broadcaster,
        long playerIdentityId,
        bool mutual,
        ref bool __result
    )
    {
        if (
            deliveryThread != Environment.CurrentManagedThreadId
            || mutual
            || broadcaster == null
            || receivingEntity is not MyCubeBlock block
        )
            return true;

        var grid = block.CubeGrid;
        var key = (
            (object)MyCubeGridGroups.Static.Logical.GetGroup(grid) ?? grid,
            playerIdentityId
        );
        if (!Heard.TryGetValue(key, out var heard))
        {
            heard = Spare.Count > 0 ? Spare.Pop() : new HashSet<MyDataBroadcaster>();
            __instance.GetAllRelayedBroadcasters(block, playerIdentityId, false, heard);
            Heard.Add(key, heard);
        }
        __result = heard.Contains(broadcaster);
        return false;
    }
}
