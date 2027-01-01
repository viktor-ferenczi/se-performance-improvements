using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using HarmonyLib;
using Havok;
using Sandbox;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using Shared.Config;
using Shared.Logging;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game;

namespace Shared.Patches.Entities
{
    // Builds the grids that MyEntities.CreateFromObjectBuilderParallel creates (blueprints and
    // grids placed with the cube builder, mods and scripts through the Mod API, encounters, the
    // pirate base trigger) in the background, without stopping the game until each is built
    // (SE-2835).
    //
    // The game runs that init on a parallel task, but before every parallel entity update it
    // waits until all such inits have finished (MyEntities.DrainOutstandingEntityInitWork,
    // Keen's fix for SE-31669: no init code may run while a parallel update reads the
    // entities). Measured on a server, the init of a 10438-block station takes 410 ms (266 ms of
    // it the physics shape), and the game thread spends nearly all of it in that wait: a 420 ms
    // frame. Adding the built grid to the scene takes 15 ms.
    //
    // This keeps Keen's rule and drops the wait. Grid inits run one at a time on a thread of
    // their own. Before a parallel update the game thread closes a gate, and the builder stops at
    // the next safe point: before the next block is added to the grid, before the next block's
    // physics shapes are collected, before the next cube's edges are updated. Each of these
    // points is between two blocks, where the builder holds no lock and the last block's init
    // is complete. The game thread waits only until the builder got there, then runs the
    // parallel update, then opens the gate. So no init code runs during a parallel update, as
    // in vanilla, but the init proceeds between the parallel updates of the following frames
    // instead of in one frame. The other inits (missiles, floating objects, meteors) keep the
    // vanilla path and its wait, which is short for them.
    //
    // The builder is a dedicated thread, not a parallel task: a parked init on a parallel worker
    // would block that worker, and the game thread could pick up a queued init while it helps
    // with the parallel update and wait for itself. One thread also means one grid init at a
    // time, while vanilla runs several at once next to each other: mods keep static state in
    // block inits that assumes one builder (found by the cluster's staged import, SE-1313).
    //
    // Grids created together enter the world together, as in vanilla, where the wait finished
    // all of them in the same tick. A rotor, hinge or piston base whose head isn't in the world
    // yet in its first update forgets the head for good (SE-3213): the subgrid came loose, and
    // Multigrid Projector then built a second head next to it. The grids requested before the
    // game thread next runs its invoke queue make up one batch, and the whole batch is added
    // once its last grid is built.
    [HarmonyPatch]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    public static class BackgroundGridInit
    {
        private static IPluginConfig Config => Common.Config;
        private static IPluginLogger Log => Common.Logger;

        // Applied at startup only. Taking the patches off at runtime could leave the builder in
        // the middle of an init with no gate closing before the next parallel update.
        private static bool Prepare() => Config.Enabled && Config.BackgroundGridInit;

        private static readonly AccessTools.FieldRef<int> OutstandingInitWork =
            AccessTools.StaticFieldRefAccess<int>(
                AccessTools.Field(typeof(MyEntities), "m_outstandingEntityInitWork")
            );

        private static readonly BlockingCollection<List<MyEntities.InitEntityData>> Queue =
            new BlockingCollection<List<MyEntities.InitEntityData>>();

        private static readonly GridBatches<MyEntities.InitEntityData> Batches =
            new GridBatches<MyEntities.InitEntityData>(
                call => MySandboxGame.Static.Invoke(call, "BackgroundGridInit"),
                QueueBatch
            );

        private static Thread builder;

        // Replaces the start of a parallel init for grids. The caller counted the init as
        // outstanding; it is not, as the update waits for the builder at the gate instead.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(MyEntities), "KickoffInitWorker")]
        [EnsureCode("3abf578e")]
        private static bool KickoffInitWorkerPrefix(MyEntities.InitEntityData initData)
        {
            if (!(initData.m_entity is MyCubeGrid))
                return true;

            Interlocked.Decrement(ref OutstandingInitWork());
            Batches.Add(initData, MySession.Static);
            return false;
        }

        // Game thread
        private static void QueueBatch(List<MyEntities.InitEntityData> grids)
        {
            if (builder == null)
            {
                builder = new Thread(Build) { Name = "Grid builder", IsBackground = true };
                builder.Start();
            }
            Queue.Add(grids);
        }

        // Called right before each parallel update, which then waits for the vanilla inits
        [HarmonyPrefix]
        [HarmonyPatch(typeof(MyEntities), "DrainOutstandingEntityInitWork")]
        [EnsureCode("f82e19f2")]
        private static void DrainOutstandingEntityInitWorkPrefix() => InitGate.Close();

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(MyParallelEntityUpdateOrchestrator), "PerformParallelUpdate")]
        [EnsureCode("6f2cc0ac")]
        private static void PerformParallelUpdateFinalizer() => InitGate.Open();

        [HarmonyPrefix]
        [HarmonyPatch(
            typeof(MyCubeGrid),
            "AddBlock",
            typeof(MyObjectBuilder_CubeBlock),
            typeof(bool)
        )]
        private static void AddBlockPrefix() => InitGate.SafePoint();

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MyCubeBlockCollector), "CollectBlock")]
        private static void CollectBlockPrefix() => InitGate.SafePoint();

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MyCubeGrid), "UpdateParts")]
        private static void UpdatePartsPrefix() => InitGate.SafePoint();

        private static void Build()
        {
            HkBaseSystem.InitThread(Thread.CurrentThread.Name);
            foreach (var grids in Queue.GetConsumingEnumerable())
            {
                grids.RemoveAll(initData => !InitGrid(initData));
                if (grids.Count == 0)
                    continue;
                MySandboxGame.Static.Invoke(
                    () => grids.ForEach(initData => initData.OnEntityInitialized()),
                    "BackgroundGridInit"
                );
            }
        }

        // As MyEntities.KickoffInitWorker does it on a parallel task
        private static bool InitGrid(MyEntities.InitEntityData initData)
        {
            InitGate.Enter();
            try
            {
                return initData.CallInitEntity().Success;
            }
            catch (Exception e)
            {
                Log.Error(e, "Grid init failed on the grid builder thread");
                return false;
            }
            finally
            {
                InitGate.Exit();
            }
        }
    }
}
