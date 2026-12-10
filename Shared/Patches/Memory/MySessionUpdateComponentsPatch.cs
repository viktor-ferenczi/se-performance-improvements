using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.World;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game.Components;

namespace Shared.Patches
{
    // MySession.UpdateComponents walks the session components of each update phase (before
    // simulation, simulate, after simulation) every tick. They are kept in SortedSets, and
    // each walk of a SortedSet allocates the stack its enumerator walks the tree with: three
    // per tick, on every client and server.
    //
    // This walks a copy of each set instead, made again only when the set changes, in the same
    // order and with the same checks.
    [HarmonyPatch(typeof(MySession))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MySessionUpdateComponentsPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MySessionUpdateComponentsPatch),
            () => Config.Enabled && Config.FixMemory
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MySession.UpdateComponents))]
        [EnsureCode("1333ce7c")]
        private static bool UpdateComponentsPrefix(MySession __instance)
        {
            var phases = __instance.m_sessionComponentsForUpdate;
            if (phases.TryGetValue(1, out var set))
            {
                var items = SortedSetSnapshot<MySessionComponentBase>.Items(set, out var count);
                for (var i = 0; i < count; i++)
                {
                    var component = items[i];
                    if (component.UpdatedBeforeInit() || MySandboxGame.IsGameReady)
                        component.UpdateBeforeSimulation();
                }
            }

            if (MyMultiplayer.Static != null)
                MyMultiplayer.Static.ReplicationLayer.Simulate();

            if (phases.TryGetValue(2, out set))
            {
                var items = SortedSetSnapshot<MySessionComponentBase>.Items(set, out var count);
                for (var i = 0; i < count; i++)
                {
                    var component = items[i];
                    if (component.UpdatedBeforeInit() || MySandboxGame.IsGameReady)
                        component.Simulate();
                }
            }

            if (phases.TryGetValue(4, out set))
            {
                var items = SortedSetSnapshot<MySessionComponentBase>.Items(set, out var count);
                for (var i = 0; i < count; i++)
                {
                    var component = items[i];
                    if (component.UpdatedBeforeInit() || MySandboxGame.IsGameReady)
                        component.UpdateAfterSimulation();
                }
            }

            return false;
        }
    }
}
