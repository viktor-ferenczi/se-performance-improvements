using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using ParallelTasks;
using Sandbox;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Replication;
using Shared.Plugin;
using Shared.Tools;

namespace Shared.Patches;

// The first client to get an edited planet waits for MyStorageBase.Save, which compresses the whole
// octree on the game thread: over a second for a planet with a lot of mining. Take the uncompressed
// data there and compress it in the job that writes the packet. The client gets the same voxels.
[HarmonyPatch(typeof(MyVoxelReplicable), nameof(MyVoxelReplicable.Serialize))]
internal static class VoxelStreamPatch
{
    // Between the two calls below, which belong to the same Serialize
    [ThreadStatic]
    private static VoxelSnapshot pending;

    private static bool Prepare() => Common.Config is { Enabled: true, FixVoxelStream: true };

    [HarmonyTranspiler]
    [EnsureCode("4d26650f")]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var il = code.ToList();
        var save = AccessTools.Method(
            typeof(VRage.ModAPI.IMyStorage),
            nameof(VRage.ModAPI.IMyStorage.Save)
        );
        var start = AccessTools.Method(
            typeof(Parallel),
            nameof(Parallel.Start),
            [typeof(Action), typeof(WorkPriority)]
        );
        var saves = il.FindAll(i => i.Calls(save));
        var starts = il.FindAll(i => i.Calls(start));
        if (saves.Count != 1 || starts.Count != 1)
        {
            Common.Logger.Warning("Skipping the voxel stream fix. MyVoxelReplicable changed.");
            return il;
        }
        Replace(saves[0], nameof(Save));
        Replace(starts[0], nameof(Start));
        return il;
    }

    private static void Replace(CodeInstruction call, string method)
    {
        call.opcode = OpCodes.Call;
        call.operand = AccessTools.Method(typeof(VoxelStreamPatch), method);
    }

    private static void Save(VRage.ModAPI.IMyStorage storage, out byte[] data)
    {
        pending = null;
        if (storage is not MyStorageBase { AreDataCached: false } voxels)
        {
            storage.Save(out data);
            return;
        }
        pending = new VoxelSnapshot(voxels);
        data = pending.Raw;
    }

    private static Task Start(Action write, WorkPriority priority)
    {
        var snapshot = pending;
        pending = null;
        if (snapshot == null)
            return Parallel.Start(write, priority);
        return Parallel.Start(
            () =>
            {
                Data(write.Target) = snapshot.Compress();
                write();
                MySandboxGame.Static.Invoke(snapshot.Cache, nameof(VoxelStreamPatch));
            },
            priority
        );
    }

    // The packet's data is the only byte[] the game's lambda captures
    private static ref byte[] Data(object closure) =>
        ref AccessTools.FieldRefAccess<object, byte[]>(
            closure.GetType().GetFields().Single(f => f.FieldType == typeof(byte[]))
        )(closure);
}
