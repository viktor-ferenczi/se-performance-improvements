using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Sandbox.Game.Replication;
using Sandbox.Game.World;
using VRage.Library.Collections;
using VRage.Network;
using VRage.Plugins;
using VRage.Serialization;
using VRage.Voxels;
using VRageMath;

namespace VoxelStreamProbe;

// Sends each planet through the game's own MyVoxelReplicable.Serialize, as for a client that just
// got it, and writes to voxel_stream.log in JIT_PROBE_DIR how long the game thread was held and
// whether the packet holds the voxels as they were at the call. The steps per planet: nothing
// cached, cached, after an edit, and with an edit while the packet is being made.
public class Plugin : IPlugin
{
    private static readonly string Log = Path.Combine(
        Environment.GetEnvironmentVariable("JIT_PROBE_DIR") ?? ".",
        "voxel_stream.log"
    );
    private IEnumerator<bool> steps;
    private int ready;

    public void Init(object gameInstance) => File.WriteAllText(Log, "");

    public void Dispose() { }

    public void Update()
    {
        if (MySession.Static?.Ready != true || ++ready < 600)
            return;
        steps ??= Run().GetEnumerator();
        try
        {
            steps.MoveNext();
        }
        catch (Exception e)
        {
            Write($"FAIL {e}");
            steps = Enumerable.Empty<bool>().GetEnumerator();
        }
    }

    private static void Write(string line) => File.AppendAllText(Log, line + "\n");

    private static IEnumerable<bool> Run()
    {
        foreach (var planet in MyEntities.GetEntities().OfType<MyPlanet>().ToList())
        foreach (var step in new[] { "cold", "cached", "edited", "edit-during" })
        {
            var storage = (MyStorageBase)planet.Storage;
            if (step == "edited")
                Edit(storage);
            var expected = storage.GetVoxelData();
            if (step is "cold" or "edit-during")
                storage.ResetDataCache();
            var replicable = (IMyStreamableReplicable)MyExternalReplicable.FindByObject(planet);

            byte[] sent = null;
            var stream = new BitStream();
            stream.ResetWrite();
            var clock = Stopwatch.StartNew();
            double total = 0;
            replicable.Serialize(
                stream,
                null,
                new Endpoint(new EndpointId(1), 0),
                () =>
                {
                    total = clock.Elapsed.TotalMilliseconds;
                    stream.ResetRead();
                    for (int i = 0; i < 4; i++)
                        MySerializer.CreateAndRead<bool>(stream);
                    sent = MySerializer.CreateAndRead<byte[]>(stream);
                }
            );
            double held = clock.Elapsed.TotalMilliseconds;
            if (step == "edit-during")
                Edit(storage);
            while (sent == null)
                yield return true;
            for (int i = 0; i < 10; i++)
                yield return true;

            bool cached = storage.AreDataCached;
            storage.Save(out var next);
            bool packet = Unzip(sent).SequenceEqual(expected);
            bool cache = Unzip(next).SequenceEqual(storage.GetVoxelData());
            Write(
                $"{(packet && cache ? "PASS" : "FAIL")} {planet.Name} {step}: game thread {held:F1} ms, "
                    + $"packet after {total:F0} ms, {expected.Length} -> {sent.Length} bytes, packet {packet}, "
                    + $"cached {cached}, cache current {cache}"
            );
        }
        Write("done");
    }

    private static void Edit(MyStorageBase storage)
    {
        var data = new MyStorageData();
        Vector3I min = storage.Size / 2,
            max = min + 3;
        data.Resize(min, max);
        storage.ReadRange(data, MyStorageDataTypeFlags.Content, 0, min, max);
        var first = Vector3I.Zero;
        data.Content(ref first, (byte)(255 - data.Content(ref first)));
        storage.WriteRange(data, MyStorageDataTypeFlags.Content, min, max);
    }

    private static byte[] Unzip(byte[] data)
    {
        var result = new MemoryStream();
        using (var zip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress))
            zip.CopyTo(result);
        return result.ToArray();
    }
}
