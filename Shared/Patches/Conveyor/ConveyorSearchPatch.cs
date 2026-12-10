using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using Sandbox.Game.GameSystems.Conveyors;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage;
using VRage.Algorithms;
using VRage.Game;
using VRage.ObjectBuilders;
using Search = Shared.Patches.PathSearch<Sandbox.Game.GameSystems.Conveyors.IMyConveyorEndpoint>;

namespace Shared.Patches
{
    // Conveyor searches without the pathfinding locks (SE-2594)
    //
    // Every conveyor search of MyGridConveyorSystem (can transfer, reachable, the pull and push
    // endpoint mapping, the item amount for building from a cockpit) walks the conveyor graph
    // with the calling thread's MyPathFindingSystem, which takes a lock on each vertex it
    // visits (see PathSearch). Searches on different threads wait for each other on those
    // locks: the main thread's ComputeCanTransfer and GetMasterAssembler wait for the parallel
    // endpoint mapping and for mods scanning on worker threads.
    //
    // These prefixes replace each of those methods with the same code on PathSearch, which
    // takes no lock. The thread static traversal state (player, item, inverted conductivity)
    // is set the same way, so the predicates see the same values. ComputeCanTransfer stops at
    // the first endpoint found instead of collecting all of them for a count.
    //
    // The prefixes run after other prefixes (FixConveyor's reachability cache) and do nothing
    // if one of those already produced the result.
    [HarmonyPatch(typeof(MyGridConveyorSystem))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class ConveyorSearchPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(ConveyorSearchPatch),
            () => Config.FixConveyorSearch
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        private static Predicate<IMyPathEdge<IMyConveyorEndpoint>> LargeTubeFor(
            MyDefinitionId itemId
        ) =>
            MyGridConveyorSystem.NeedsLargeTube(itemId)
                ? MyGridConveyorSystem.IsConveyorLargePredicate
                : null;

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        [HarmonyPatch(nameof(MyGridConveyorSystem.ComputeCanTransfer))]
        [EnsureCode("8a37e4d5")]
        private static bool ComputeCanTransferPrefix(
            IMyConveyorEndpointBlock start,
            IMyConveyorEndpointBlock end,
            MyDefinitionId? itemId,
            ref bool __result,
            bool __runOriginal
        )
        {
            if (!__runOriginal)
                return false;

            MyGridConveyorSystem.SetTraversalPlayerId(start.ConveyorEndpoint.CubeBlock.OwnerId);
            if (itemId.HasValue)
                MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId(itemId.Value);
            else
                MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId();

            var edgeTraversable = itemId.HasValue ? LargeTubeFor(itemId.Value) : null;

            __result = Search.Any(
                start.ConveyorEndpoint,
                b => b != null && b.CubeBlock == end.ConveyorEndpoint.CubeBlock,
                MyGridConveyorSystem.IsAccessAllowedPredicate,
                edgeTraversable
            );
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        [HarmonyPatch(
            nameof(MyGridConveyorSystem.Reachable),
            typeof(IMyConveyorEndpointBlock),
            typeof(IMyConveyorEndpointBlock),
            typeof(long),
            typeof(MyDefinitionId),
            typeof(Predicate<IMyConveyorEndpoint>)
        )]
        [EnsureCode("6b927222")]
        private static bool ReachableByPlayerPrefix(
            IMyConveyorEndpointBlock source,
            IMyConveyorEndpointBlock endPoint,
            long playerId,
            MyDefinitionId itemId,
            Predicate<IMyConveyorEndpoint> endpointFilter,
            ref bool __result,
            bool __runOriginal
        )
        {
            if (!__runOriginal)
                return false;

            MyGridConveyorSystem.SetTraversalPlayerId(playerId);
            MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId(itemId);
            __result = Search.Reachable(
                source.ConveyorEndpoint,
                endPoint.ConveyorEndpoint,
                endpointFilter,
                MyGridConveyorSystem.IsAccessAllowedPredicate,
                LargeTubeFor(itemId)
            );
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        [HarmonyPatch(
            nameof(MyGridConveyorSystem.Reachable),
            typeof(IMyConveyorEndpoint),
            typeof(IMyConveyorEndpoint)
        )]
        [EnsureCode("73bf029a")]
        private static bool ReachablePrefix(
            IMyConveyorEndpoint from,
            IMyConveyorEndpoint to,
            ref bool __result,
            bool __runOriginal
        )
        {
            if (!__runOriginal)
                return false;

            __result = Search.Reachable(from, to);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        [HarmonyPatch(nameof(MyGridConveyorSystem.AppendReachableEndpoints))]
        [EnsureCode("9eb602cb")]
        private static bool AppendReachableEndpointsPrefix(
            IMyConveyorEndpointBlock source,
            long playerId,
            List<IMyConveyorEndpoint> reachable,
            MyDefinitionId itemId,
            Predicate<IMyConveyorEndpoint> endpointFilter,
            bool __runOriginal
        )
        {
            if (!__runOriginal)
                return false;

            MyGridConveyorSystem.SetTraversalPlayerId(playerId);
            MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId(itemId);
            Search.FindReachable(
                source.ConveyorEndpoint,
                reachable,
                endpointFilter,
                MyGridConveyorSystem.IsAccessAllowedPredicate,
                LargeTubeFor(itemId)
            );
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        [HarmonyPatch(nameof(MyGridConveyorSystem.FindReachable))]
        [EnsureCode("646b0530")]
        private static bool FindReachablePrefix(
            IMyConveyorEndpoint from,
            List<IMyConveyorEndpoint> reachableVertices,
            Predicate<IMyConveyorEndpoint> vertexFilter,
            Predicate<IMyConveyorEndpoint> vertexTraversable,
            Predicate<IMyPathEdge<IMyConveyorEndpoint>> edgeTraversable,
            bool __runOriginal
        )
        {
            if (!__runOriginal)
                return false;

            Search.FindReachable(
                from,
                reachableVertices,
                vertexFilter,
                vertexTraversable,
                edgeTraversable
            );
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        [HarmonyPatch(nameof(MyGridConveyorSystem.FindReachableInverted))]
        [EnsureCode("89d6804d")]
        private static bool FindReachableInvertedPrefix(
            IMyConveyorEndpoint from,
            List<IMyConveyorEndpoint> reachableVertices,
            Predicate<IMyConveyorEndpoint> vertexFilter,
            Predicate<IMyConveyorEndpoint> vertexTraversable,
            Predicate<IMyPathEdge<IMyConveyorEndpoint>> edgeTraversable,
            bool __runOriginal
        )
        {
            if (!__runOriginal)
                return false;

            using (new MyConveyorLine.InvertedConductivity())
            {
                Search.FindReachable(
                    from,
                    reachableVertices,
                    vertexFilter,
                    vertexTraversable,
                    edgeTraversable
                );
            }
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        [HarmonyPatch(nameof(MyGridConveyorSystem.ConveyorSystemItemAmount))]
        [EnsureCode("67fb5de4")]
        private static bool ConveyorSystemItemAmountPrefix(
            IMyConveyorEndpointBlock start,
            MyInventory destinationInventory,
            long playerId,
            MyDefinitionId itemId,
            ref MyFixedPoint __result,
            bool __runOriginal
        )
        {
            if (!__runOriginal)
                return false;

            MyFixedPoint result = 0;
            using (new MyConveyorLine.InvertedConductivity())
            {
                MyGridConveyorSystem.SetTraversalPlayerId(playerId);
                MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId(itemId);
                using (
                    var search = Search.Start(
                        start.ConveyorEndpoint,
                        null,
                        MyGridConveyorSystem.IsAccessAllowedPredicate,
                        LargeTubeFor(itemId)
                    )
                )
                {
                    while (search.MoveNext())
                    {
                        var item = search.Current;
                        var block =
                            item.CubeBlock != null && item.CubeBlock.HasInventory
                                ? item.CubeBlock
                                : null;
                        if (block == null)
                            continue;

                        for (var i = 0; i < block.InventoryCount; i++)
                        {
                            var inventory = block.GetInventory(i);
                            if (
                                (inventory.GetFlags() & MyInventoryFlags.CanSend) != 0
                                && inventory != destinationInventory
                            )
                                result += inventory.GetItemAmount(itemId);
                        }
                    }
                }
            }

            __result = result;
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        [HarmonyPatch("GetPullElementsForBlock")]
        [EnsureCode("759c7ca2")]
        private static bool GetPullElementsForBlockPrefix(
            IMyConveyorEndpointBlock processedBlock,
            ref List<IMyConveyorEndpointBlock> __result,
            bool __runOriginal
        )
        {
            if (!__runOriginal)
                return false;

            List<IMyConveyorEndpointBlock> list = null;
            var pullInformation = processedBlock.GetPullInformation();
            if (pullInformation != null)
            {
                list = new List<IMyConveyorEndpointBlock>();
                MyGridConveyorSystem.SetTraversalPlayerId(pullInformation.OwnerID);
                if (pullInformation.ItemDefinition != default(MyDefinitionId))
                {
                    MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId(
                        pullInformation.ItemDefinition
                    );
                    using (new MyConveyorLine.InvertedConductivity())
                    {
                        AddReachableEndpoints(
                            processedBlock,
                            list,
                            MyInventoryFlags.CanSend,
                            null,
                            LargeTubeFor(pullInformation.ItemDefinition)
                        );
                    }
                }
                else if (pullInformation.Constraint != null)
                {
                    MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId();
                    using (new MyConveyorLine.InvertedConductivity())
                    {
                        AddReachableEndpoints(
                            processedBlock,
                            list,
                            MyInventoryFlags.CanSend,
                            null,
                            null
                        );
                    }
                }
            }

            __result = list;
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        [HarmonyPatch("GetPushElementsForBlock")]
        [EnsureCode("deeea31d")]
        private static bool GetPushElementsForBlockPrefix(
            IMyConveyorEndpointBlock processedBlock,
            ref List<IMyConveyorEndpointBlock> __result,
            bool __runOriginal
        )
        {
            if (!__runOriginal)
                return false;

            List<IMyConveyorEndpointBlock> list = null;
            var pushInformation = processedBlock.GetPushInformation();
            if (pushInformation != null)
            {
                list = new List<IMyConveyorEndpointBlock>();
                MyGridConveyorSystem.SetTraversalPlayerId(pushInformation.OwnerID);

                var itemIds = new HashSet<MyDefinitionId>();
                if (pushInformation.ItemDefinition != default(MyDefinitionId))
                    itemIds.Add(pushInformation.ItemDefinition);

                var constraint = pushInformation.Constraint;
                if (constraint != null)
                {
                    foreach (var constrainedId in constraint.ConstrainedIds)
                        itemIds.Add(constrainedId);

                    foreach (MyObjectBuilderType constrainedType in constraint.ConstrainedTypes)
                        MyDefinitionManager.Static.TryGetDefinitionsByTypeId(
                            constrainedType,
                            itemIds
                        );
                }

                // Any item when there is nothing to filter by. A constraint whose ids and types
                // match no definitions pushes nothing.
                var anyItem =
                    itemIds.Count == 0
                    && (
                        constraint == null
                        || constraint.Description == "Empty constraint"
                        || (
                            constraint.ConstrainedIds.Count == 0
                            && constraint.ConstrainedTypes.Count == 0
                        )
                    );

                if (anyItem)
                {
                    MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId();
                    AddReachableEndpoints(
                        processedBlock,
                        list,
                        MyInventoryFlags.CanReceive,
                        null,
                        null
                    );
                }
                else
                {
                    foreach (var item in itemIds)
                    {
                        MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId(item);
                        AddReachableEndpoints(
                            processedBlock,
                            list,
                            MyInventoryFlags.CanReceive,
                            item,
                            LargeTubeFor(item)
                        );
                    }
                }
            }

            __result = list;
            return false;
        }

        // MyGridConveyorSystem.PrepareTraversal(processedBlock.ConveyorEndpoint, null,
        // IsAccessAllowedPredicate, edgeTraversable) followed by AddReachableEndpoints
        private static void AddReachableEndpoints(
            IMyConveyorEndpointBlock processedBlock,
            List<IMyConveyorEndpointBlock> resultList,
            MyInventoryFlags flagToCheck,
            MyDefinitionId? definitionId,
            Predicate<IMyPathEdge<IMyConveyorEndpoint>> edgeTraversable
        )
        {
            using (
                var search = Search.Start(
                    processedBlock.ConveyorEndpoint,
                    null,
                    MyGridConveyorSystem.IsAccessAllowedPredicate,
                    edgeTraversable
                )
            )
            {
                while (search.MoveNext())
                {
                    var item = search.Current;
                    if (
                        (
                            item == processedBlock.ConveyorEndpoint
                            && !processedBlock.AllowSelfPulling()
                        )
                        || item.CubeBlock == null
                        || !item.CubeBlock.HasInventory
                    )
                        continue;

                    var endpoint = MyGridConveyorSystem.GetEndpoint(item.CubeBlock);
                    if (endpoint == null)
                        continue;

                    var cubeBlock = item.CubeBlock;
                    var accepts = false;
                    for (var i = 0; i < cubeBlock.InventoryCount; i++)
                    {
                        var inventory = cubeBlock.GetInventory(i);
                        if (
                            (inventory.GetFlags() & flagToCheck) != 0
                            && (
                                !definitionId.HasValue
                                || inventory.CheckConstraint(definitionId.Value)
                            )
                        )
                        {
                            accepts = true;
                            break;
                        }
                    }

                    if (accepts && !resultList.Contains(endpoint))
                        resultList.Add(endpoint);
                }
            }
        }
    }
}
