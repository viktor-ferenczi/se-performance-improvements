using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Game.Multiplayer;
using ServerPlugin.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game;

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
        FactionTagComparer.Install(ref __instance.m_factionDefinitionsByTag);

    [HarmonyPostfix]
    [HarmonyPatch(typeof(MyFactionCollection), MethodType.Constructor)]
    [EnsureCode("97b9c311")]
    private static void Factions(MyFactionCollection __instance) =>
        FactionTagComparer.Install(ref __instance.m_factionsByTag);

    // Read the base field so we don't trigger MyDefinitionManager's static
    // constructor. Later definition sets still go through the postfix above.
    internal static void InstallExistingDefinitions()
    {
        if (
            !Prepare()
            || MyDefinitionManagerBase.Static?.Definitions
                is not MyDefinitionManager.DefinitionSet set
        )
            return;

        FactionTagComparer.Install(ref set.m_factionDefinitionsByTag);
        var index = set.m_factionDefinitionsByTag;
        if (!ReferenceEquals(index.Comparer, FactionTagComparer.Instance))
            Common.Logger.Warning(
                $"Kept the existing faction definition index ({index.Count} entries, {index.Comparer.GetType().FullName}). Faction tag hashes are not cached for this index."
            );
    }
}
