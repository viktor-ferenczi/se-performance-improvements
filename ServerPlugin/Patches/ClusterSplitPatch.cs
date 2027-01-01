using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using ServerPlugin.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.ModAPI;
using VRageMath;
using VRageMath.Spatial;
using static VRageMath.Spatial.MyClusterTree;

namespace ServerPlugin.Patches;

[HarmonyPatch(typeof(MyClusterTree))]
internal static class ClusterSplitPatch
{
    private static bool Prepare() =>
        Common.Config is PerformanceConfig { Enabled: true, TryOtherClusterAxes: true };

    [HarmonyTranspiler]
    [HarmonyPriority(Priority.Low)]
    [HarmonyPatch(nameof(MyClusterTree.ReorderClusters))]
    [EnsureCode("a129d62a")]
    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions,
        MethodBase __originalMethod
    )
    {
        var il = instructions.ToList();
        var locals = __originalMethod.GetMethodBody().LocalVariables;
        // The size guard and a successful longest-axis cut both jump to InflateToMinimum.
        // Leave those labels on the original code. Only an exhausted search falls through.
        var inflate = AccessTools.Method(
            typeof(BoundingBoxD),
            nameof(BoundingBoxD.InflateToMinimum),
            new[] { typeof(Vector3D) }
        );
        int end = il.FindIndex(i =>
            i.opcode == OpCodes.Ldloca_S && i.LocalIndex() == 25 && i.labels.Count > 0
        );
        if (
            end <= 0
            || il[end - 1].opcode != OpCodes.Blt
            || end + 3 >= il.Count
            || il[end + 1].opcode != OpCodes.Ldloc_S
            || il[end + 1].LocalIndex() != 9
            || !il[end + 3].Calls(inflate)
            || locals.Count <= 27
            || locals[9].LocalType != typeof(Vector3)
            || locals[23].LocalType != typeof(MyClusterDescription)
            || locals[25].LocalType != typeof(BoundingBoxD)
            || locals[26].LocalType != typeof(int)
            || locals[27].LocalType != typeof(bool)
        )
        {
            Common.Logger.Warning(
                "Skipping alternate cluster axes. ReorderClusters search changed."
            );
            return il;
        }
        il.InsertRange(
            end,
            new[]
            {
                CodeInstruction.LoadArgument(0),
                CodeInstruction.LoadLocal(23, true),
                CodeInstruction.LoadLocal(25, true),
                CodeInstruction.LoadLocal(26),
                CodeInstruction.LoadLocal(9),
                CodeInstruction.Call(typeof(ClusterSplitPatch), nameof(TrySplit)),
                CodeInstruction.StoreLocal(27),
            }
        );
        return il;
    }

    private static bool TrySplit(
        MyClusterTree tree,
        ref MyClusterDescription plan,
        ref BoundingBoxD bounds,
        int longest,
        Vector3 ideal
    )
    {
        if (
            tree.SingleCluster.HasValue
            || tree.ForcedClusters
            || tree.SuppressClusterReorder
            || plan.DynamicObjects.Count < 2
            || Thread.CurrentThread != MySandboxGame.Static?.UpdateThread
            || ideal != IdealClusterSize
        )
            return false;
        int a = (longest + 1) % 3,
            b = (longest + 2) % 3;
        var size = bounds.Size;
        if (size.GetDim(b) > size.GetDim(a))
            (a, b) = (b, a);
        if (size.GetDim(a) <= ideal.GetDim(a) * 2)
            return false;

        if (bounds.Size.AbsMax() > MaximumClusterSize)
            return false;
        gaps ??= new List<Gap>();
        gaps.Clear();
        Scan(plan.DynamicObjects, bounds, a, gaps);
        if (size.GetDim(b) > ideal.GetDim(b) * 2)
            Scan(plan.DynamicObjects, bounds, b, gaps);
        if (gaps.Count > 1)
            gaps.Sort();
        if (gaps.Count == 0)
            return false;

        links ??= new BodyLinks();
        try
        {
            foreach (var gap in gaps)
            {
                var left = BoundingBoxD.CreateInvalid();
                var right = BoundingBoxD.CreateInvalid();
                foreach (var body in plan.DynamicObjects)
                {
                    var padded = body.AABB.GetInflated(ideal / 2f);
                    if (body.AABB.Min.GetDim(gap.Axis) < gap.Cut)
                        left.Include(padded);
                    else
                        right.Include(padded);
                }
                // GetClusterForPosition queries a 1 m sphere and expects at most one hit.
                if (right.Min.GetDim(gap.Axis) - left.Max.GetDim(gap.Axis) <= 2)
                    continue;
                if (!SafeGeometry(plan, bounds, left, right))
                    continue;
                // Group membership is independent of the plane. Build it only after
                // the first viable gap and reuse it for the rest of this plan.
                if (!links.Ready && !links.Collect(plan, bounds))
                    return false;
                if (links.Crosses(left))
                    continue;
                bounds = left;
                return true;
            }
            return false;
        }
        finally
        {
            links.Clear();
        }
    }

    [ThreadStatic]
    private static BodyLinks links;

    [ThreadStatic]
    private static List<Gap> gaps;

    private readonly struct Gap(int axis, double cut, int balance, double clearance)
        : IComparable<Gap>
    {
        public readonly int Axis = axis;
        public readonly double Cut = cut;
        private readonly int smallerSide = balance;
        private readonly double width = clearance;

        public int CompareTo(Gap other)
        {
            int order = other.smallerSide.CompareTo(smallerSide);
            if (order == 0)
                order = other.width.CompareTo(width);
            if (order == 0)
                order = Axis.CompareTo(other.Axis);
            return order != 0 ? order : Cut.CompareTo(other.Cut);
        }
    }

    // Starts in the same padding-wide interval always overlap after inflation.
    // Keep only their extrema and count, preserving the game's activation order.
    // At 500 m padding the game's 100 km limit needs at most 201 bins.
    // For a child, stop at the first possible stock split, even a touching pair.
    private static bool Scan(
        List<MyObjectData> bodies,
        BoundingBoxD bounds,
        int axis,
        List<Gap> candidates = null
    )
    {
        bool child = candidates == null;
        double pad = IdealClusterSize.GetDim(axis) / 2;
        double origin = bounds.Min.GetDim(axis);
        int count = 1 + (int)(bounds.Size.GetDim(axis) / pad);
        if (count is <= 0 or > 201)
            return child;
        Span<(double Min, double Max, int Count)> bins = stackalloc (double, double, int)[count];
        bins.Fill((double.MaxValue, double.MinValue, 0));
        foreach (var body in bodies)
        {
            var box = body.AABB;
            if (child && bounds.Contains(box) != ContainmentType.Contains)
                continue;
            double start = box.Min.GetDim(axis);
            int i = (int)((start - origin) / pad);
            if ((uint)i >= (uint)count)
                return child;
            ref var bin = ref bins[i];
            bin.Min = Math.Min(bin.Min, start);
            bin.Max = Math.Max(bin.Max, box.Max.GetDim(axis));
            bin.Count++;
        }

        // Keep half a pad plus half a second of closing distance for two
        // 100 m/s ships. This affects new cuts only. Merges are never delayed.
        double margin = pad / 2 + 100;
        double max = double.MinValue;
        int left = 0;
        foreach (var bin in bins)
        {
            if (bin.Count == 0)
                continue;
            if (left != 0)
            {
                double clearance = bin.Min - pad - max;
                if (child && clearance >= 0)
                    return true;
                if (!child && clearance >= margin)
                    candidates.Add(
                        new Gap(axis, bin.Min, Math.Min(left, bodies.Count - left), clearance)
                    );
            }
            max = Math.Max(max, bin.Max + pad);
            left += bin.Count;
        }
        return false;
    }

    // The game recurses after a cut. A newly exposed longest-axis gap could bypass
    // our static and constraint checks. Decline that parent cut rather than change
    // how the game handles successful longest-axis splits.
    private static bool CanSplitAgain(List<MyObjectData> bodies, BoundingBoxD box) =>
        box.Size.AbsMax() > 2 * IdealClusterSize.AbsMax()
        && Scan(bodies, box, box.Size.AbsMaxComponent());

    private static bool SafeGeometry(
        MyClusterDescription plan,
        BoundingBoxD original,
        BoundingBoxD left,
        BoundingBoxD right
    )
    {
        // Static bodies can belong to just one world. Don't take support away from
        // either side or drop a body that was in the unsplit world.
        foreach (var body in plan.StaticObjects)
            if (
                original.Intersects(body.AABB)
                && left.Intersects(body.AABB) == right.Intersects(body.AABB)
            )
                return false;
        return !CanSplitAgain(plan.DynamicObjects, left)
            && !CanSplitAgain(plan.DynamicObjects, right);
    }

    private sealed class BodyLinks
    {
        private readonly Dictionary<IMyEntity, MyObjectData> owners = new();
        private readonly List<(MyObjectData A, MyObjectData B)> pairs = new();

        public bool Ready => owners.Count != 0;

        public void Clear()
        {
            owners.Clear();
            pairs.Clear();
        }

        public bool Collect(MyClusterDescription plan, BoundingBoxD original)
        {
            foreach (var body in plan.DynamicObjects)
                if (!Include(body))
                    return false;
            foreach (var body in plan.StaticObjects)
                if (original.Intersects(body.AABB) && !Include(body))
                    return false;

            foreach (var entry in owners)
            {
                var entity = entry.Key;
                var body = entry.Value;
                if (entity is MyCubeGrid grid)
                {
                    var node = MyCubeGridGroups.Static?.Physical.GetNode(grid);
                    if (node == null)
                        return false;
                    foreach (var child in node.Children)
                        if (!Link(body, child.NodeData))
                            return false;
                    foreach (var parent in node.ParentLinks)
                        if (!Link(body, parent.Value.NodeData))
                            return false;
                }
                if (entity.Physics is not MyPhysicsBody physics)
                    continue;
                foreach (var constraint in physics.Constraints)
                    if (
                        constraint == null
                        || constraint.IsDisposed
                        || !Link(body, constraint.RigidBodyA?.GetBody()?.Entity)
                        || !Link(body, constraint.RigidBodyB?.GetBody()?.Entity)
                    )
                        return false;
            }
            return true;
        }

        private bool Include(MyObjectData body) =>
            body.ActivationHandler is MyPhysicsBody physics && Include(body, physics.Entity);

        private bool Include(MyObjectData body, IMyEntity entity)
        {
            if (entity == null)
                return false;
            // An entity seen through two hierarchies must stay on the same side.
            if (owners.ContainsKey(entity))
                return Link(body, entity);
            owners.Add(entity, body);
            if (entity.Hierarchy is { } hierarchy)
                foreach (var child in hierarchy.Children)
                    if (!Include(body, child.Container?.Entity))
                        return false;
            return true;
        }

        private bool Link(MyObjectData body, IMyEntity entity)
        {
            if (entity == null || !owners.TryGetValue(entity, out var other))
                return false;
            if (body != other)
                pairs.Add((body, other));
            return true;
        }

        public bool Crosses(BoundingBoxD left)
        {
            // Dynamic bodies lie entirely on one side. Static ownership has
            // already passed the exactly-one-intersection check.
            foreach (var pair in pairs)
                if (left.Intersects(pair.A.AABB) != left.Intersects(pair.B.AABB))
                    return true;
            return false;
        }
    }
}
