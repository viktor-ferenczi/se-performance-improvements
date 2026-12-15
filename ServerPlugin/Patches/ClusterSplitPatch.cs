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
        return TryAxis(a, plan, ideal, ref bounds)
            || (size.GetDim(b) > ideal.GetDim(b) * 2 && TryAxis(b, plan, ideal, ref bounds));
    }

    private static bool TryAxis(
        int axis,
        MyClusterDescription plan,
        Vector3 ideal,
        ref BoundingBoxD bounds
    )
    {
        if (!FindGap(plan.DynamicObjects, bounds, axis, false, out double cut))
            return false;
        var left = BoundingBoxD.CreateInvalid();
        var right = BoundingBoxD.CreateInvalid();
        foreach (var body in plan.DynamicObjects)
        {
            var padded = body.AABB.GetInflated(ideal / 2f);
            if (body.AABB.Min.GetDim(axis) < cut)
                left.Include(padded);
            else
                right.Include(padded);
        }
        // GetClusterForPosition queries a 1 m sphere and expects at most one hit.
        if (right.Min.GetDim(axis) - left.Max.GetDim(axis) <= 2 || !Safe(plan, bounds, left, right))
            return false;
        bounds = left;
        return true;
    }

    // Starts in the same padding-wide interval always overlap after inflation.
    // Keep only their extrema. Scanning these intervals finds the running maximum
    // without re-sorting the game's activation list. At 500 m padding the game's
    // 100 km limit needs at most 201 entries (3.2 KB of stack).
    private static bool FindGap(
        List<MyObjectData> bodies,
        BoundingBoxD bounds,
        int axis,
        bool child,
        out double cut
    )
    {
        cut = 0;
        double pad = IdealClusterSize.GetDim(axis) / 2;
        double origin = bounds.Min.GetDim(axis);
        int count = 1 + (int)(bounds.Size.GetDim(axis) / pad);
        if (count is <= 0 or > 201)
            return child;
        Span<Vector2D> bins = stackalloc Vector2D[count];
        bins.Fill(new Vector2D(double.MaxValue, double.MinValue));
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
            bin.X = Math.Min(bin.X, start);
            bin.Y = Math.Max(bin.Y, box.Max.GetDim(axis));
        }
        double max = double.MinValue;
        foreach (var bin in bins)
        {
            if (bin.X == double.MaxValue)
                continue;
            if (max != double.MinValue && (child ? bin.X - pad >= max : bin.X - pad - max > 2))
            {
                cut = bin.X;
                return true;
            }
            max = Math.Max(max, bin.Y + pad);
        }
        return false;
    }

    // The game recurses after a cut. A newly exposed longest-axis gap could bypass
    // our static and constraint checks. Decline that parent cut rather than change
    // how the game handles successful longest-axis splits.
    private static bool CanSplitAgain(List<MyObjectData> bodies, BoundingBoxD box) =>
        box.Size.AbsMax() > 2 * IdealClusterSize.AbsMax()
        && FindGap(bodies, box, box.Size.AbsMaxComponent(), true, out _);

    [ThreadStatic]
    private static HashSet<IMyEntity> first,
        second;

    private static bool Safe(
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
        if (CanSplitAgain(plan.DynamicObjects, left) || CanSplitAgain(plan.DynamicObjects, right))
            return false;
        first ??= new HashSet<IMyEntity>();
        second ??= new HashSet<IMyEntity>();
        try
        {
            foreach (var body in plan.DynamicObjects)
                if (
                    !Include(
                        body,
                        left.Contains(body.AABB) == ContainmentType.Contains ? first : second
                    )
                )
                    return false;
            foreach (var body in plan.StaticObjects)
                if (
                    original.Intersects(body.AABB)
                    && !Include(body, left.Intersects(body.AABB) ? first : second)
                )
                    return false;
            return !first.Overlaps(second) && ClosedGroup(first) && ClosedGroup(second);
        }
        finally
        {
            first.Clear();
            second.Clear();
        }
    }

    private static bool ClosedGroup(HashSet<IMyEntity> members)
    {
        foreach (var entity in members)
        {
            if (entity is MyCubeGrid grid)
            {
                var node = MyCubeGridGroups.Static?.Physical.GetNode(grid);
                if (node == null)
                    return false;
                foreach (var child in node.Children)
                    if (!members.Contains(child.NodeData))
                        return false;
                foreach (var parent in node.ParentLinks)
                    if (!members.Contains(parent.Value.NodeData))
                        return false;
            }
            if (entity.Physics is not MyPhysicsBody physics)
                continue;
            foreach (var constraint in physics.Constraints)
            {
                if (
                    constraint == null
                    || constraint.IsDisposed
                    || !members.Contains(constraint.RigidBodyA?.GetBody()?.Entity)
                    || !members.Contains(constraint.RigidBodyB?.GetBody()?.Entity)
                )
                    return false;
            }
        }
        return true;
    }

    private static bool Include(MyObjectData body, HashSet<IMyEntity> members)
    {
        if (body.ActivationHandler is not MyPhysicsBody { Entity: { } entity })
            return false;
        members.Add(entity);
        entity.Hierarchy?.GetChildrenRecursive(members);
        return true;
    }
}
