using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using ClientPlugin.Patches.Render;
using Mono.Cecil;
using Xunit;

namespace Tests.Client.Patches;

// Patches the game's VRage.Render11.dll in memory and uses its own key comparers. Skipped when
// the game is not installed; SE_BIN64 overrides the Bin64 folder.
public class MeshHashPrepatchTest
{
    private const BindingFlags Any =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    // About as many terrain cells as a planet has with extreme voxel quality
    private const int Meshes = 18000;

    private static readonly string Bin64 =
        Environment.GetEnvironmentVariable("SE_BIN64")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            OperatingSystem.IsWindows()
                ? @"C:\Program Files (x86)\Steam\steamapps\common\SpaceEngineers\Bin64"
                : ".steam/steam/steamapps/common/SpaceEngineers/Bin64"
        );

    private static Assembly Load(bool patched)
    {
        var path = Path.Combine(Bin64, "VRage.Render11.dll");
        if (!File.Exists(path))
            return null;

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Bin64);
        using var assembly = AssemblyDefinition.ReadAssembly(
            path,
            new ReaderParameters { AssemblyResolver = resolver }
        );
        if (patched)
        {
            MeshHashPrepatch.Prepatch(assembly);
            Assert.Equal("applied: 4 hash codes fixed", MeshHashPrepatch.Result);

            // A second run does not recognize the code, so it leaves the assembly alone
            MeshHashPrepatch.Prepatch(assembly);
            Assert.StartsWith("skipped", MeshHashPrepatch.Result);
        }

        var image = new MemoryStream();
        assembly.Write(image);
        var context = new AssemblyLoadContext("MeshHashPrepatchTest", isCollectible: true);
        context.Resolving += (c, name) =>
        {
            var file = Path.Combine(Bin64, name.Name + ".dll");
            return File.Exists(file) ? c.LoadFromAssemblyPath(file) : null;
        };
        image.Position = 0;
        return context.LoadFromStream(image);
    }

    private static object Key(Type type, int mesh, int lod, int last)
    {
        var id = Activator.CreateInstance(type.GetField("Mesh", Any).FieldType);
        id.GetType().GetField("Index", Any).SetValue(id, mesh);
        var key = Activator.CreateInstance(type);
        type.GetField("Mesh", Any).SetValue(key, id);
        type.GetField("Lod", Any).SetValue(key, lod);
        type.GetField("Part", Any)?.SetValue(key, last);
        type.GetField("Section", Any)?.SetValue(key, $"Section{last}");
        return key;
    }

    private static int Hash(object comparer, object key) =>
        (int)
            comparer
                .GetType()
                .GetMethod("GetHashCode", new[] { key.GetType() })
                .Invoke(comparer, new[] { key });

    [Theory]
    [InlineData("MyMeshPart")]
    [InlineData("MyLodMesh")]
    [InlineData("MyMeshSection")]
    public void KeysOfDifferentMeshesDoNotCollide(string name)
    {
        var type = Load(patched: true)?.GetType($"VRageRender.{name}", true);
        if (type == null)
            return;

        var comparer = type.GetField("Comparer", Any).GetValue(null);
        var hashes = new HashSet<int>();
        var index = (IDictionary)
            Activator.CreateInstance(
                typeof(Dictionary<,>).MakeGenericType(type, typeof(int)),
                comparer
            );
        for (var mesh = 0; mesh < Meshes; mesh++)
        {
            hashes.Add(Hash(comparer, Key(type, mesh, 0, 0)));
            index.Add(Key(type, mesh, mesh % 3, mesh % 5), mesh);
        }

        Assert.Equal(Meshes, hashes.Count);
        for (var mesh = 0; mesh < Meshes; mesh++)
            Assert.Equal(mesh, index[Key(type, mesh, mesh % 3, mesh % 5)]);
        Assert.False(index.Contains(Key(type, Meshes, 0, 0)));
    }

    [Fact]
    public void MeshIdHashesTheMesh()
    {
        var type = Load(patched: true)?.GetType("VRageRender.MyLodMesh", true);
        if (type == null)
            return;

        var hashes = Enumerable
            .Range(0, 100)
            .Select(i => type.GetField("Mesh", Any).GetValue(Key(type, i, 0, 0)).GetHashCode());
        Assert.Equal(Enumerable.Range(0, 100), hashes);
    }

    // Fails once the game fixes the bug, so the prepatch can be removed
    [Fact]
    public void TheGameStillHasTheBug()
    {
        var type = Load(patched: false)?.GetType("VRageRender.MyLodMesh", true);
        if (type == null)
            return;

        var comparer = type.GetField("Comparer", Any).GetValue(null);
        Assert.Single(
            Enumerable.Range(0, 100).Select(i => Hash(comparer, Key(type, i, 0, 0))).Distinct()
        );
    }
}
