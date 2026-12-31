using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using HarmonyLib;
using Sandbox.Game.Entities;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage;
using VRage.Game.Entity;

namespace Shared.Patches
{
    // Large projections are deleted one per frame (SE-3385)
    //
    // The projections of a deleted base are all deleted in the frame after it. Each of them is a
    // grid with all its blocks, so a base with a dozen large blueprints stopped the game for
    // seconds. The ones over the budget now stay in the game's list of entities to delete, for
    // the next frame.
    //
    // Only projections wait. Another grid can come back with the same ids at any time, so those
    // have to be free at once. The ids of a projection are its own, and like every entity marked
    // for close it isn't updated or saved anymore.
    //
    // MyEntityCreationThread.ConsumeResult calls the deletion until the list is empty. Then all of
    // them go in that frame, as before.
    [HarmonyPatch(typeof(MyEntities))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class ProjectionDeletePatch
    {
        // Small projections are deleted together up to this many blocks (about 0.1 s)
        private const int BlocksPerFrame = 2000;

        private static IPluginConfig Config => Common.Config;

        [HarmonyPatch(nameof(MyEntities.DeleteRememberedEntities))]
        [HarmonyPrefix]
        [EnsureCode("f9ee612a")]
        private static void DeleteRememberedEntitiesPrefix(out List<MyEntity> __state)
        {
            __state = null;
            if (!Config.FixProjectionDelete || MyEntities.m_entitiesToDelete.Count < 2)
                return;

            int blocks = 0;
            using (MyEntities.EntityMarkForCloseLock.AcquireExclusiveUsing())
            {
                foreach (var grid in MyEntities.m_entitiesToDelete.OfType<MyCubeGrid>())
                {
                    if (!grid.IsPreview)
                        continue;

                    // The first one always goes, however large it is
                    bool first = blocks == 0;
                    blocks += grid.BlocksCount;
                    if (!first && blocks > BlocksPerFrame)
                        (__state ??= new List<MyEntity>()).Add(grid);
                }

                if (__state != null)
                    MyEntities.m_entitiesToDelete.ExceptWith(__state);
            }
        }

        // The game has swapped its two lists: this is the one for the next frame. A finalizer, so
        // that none is lost when a deletion fails.
        [HarmonyPatch(nameof(MyEntities.DeleteRememberedEntities))]
        [HarmonyFinalizer]
        private static void DeleteRememberedEntitiesFinalizer(List<MyEntity> __state)
        {
            if (__state == null)
                return;

            using (MyEntities.EntityMarkForCloseLock.AcquireExclusiveUsing())
                MyEntities.m_entitiesToDelete.UnionWith(__state.Where(grid => !grid.Closed));
        }
    }
}
