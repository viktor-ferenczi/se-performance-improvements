using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.World;
using Shared.Config;
using Shared.Patches.Antenna;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game.ModAPI;

namespace Shared.Patches
{
    // Every radio antenna rebuilds its broadcaster and receiver sets every 10 ticks
    // (MyRadioAntenna.UpdateAfterSimulation10 -> MyDataReceiver.UpdateBroadcastersInRange):
    // two sphere queries over all broadcasters, the walk of its grid group's radio systems and
    // a clear of both hash sets. With N antennas in range of each other that is N * N work per
    // 10 ticks, even on a world where nothing moves.
    //
    // The sets depend only on:
    // - the antenna itself: its position, receiver and broadcaster state and broadcast radius,
    //   and its grid,
    // - the broadcasters in the game's broadcaster tree (MyRadioBroadcasters): an antenna's
    //   receiver set holds those within its broadcast radius, its broadcaster set those whose
    //   radius reaches it,
    // - the radio systems of its logical grid group, and which entities carry a receiver.
    //
    // This keeps the tree's changes in a log (RadioChangeLog) and refreshes an antenna only when
    // something above changed since its last refresh in a way that can change its sets: it
    // moved or changed, a broadcaster crossed the edge of one of its two spheres, or a grid
    // group or radio system changed anywhere. Otherwise the sets it has are the sets the game
    // would compute, so the refresh is skipped. The game's own refresh still runs at least once
    // per second for every antenna, which bounds the effect of any change missed here.
    //
    // OnBroadcasterFound and OnBroadcasterLost keep firing from the game's code. Found fires only
    // when the set gains a broadcaster, which needs a refresh here too. Lost fires when a
    // remembered broadcaster lost its entity, which removes its component and so triggers a
    // refresh of every antenna (OnBeforeRemovedFromContainer below).
    //
    // Everything runs on the main thread: block updates every 10th tick are not parallel, and
    // the tree is changed from the main thread only.
    [HarmonyPatch]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyRadioAntennaPatch
    {
        private static IPluginConfig Config => Common.Config;

        private static bool Wanted() => Config.Enabled && Config.FixAntennaRefresh;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyRadioAntennaPatch),
            Wanted
        );

        private static bool wasWanted;

        private static bool Prepare()
        {
            wasWanted = Optional.Prepare();
            return wasWanted;
        }

        public static void Update()
        {
            // While the patch was off nothing was logged, so start over
            var wanted = Wanted();
            if (wanted && !wasWanted)
                Reset();
            wasWanted = wanted;

            Optional.Update();
        }

        // An antenna refreshes in full after this many skipped updates: once a second
        private const int MaxSkips = 5;

        // Scanning more changes than this costs about as much as a refresh
        private const int MaxScan = 2048;

        private sealed class State
        {
            public long Since;
            public int Epoch;
            public AntennaView View;
            public bool Receiving;
            public object Grid;
            public object Broadcaster;
            public bool Broadcasting;
            public int Skips;
        }

        private static readonly RadioChangeLog Log = new RadioChangeLog(4 * MaxScan);

        // Last logged state of each broadcaster in the tree
        private static readonly Dictionary<MyRadioBroadcaster, RadioSphere> Known =
            new Dictionary<MyRadioBroadcaster, RadioSphere>();

        private static readonly ConditionalWeakTable<MyDataReceiver, State> States =
            new ConditionalWeakTable<MyDataReceiver, State>();

        // Bumped by every change that is not a move in the tree, it refreshes all antennas
        private static int epoch;

        private static MySession session;

        // Read by the regression rig (Tools/Antenna): refreshes and skips, and the refreshes by
        // reason
        public static long Refreshes;
        public static long Skips;
        public static long ForcedRefreshes;
        public static long EpochRefreshes;
        public static long OwnRefreshes;
        public static long LogRefreshes;

        private static void Reset()
        {
            Known.Clear();
            Log.Clear();
            epoch++;
            session = MySession.Static;
        }

        private static void Invalidate()
        {
            if (session != MySession.Static)
                Reset();
            epoch++;
        }

        // Replaces RadioReceiver.UpdateBroadcastersInRange() in the 10 tick update
        [HarmonyTranspiler]
        [HarmonyPatch(typeof(MyRadioAntenna), nameof(MyRadioAntenna.UpdateAfterSimulation10))]
        [EnsureCode("7b238319")]
        private static IEnumerable<CodeInstruction> UpdateAfterSimulation10Transpiler(
            IEnumerable<CodeInstruction> instructions
        )
        {
            var original = AccessTools.DeclaredMethod(
                typeof(MyDataReceiver),
                nameof(MyDataReceiver.UpdateBroadcastersInRange)
            );
            var replacement = AccessTools.DeclaredMethod(
                typeof(MyRadioAntennaPatch),
                nameof(UpdateBroadcastersInRange)
            );
            var replaced = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(original))
                {
                    // Same stack: the receiver in, nothing out
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = replacement;
                    replaced++;
                }

                yield return instruction;
            }

            if (replaced != 1)
                throw new CodeInstructionNotFound(
                    $"Expected one call of UpdateBroadcastersInRange, found {replaced}"
                );
        }

        private static void UpdateBroadcastersInRange(MyDataReceiver receiver)
        {
            var entity = receiver.Entity;
            if (entity == null || !MyFakes.ENABLE_RADIO_HUD)
            {
                receiver.UpdateBroadcastersInRange();
                return;
            }

            if (session != MySession.Static)
                Reset();

            var position = entity.PositionComp.GetPosition();
            var broadcaster = receiver.Broadcaster as MyRadioBroadcaster;
            var broadcasting = broadcaster != null && broadcaster.Enabled;
            var view = new AntennaView
            {
                X = position.X,
                Y = position.Y,
                Z = position.Z,
                Broadcasting = broadcasting,
                Radius = broadcasting ? broadcaster.BroadcastRadius : 0f,
            };
            var grid = (entity as MyCubeBlock)?.CubeGrid;

            var state = States.GetValue(receiver, _ => new State { Epoch = epoch - 1 });
            if (state.Skips >= MaxSkips)
                ForcedRefreshes++;
            else if (state.Epoch != epoch)
                EpochRefreshes++;
            else if (
                state.Receiving != receiver.Enabled
                || !ReferenceEquals(state.Grid, grid)
                || !ReferenceEquals(state.Broadcaster, broadcaster)
                || state.Broadcasting != broadcasting
                || state.View.X != view.X
                || state.View.Y != view.Y
                || state.View.Z != view.Z
                || state.View.Radius != view.Radius
            )
                OwnRefreshes++;
            else if (Log.Touches(state.Since, view, MaxScan))
                LogRefreshes++;
            else
            {
                state.Skips++;
                Skips++;
                return;
            }

            // Taken before the refresh: anything its events change is seen next time
            state.Since = Log.Next;
            state.Epoch = epoch;
            state.View = view;
            state.Receiving = receiver.Enabled;
            state.Grid = grid;
            state.Broadcaster = broadcaster;
            state.Broadcasting = broadcasting;
            state.Skips = 0;
            Refreshes++;

            receiver.UpdateBroadcastersInRange();
        }

        private static RadioSphere SphereOf(MyRadioBroadcaster broadcaster)
        {
            var position = broadcaster.BroadcastPosition;
            return new RadioSphere(position.X, position.Y, position.Z, broadcaster.BroadcastRadius);
        }

        // The tree: AddBroadcaster, RemoveBroadcaster and MoveBroadcaster act only on
        // broadcasters which are not in it, are in it and are in it, in that order

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyRadioBroadcasters), nameof(MyRadioBroadcasters.AddBroadcaster))]
        [EnsureCode("48312268")]
        private static void AddBroadcasterPostfix(MyRadioBroadcaster broadcaster)
        {
            if (broadcaster.RadioProxyID == -1 || Known.ContainsKey(broadcaster))
                return;

            if (session != MySession.Static)
                Reset();

            var sphere = SphereOf(broadcaster);
            Known[broadcaster] = sphere;
            Log.Add(RadioSphere.Absent, sphere);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MyRadioBroadcasters), nameof(MyRadioBroadcasters.RemoveBroadcaster))]
        [EnsureCode("27b95f9a")]
        private static void RemoveBroadcasterPrefix(MyRadioBroadcaster broadcaster)
        {
            if (broadcaster.RadioProxyID == -1)
                return;

            if (session == MySession.Static && Known.TryGetValue(broadcaster, out var before))
            {
                Known.Remove(broadcaster);
                Log.Add(before, RadioSphere.Absent);
                return;
            }

            // In the tree since before the log started
            Invalidate();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyRadioBroadcasters), nameof(MyRadioBroadcasters.MoveBroadcaster))]
        [EnsureCode("5c9ec9e1")]
        private static void MoveBroadcasterPostfix(MyRadioBroadcaster broadcaster)
        {
            if (broadcaster.RadioProxyID == -1)
                return;

            var after = SphereOf(broadcaster);
            if (session == MySession.Static && Known.TryGetValue(broadcaster, out var before))
            {
                if (before.SameAs(after))
                    return;

                Known[broadcaster] = after;
                Log.Add(before, after);
                return;
            }

            // In the tree since before the log started; from now on it is known
            Invalidate();
            Known[broadcaster] = after;
        }

        // Grid groups: the logical group decides whose radio systems an antenna's sets include

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyCubeGridGroups), nameof(MyCubeGridGroups.AddNode))]
        [EnsureCode("2d970514")]
        private static void AddNodePostfix(GridLinkTypeEnum type)
        {
            if (type == GridLinkTypeEnum.Logical)
                Invalidate();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyCubeGridGroups), nameof(MyCubeGridGroups.RemoveNode))]
        [EnsureCode("2d970514")]
        private static void RemoveNodePostfix(GridLinkTypeEnum type)
        {
            if (type == GridLinkTypeEnum.Logical)
                Invalidate();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyCubeGridGroups), nameof(MyCubeGridGroups.CreateLink))]
        [EnsureCode("e8c82df5")]
        private static void CreateLinkPostfix(GridLinkTypeEnum type)
        {
            if (type == GridLinkTypeEnum.Logical)
                Invalidate();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyCubeGridGroups), nameof(MyCubeGridGroups.BreakLink))]
        [EnsureCode("d6490e62")]
        private static void BreakLinkPostfix(GridLinkTypeEnum type)
        {
            if (type == GridLinkTypeEnum.Logical)
                Invalidate();
        }

        // Radio systems: the broadcasters and receivers of each grid

        [HarmonyPostfix]
        [HarmonyPatch(
            typeof(MyGridRadioSystem),
            nameof(MyGridRadioSystem.Register),
            typeof(MyDataBroadcaster)
        )]
        [EnsureCode("b43ebc35")]
        private static void RegisterBroadcasterPostfix() => Invalidate();

        [HarmonyPostfix]
        [HarmonyPatch(
            typeof(MyGridRadioSystem),
            nameof(MyGridRadioSystem.Unregister),
            typeof(MyDataBroadcaster)
        )]
        [EnsureCode("67fae7a7")]
        private static void UnregisterBroadcasterPostfix() => Invalidate();

        [HarmonyPostfix]
        [HarmonyPatch(
            typeof(MyGridRadioSystem),
            nameof(MyGridRadioSystem.Register),
            typeof(MyDataReceiver)
        )]
        [EnsureCode("08dc641f")]
        private static void RegisterReceiverPostfix() => Invalidate();

        [HarmonyPostfix]
        [HarmonyPatch(
            typeof(MyGridRadioSystem),
            nameof(MyGridRadioSystem.Unregister),
            typeof(MyDataReceiver)
        )]
        [EnsureCode("08dc641f")]
        private static void UnregisterReceiverPostfix() => Invalidate();

        // Components: which entities carry a receiver (a broadcaster's receiver lands in the
        // receiver sets), and a broadcaster losing its entity fires OnBroadcasterLost

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyDataBroadcaster), nameof(MyDataBroadcaster.OnAddedToContainer))]
        [EnsureCode("1595d884")]
        private static void BroadcasterAddedPostfix() => Invalidate();

        [HarmonyPostfix]
        [HarmonyPatch(
            typeof(MyDataBroadcaster),
            nameof(MyDataBroadcaster.OnBeforeRemovedFromContainer)
        )]
        [EnsureCode("1595d884")]
        private static void BroadcasterRemovedPostfix() => Invalidate();

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyRadioReceiver), nameof(MyRadioReceiver.OnAddedToContainer))]
        [EnsureCode("b2745c17")]
        private static void ReceiverAddedPostfix() => Invalidate();

        [HarmonyPostfix]
        [HarmonyPatch(
            typeof(MyRadioReceiver),
            nameof(MyRadioReceiver.OnBeforeRemovedFromContainer)
        )]
        [EnsureCode("05c93800")]
        private static void ReceiverRemovedPostfix() => Invalidate();
    }
}
