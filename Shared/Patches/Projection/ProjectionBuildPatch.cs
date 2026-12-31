using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using HarmonyLib;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;

namespace Shared.Patches
{
    // Large projections are built one after the other (SE-3385)
    //
    // The projectors of a base that is loaded all start their projections in the same frame. The
    // grids are made on worker threads, but each is added to the world on the game thread, and all
    // of them were added in one frame. A base with a dozen large blueprints stopped the game for
    // seconds.
    //
    // A large projection now starts once the one before it is in the world. Until then its
    // projector counts as activating, as it does while the worker makes the grid, and it saves its
    // blueprint as always. Multigrid Projector activates its projections by the same method.
    [HarmonyPatch(typeof(MyProjectorClipboard))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class ProjectionBuildPatch
    {
        // Smaller ones start at once
        private const int LargeBlocks = 2000;

        private static IPluginConfig Config => Common.Config;

        private static readonly Queue<(MyProjectorClipboard Clipboard, Action Callback)> Waiting =
            new Queue<(MyProjectorClipboard, Action)>();
        private static MyProjectorClipboard building;
        private static MySession session;
        private static bool starting;

        [HarmonyPatch(nameof(MyProjectorClipboard.Activate))]
        [HarmonyPrefix]
        [EnsureCode("b1bc7f3f")]
        private static bool ActivatePrefix(MyProjectorClipboard __instance, Action callback)
        {
            if (starting || !Config.FixProjectionBuild)
                return true;

            if (__instance.CopiedGrids.Sum(grid => grid.CubeBlocks.Count) <= LargeBlocks)
                return true;

            lock (Waiting)
            {
                if (building == null)
                {
                    building = __instance;
                    session = MySession.Static;
                    return true;
                }

                Waiting.Enqueue((__instance, callback));
                return false;
            }
        }

        // Called in every frame, also while the option is off, so that none is left waiting
        public static void Update()
        {
            if (building == null)
                return;

            // A session that ends can leave its last activation unfinished
            if (session == MySession.Static)
            {
                if (building.m_isBeingAdded || !building.ActivationTask.IsComplete)
                    return;

                // The game adds the grids of a projector that is gone, too, and nobody closes them
                if (building.Projector.Closed)
                    building.Deactivate();
            }

            Action callback = null;
            lock (Waiting)
            {
                building = null;
                while (building == null && Waiting.Count > 0)
                {
                    var next = Waiting.Dequeue();
                    var projector = next.Clipboard.Projector;
                    if (
                        projector.MarkedForClose
                        || projector.Closed
                        || !next.Clipboard.HasGridsLoaded()
                    )
                    {
                        projector.IsActivating = false;
                        continue;
                    }

                    building = next.Clipboard;
                    session = MySession.Static;
                    callback = next.Callback;
                }
            }

            if (building == null)
                return;

            starting = true;
            try
            {
                building.Activate(callback);
            }
            finally
            {
                starting = false;
            }
        }
    }
}
