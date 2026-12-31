using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using HarmonyLib;
using Sandbox.Game.Entities.Blocks;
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
    // A large projection now starts once the one before it is in the world. Until then the game
    // hasn't counted its blocks to the player's limit, so a projector that is closed, switched off
    // or gets another blueprint while it waits leaves nothing to undo.
    [HarmonyPatch(typeof(MyProjectorBase))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class ProjectionBuildPatch
    {
        // Smaller ones start at once
        private const int LargeBlocks = 2000;

        // A build whose callback has failed never ends
        private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(60);

        private static IPluginConfig Config => Common.Config;

        private static readonly Queue<(MyProjectorBase Projector, MySession Session)> Waiting =
            new Queue<(MyProjectorBase, MySession)>();
        private static (MyProjectorBase Projector, MySession Session) building;
        private static readonly Stopwatch buildTime = new Stopwatch();
        private static int charged;
        private static bool starting;

        // First, so that Multigrid Projector reserves nothing for a projector that waits
        [HarmonyPatch("InitializeClipboard")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [EnsureCode("dcf7ea34")]
        private static bool InitializeClipboardPrefix(MyProjectorBase __instance, out int __state)
        {
            __state = __instance.IsActivating ? -1 : __instance.CubeGrid.BlocksPCU;
            if (starting || !Config.FixProjectionBuild)
                return true;

            var clipboard = __instance.m_clipboard;
            if (!clipboard.HasCopiedGrids() || clipboard.IsActive || __instance.IsActivating)
                return true;

            if (clipboard.CopiedGrids.Sum(grid => grid.CubeBlocks.Count) <= LargeBlocks)
                return true;

            lock (Waiting)
            {
                if (building.Projector == null)
                {
                    Begin(__instance);
                    return true;
                }

                if (Waiting.All(entry => entry.Projector != __instance))
                    Waiting.Enqueue((__instance, MySession.Static));

                return false;
            }
        }

        // What the game has charged the player: nothing if it refused, or if Multigrid Projector counts
        [HarmonyPatch("InitializeClipboard")]
        [HarmonyPostfix]
        private static void InitializeClipboardPostfix(MyProjectorBase __instance, int __state)
        {
            if (building.Projector == __instance && __state >= 0 && __instance.IsActivating)
                charged = __instance.CubeGrid.BlocksPCU - __state;
        }

        // Called in every frame, also while the option is off, so that none is left waiting
        public static void Update()
        {
            if (building.Projector == null || (building.Session == MySession.Static && !IsBuilt()))
                return;

            MyProjectorBase next = null;
            lock (Waiting)
            {
                building = default;
                while (next == null && Waiting.Count > 0)
                {
                    var (projector, session) = Waiting.Dequeue();

                    // One that is switched on later starts by itself
                    if (
                        session == MySession.Static
                        && !projector.MarkedForClose
                        && projector.IsWorking
                        && projector.TierCanProject
                    )
                        next = projector;
                }

                if (next == null)
                    return;

                Begin(next);
            }

            starting = true;
            try
            {
                next.InitializeClipboard();
            }
            finally
            {
                starting = false;
            }
        }

        private static void Begin(MyProjectorBase projector)
        {
            building = (projector, MySession.Static);
            buildTime.Restart();
        }

        // Also true when the game has refused to start it
        private static bool IsBuilt()
        {
            var projector = building.Projector;
            var clipboard = projector.m_clipboard;
            if (clipboard.m_isBeingAdded || !clipboard.ActivationTask.IsComplete)
            {
                if (buildTime.Elapsed < GiveUpAfter)
                    return false;

                Common.Logger.Warning(
                    $"The projection of projector {projector.EntityId} isn't ready after {GiveUpAfter.TotalSeconds} s, the next one starts"
                );
                return true;
            }

            // The game adds the grids of a projector that is gone, too. Nobody removes them, and the
            // player keeps being charged for them.
            if (projector.Closed && clipboard.IsActive)
            {
                clipboard.Deactivate();
                MySession
                    .Static.Players.TryGetIdentity(projector.BuiltBy)
                    ?.BlockLimits.DecreaseBlocksBuilt(
                        projector.BlockDefinition.GetLimitType(),
                        charged,
                        projector.CubeGrid,
                        modifyBlockCount: false
                    );
            }

            return true;
        }
    }
}
