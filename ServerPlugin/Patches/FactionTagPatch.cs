using System;
using System.Collections.Generic;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using ServerPlugin.Config;
using Shared.Plugin;
using Shared.Tools;

namespace ServerPlugin.Patches;

[HarmonyPatch]
internal static class FactionTagPatch
{
    private static bool Prepare() =>
        Common.Config is PerformanceConfig { Enabled: true, CacheFactionTagHashes: true };

    [HarmonyPostfix]
    [HarmonyPatch(typeof(MyDefinitionManager.DefinitionSet), MethodType.Constructor)]
    [EnsureCode("9aceb886")]
    private static void Definitions(MyDefinitionManager.DefinitionSet __instance) =>
        Install(ref __instance.m_factionDefinitionsByTag);

    [HarmonyPostfix]
    [HarmonyPatch(typeof(MyFactionCollection), MethodType.Constructor)]
    [EnsureCode("97b9c311")]
    private static void Factions(MyFactionCollection __instance) =>
        Install(ref __instance.m_factionsByTag);

    private static void Install<T>(ref Dictionary<string, T> index)
    {
        if (
            index.Count == 0
            && ReferenceEquals(index.Comparer, StringComparer.InvariantCultureIgnoreCase)
        )
            index = new Dictionary<string, T>(FactionTagComparer.Instance);
    }
}
