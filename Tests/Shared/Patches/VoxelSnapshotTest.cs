using System.IO;
using System.IO.Compression;
using System.Reflection;
using Shared.Patches;
using VRage.Game.Voxels;
using VRage.Voxels;
using VRageMath;
using Xunit;

namespace Tests.Shared.Patches;

// SE-3273: the copy of a storage a client gets is compressed off the game thread, so the voxels
// can change before it lands in the storage's cache
public class VoxelSnapshotTest
{
    [Fact]
    public void CachesWhatItCompressed()
    {
        var storage = FakeStorage.Create(out var fake);
        var snapshot = new VoxelSnapshot(storage);

        var sent = snapshot.Compress();
        Assert.Null(fake.Cached);
        snapshot.Cache();

        Assert.Same(sent, fake.Cached);
        Assert.Equal(fake.Voxels, Unzip(sent));
        Assert.Null(fake.Edited);
    }

    [Fact]
    public void AnEditKeepsTheOldVoxelsOutOfTheCache()
    {
        var storage = FakeStorage.Create(out var fake);
        var snapshot = new VoxelSnapshot(storage);

        snapshot.Compress();
        fake.Edited(Vector3I.Zero, Vector3I.One, MyStorageDataTypeFlags.Content);
        // A world save asks for the data too, which lets the storage take a cache again
        storage.GetVoxelData();
        snapshot.Cache();

        Assert.Null(fake.Cached);
        Assert.Null(fake.Edited);
    }

    private static byte[] Unzip(byte[] data)
    {
        using var zip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        var result = new MemoryStream();
        zip.CopyTo(result);
        return result.ToArray();
    }

    public class FakeStorage : DispatchProxy
    {
        internal readonly byte[] Voxels = [6, 1, 2, 3, 4, 5];
        internal byte[] Cached;
        internal System.Action<Vector3I, Vector3I, MyStorageDataTypeFlags> Edited;

        internal static IMyStorage Create(out FakeStorage fake)
        {
            var storage = Create<IMyStorage, FakeStorage>();
            fake = (FakeStorage)(object)storage;
            return storage;
        }

        protected override object Invoke(MethodInfo method, object[] args)
        {
            switch (method.Name)
            {
                case "add_RangeChanged":
                    Edited += (System.Action<Vector3I, Vector3I, MyStorageDataTypeFlags>)args[0];
                    return null;
                case "remove_RangeChanged":
                    Edited -= (System.Action<Vector3I, Vector3I, MyStorageDataTypeFlags>)args[0];
                    return null;
                case nameof(IMyStorage.GetVoxelData):
                    return Voxels;
                case nameof(IMyStorage.SetDataCache):
                    Cached = (byte[])args[0];
                    return null;
                default:
                    return method.ReturnType == typeof(bool) ? false : null;
            }
        }
    }
}
