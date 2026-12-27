using System.IO;
using System.IO.Compression;
using VRage.Game.Voxels;
using VRage.Voxels;
using VRageMath;

namespace Shared.Patches;

// The uncompressed data of a storage, taken and cached on the game thread, compressed on any thread
internal sealed class VoxelSnapshot
{
    private readonly IMyStorage storage;
    private byte[] compressed;
    private volatile bool edited;

    internal readonly byte[] Raw;

    internal VoxelSnapshot(IMyStorage storage)
    {
        this.storage = storage;
        storage.RangeChanged += OnEdit;
        Raw = storage.GetVoxelData();
    }

    private void OnEdit(Vector3I min, Vector3I max, MyStorageDataTypeFlags changed) =>
        edited = true;

    internal byte[] Compress()
    {
        var stream = new MemoryStream(Raw.Length / 2);
        using (var zip = new GZipStream(stream, CompressionMode.Compress))
            zip.Write(Raw, 0, Raw.Length);
        return compressed = stream.ToArray();
    }

    // The next client gets the data without another snapshot, until somebody edits the voxels.
    // Only on the game thread: a world save reads AreDataCached twice and expects one answer.
    internal void Cache()
    {
        storage.RangeChanged -= OnEdit;
        if (!edited && !storage.Closed)
            storage.SetDataCache(compressed, compressed: true);
    }
}
