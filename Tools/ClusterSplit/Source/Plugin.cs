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
        Scenario(1002, false, false);
        Scenario(1004, false, false);
        Scenario(1600, true, false);
        Scenario(1600, false, false, spacing: 750); // another unchecked X split would follow
        Scenario(1600, false, Enabled);
        Scenario(1600, false, Enabled, third: true);
        Log(
            "original X split, padding, static bridge, recursion guard, second and third axes, forced deserialize passed"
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
