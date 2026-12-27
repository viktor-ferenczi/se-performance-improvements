using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Shared.Tools;

namespace ClientPlugin.Patches.Render;

// Fixes the hash codes of the renderer's mesh lookup keys (FixMeshLookups).
//
// MeshId.GetHashCode hashes its shared comparer object instead of the mesh. Every mesh gets the
// same hash, so the lookups in MyMeshes (VoxelPartIndex, LodMeshIndex, PartIndex, SectionIndex)
// walk one long chain of all the meshes.
// MyLodMesh has a second bug: it casts the hash shifted left by 16 bits to ushort, which is
// always zero, so passing the mesh would not help there.
//
// It is a prepatch, not a Harmony patch, because .NET 10 can inline the original hash into a
// dictionary's code compiled before the patch. The dictionary then mixes both hashes and loses
// entries. It does nothing if any of the methods differs from the expected code.
public static class MeshHashPrepatch
{
    private const int Prime = 397;

    // Key type, the field hashed after Mesh and Lod, hash of the original comparer code
    private static readonly (string Key, string Last, string Expected)[] Keys =
    {
        ("MyMeshPart", "Part", "deb9574e"),
        ("MyLodMesh", null, "79cd40c1"),
        ("MyMeshSection", "Section", "67159641"),
    };

    private const string ExpectedMeshId = "ad7d2872";

    // What happened, for the plugin to log once logging is up
    public static string Result { get; private set; } = "not run";

    public static void Prepatch(AssemblyDefinition assembly)
    {
        var module = assembly.MainModule;
        var meshId = module.GetType("VRageRender.MeshId");
        var index = Field(meshId, "Index");
        var meshIdHash = meshId?.Methods.FirstOrDefault(m => m.Name == "GetHashCode");

        var actual = new List<string> { CodeHash(meshIdHash) };
        var expected = new List<string> { ExpectedMeshId };
        var comparers = new List<(TypeDefinition Key, FieldDefinition Last, MethodDefinition Hash)>();
        foreach (var (name, last, code) in Keys)
        {
            var key = module.GetType($"VRageRender.{name}");
            var hash = key
                ?.NestedTypes.FirstOrDefault(t => t.Name == $"{name}ComparerType")
                ?.Methods.FirstOrDefault(m => m.Name == "GetHashCode" && m.Parameters.Count == 1);
            comparers.Add((key, last == null ? null : Field(key, last), hash));
            actual.Add(CodeHash(hash));
            expected.Add(code);
        }

        if (!actual.SequenceEqual(expected))
        {
            Result = $"skipped: unexpected code (game update?): {string.Join(", ", actual)}";
            return;
        }

        var il = Clear(meshIdHash);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, index);
        il.Emit(OpCodes.Ret);

        foreach (var (key, last, hash) in comparers)
        {
            // String.GetHashCode as the original code calls it
            var getHashCode =
                hash.Body.Instructions.Last(i => i.OpCode == OpCodes.Callvirt).Operand
                as MethodReference;

            il = Clear(hash);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, Field(key, "Mesh"));
            il.Emit(OpCodes.Ldfld, index);
            Mix(il, Field(key, "Lod"), null);
            if (last != null)
                Mix(il, last, last.FieldType.IsPrimitive ? null : getHashCode);
            il.Emit(OpCodes.Ret);
        }

        Result = $"applied: {comparers.Count + 1} hash codes fixed";
    }

    // hash = hash * Prime ^ field
    private static void Mix(ILProcessor il, FieldDefinition field, MethodReference getHashCode)
    {
        il.Emit(OpCodes.Ldc_I4, Prime);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldfld, field);
        if (getHashCode != null)
            il.Emit(OpCodes.Callvirt, getHashCode);
        il.Emit(OpCodes.Xor);
    }

    private static ILProcessor Clear(MethodDefinition method)
    {
        method.Body.Instructions.Clear();
        return method.Body.GetILProcessor();
    }

    private static FieldDefinition Field(TypeDefinition type, string name) =>
        type?.Fields.FirstOrDefault(f => f.Name == name && !f.IsStatic);

    private static string CodeHash(MethodDefinition method) =>
        method?.Body.Instructions.HashInstructions().CombineHashCodes().ToString("x8") ?? "missing";
}
