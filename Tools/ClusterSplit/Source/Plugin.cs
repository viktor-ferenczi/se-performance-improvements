using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Sandbox.Engine.Physics;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;
using VRageMath.Spatial;
using static VRageMath.Spatial.MyClusterTree;

namespace SplitProbe;

public partial class Plugin : IPlugin
{
    static bool Enabled => Environment.GetEnvironmentVariable("SPLIT_PROBE") == "on";
    IEnumerator test;

    static void Check(bool ok, string detail)
    {
        if (!ok)
            throw new Exception(detail);
    }

    static void Log(string value) => MyLog.Default.WriteLineAndConsole("SplitProbe: " + value);

    public void Init(object gameInstance)
    {
        if (Environment.GetEnvironmentVariable("SPLIT_PROBE") != null)
            test = Run();
    }

    public void Dispose() { }

    public void Update()
    {
        if (test == null || MySession.Static?.Ready != true)
            return;
        try
        {
            if (test.MoveNext())
                return;
            Log("DONE");
        }
        catch (Exception e)
        {
            Log("ERROR " + e);
        }
        test = null;
    }

    // Replay the real tree and its batch callbacks without building native collision shapes.
    sealed class Body : MyPhysicsBody, IMyActivationHandler
    {
        public Body(bool stationary)
            : base(new MyEntity(), default)
        {
            IsStaticForCluster = stationary;
        }

        public bool Active;

        void IMyActivationHandler.Activate(object w, ulong id) => Active = true;

        void IMyActivationHandler.Deactivate(object w) => Active = false;

        void IMyActivationHandler.ActivateBatch(object w, ulong id) => Active = true;

        void IMyActivationHandler.DeactivateBatch(object w) => Active = false;

        void IMyActivationHandler.FinishAddBatch() { }

        void IMyActivationHandler.FinishRemoveBatch(object w) { }
    }

    static readonly BoundingBoxD All = new(new Vector3D(-30000), new Vector3D(30000));

    static MyClusterTree Tree()
    {
        var tree = new MyClusterTree(null, false);
        var bounds = All;
        tree.CreateCluster(ref bounds);
        return tree;
    }

    static ulong Add(
        MyClusterTree tree,
        BoundingBoxD box,
        bool stationary = false,
        string tag = "grid"
    ) => tree.AddObject(box, new Body(stationary), null, tag, 0, false);

    static void Verify(MyClusterTree tree)
    {
        var worlds = new List<BoundingBoxD>();
        tree.Serialize(worlds);
        var client = new MyClusterTree(null, true);
        foreach (var body in tree.m_objectsData.Values)
        {
            Check(
                body.Cluster != null && ((Body)body.ActivationHandler).Active,
                "missing body " + body.Id
            );
            Check(body.Cluster.Objects.Contains(body.Id), "lost membership");
            client.AddObject(
                body.AABB,
                new Body(body.ActivationHandler.IsStaticForCluster),
                body.Id,
                body.Tag,
                0,
                false
            );
        }
        client.Deserialize(worlds);
        foreach (var body in tree.m_objectsData.Values)
            Check(
                client.m_objectsData[body.Id].Cluster?.AABB == body.Cluster.AABB
                    && ((Body)client.m_objectsData[body.Id].ActivationHandler).Active,
                "deserialization"
            );
        client.Dispose();
    }

    static BoundingBoxD Box(double x, double y, double z = 0) =>
        new(new Vector3D(x, y, z) - 1, new Vector3D(x, y, z) + 1);

    static void Scenario(
        double gap,
        bool bridge,
        bool split,
        bool third = false,
        double spacing = 475
    )
    {
        var tree = Tree();
        for (int i = 0; i < 5; i++)
        {
            var row = i % 2 == 0 ? 0 : gap;
            Add(tree, third ? Box(i * spacing, i * 425, row) : Box(i * spacing, row));
        }
        if (bridge)
            Add(
                tree,
                new BoundingBoxD(new Vector3D(0, -10, -10), new Vector3D(10, gap + 10, 10)),
                true
            );
        tree.ReorderClusters(All);
        int n = tree.m_clusters.Count;
        Check(n == (split ? 2 : 1), $"gap={gap} bridge={bridge} expectedSplit={split} worlds={n}");
        Verify(tree);
        tree.Dispose();
    }

    static void NarrowGap()
    {
        var tree = Tree();
        var row = new ulong[5];
        for (int i = 0; i < row.Length; i++)
            row[i] = Add(tree, Box(475 * i, i % 2 == 0 ? 0 : 1003));
        int changes = 0;
        for (int step = 0; step < 12; step++)
        {
            int before = tree.m_clusters.Count;
            double y = step % 2 == 0 ? 1006 : 1003;
            for (int i = 1; i < row.Length; i += 2)
                tree.MoveObject(row[i], Box(475 * i, y), Vector3.Zero);
            tree.ReorderClusters(All);
            if (tree.m_clusters.Count != before)
                changes++;
        }
        Log($"narrow gap world count changes={changes} over 12 forced reorders");
        Check(changes == 0, "narrow gap churn");
        Verify(tree);
        tree.Dispose();
    }

    // The middle row alone exposes an unchecked X split. This keeps the first
    // decision visible after the game has finished recursing on both halves.
    static void Balanced(bool acrossAxes, bool bridge = false, bool shared = false)
    {
        var tree = Tree();
        for (int i = 0; i < 5; i++)
            Add(tree, Box(900 * i, 0));
        var middle = Add(tree, Box(0, 1600));
        Add(tree, Box(3600, 1600));
        for (int i = 0; i < 7; i++)
        {
            var box = acrossAxes ? Box(600 * i, 1600, 1500) : Box(600 * i, 3200);
            if (shared && i == 0)
                tree.AddObject(
                    box,
                    tree.m_objectsData[middle].ActivationHandler,
                    null,
                    "grid",
                    0,
                    false
                );
            else
                Add(tree, box);
        }
        if (bridge)
            Add(tree, new BoundingBoxD(new Vector3D(0, 1600, 0), new Vector3D(1, 3200, 1)), true);

        tree.ReorderClusters(All);
        int expected = Enabled ? (bridge || shared ? 9 : 7) : 14;
        int actual = tree.m_objectsData[middle]
            .Cluster.Objects.Count(id =>
                !tree.m_objectsData[id].ActivationHandler.IsStaticForCluster
            );
        Check(
            actual == expected && tree.m_clusters.Count == (Enabled ? 2 : 1),
            $"acrossAxes={acrossAxes} bridge={bridge} shared={shared} expected={expected} actual={actual}"
        );
        Verify(tree);
        tree.Dispose();
    }

    static void ExistingSplit()
    {
        var tree = Tree();
        var a = Add(tree, Box(0, 0));
        Add(tree, Box(2500, 0));
        tree.ReorderClusters(All);
        var left = Box(0, 0).GetInflated(new Vector3D(500));
        Check(
            tree.m_clusters.Count == 2 && tree.m_objectsData[a].Cluster.AABB == left,
            "existing X split"
        );
        Verify(tree);
        tree.Dispose();
    }

    static void Replay(string path)
    {
        var lines = File.ReadLines(path).Select(s => s.Split(' ')).ToArray();
        var id = lines.First(r => r[0] == "World" && int.Parse(r[7]) > 50)[1];
        var tree = Tree();
        ulong station = ulong.MaxValue;
        foreach (var r in lines.Where(r => r[0] == "bounds" && r[1] == id))
        {
            double At(int i) => double.Parse(r[i], CultureInfo.InvariantCulture);
            var box = new BoundingBoxD(
                new Vector3D(At(6), At(7), At(8)),
                new Vector3D(At(9), At(10), At(11))
            );
            var body = Add(tree, box, bool.Parse(r[5]), bool.Parse(r[3]) ? "grid" : "other");
            if (r[3] == "True" && box.Min == Vector3D.Zero)
                station = body;
        }
        // Measure the tree and its managed callbacks only. Native shapes are tested separately.
        var samples = new double[200];
        for (int i = 0; i < 60; i++)
            tree.ReorderClusters(All);
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < samples.Length; i++)
        {
            long t = Stopwatch.GetTimestamp();
            tree.ReorderClusters(All);
            samples[i] = Stopwatch.GetElapsedTime(t).TotalMicroseconds;
        }
        bytes = (GC.GetAllocatedBytesForCurrentThread() - bytes) / samples.Length;
        Array.Sort(samples);
        Verify(tree);
        int Grids(MyCluster world) => world.Objects.Count(i => tree.m_objectsData[i].Tag == "grid");
        var groups = tree.m_clusters.Select(Grids).OrderByDescending(n => n).ToArray();
        int near = Grids(tree.m_objectsData[station].Cluster);
        Log(
            $"{Path.GetFileName(path)} bodies={tree.m_objectsData.Count} groups={string.Join(",", groups)} shipyard={near} us p50={samples[99]:F1} p95={samples[189]:F1} max={samples[199]:F1} bytes/op={bytes}"
        );
        var expected =
            Path.GetFileName(path) == "first"
                ? (Enabled ? "213,6" : "219")
                : (Enabled ? "212,6,1" : "218,1");
        Check(
            string.Join(",", groups) == expected && near == (Enabled ? 6 : groups[0]),
            "world sizes"
        );
        tree.Dispose();
    }

    IEnumerator Run()
    {
        yield return null;
        Check(IdealClusterSize == new Vector3(1000), "padding");
        ExistingSplit();
        NarrowGap();
        Balanced(false);
        Balanced(true);
        Balanced(false, bridge: true);
        Balanced(true, shared: true);
        Scenario(1002, false, false);
        Scenario(1004, false, false);
        Scenario(1351, false, false);
        Scenario(1352, false, Enabled);
        Scenario(1600, true, false);
        Scenario(1600, false, false, spacing: 750); // another unchecked X split would follow
        Scenario(1600, false, Enabled);
        Scenario(1600, false, Enabled, third: true);
        Log(
            "original X split, balance, fallback, clearance, static bridge, recursion guard, second and third axes, forced deserialize passed"
        );
        foreach (
            var file in Environment
                .GetEnvironmentVariable("SPLIT_CAPTURES")
                .Split(':', StringSplitOptions.RemoveEmptyEntries)
        )
            Replay(file);
        foreach (var step in Terrain())
            yield return step;
        foreach (var step in World())
            yield return step;
    }
}
