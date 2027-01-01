// DO NOT USE A NAMESPACE HERE!
// CRITICAL: Pulsar locates this class via assembly.GetType("Preloader"), which only succeeds
// for a top-level type with no namespace.

// The Cecil pre-patches are IlInjectorPrepatch (FixScriptCounter) and MeshHashPrepatch
// (FixMeshLookups). TargetDLLs names the assembly of each only while its option is on in the
// config file, so with an option off the loader leaves that assembly alone. Finish() runs after Pulsar's
// game assembly resolver is in place but before the game's Main, which is the only point early
// enough to get a Harmony hook onto MyInitializer.InvokeBeforeRun. When that hook runs, the game's filesystem and logging are ready
// but MySandboxGame has not started its startup preloading yet, which is what the patches in the
// "Early" category need. See ClientPlugin.Plugin.InstallEarlyBootstrap.
//
// ReSharper disable once UnusedType.Global
public class Preloader
{
    private static readonly bool FixScriptCounter = Shared.Tools.PreloadConfig.ReadBool(
        false,
        "FixScriptCounter"
    );

    private static readonly bool FixMeshLookups =
        Shared.Tools.PreloadConfig.ReadBool(false, "Enabled", missing: true)
        && Shared.Tools.PreloadConfig.ReadBool(false, "FixMeshLookups", missing: true);

    // ReSharper disable once UnusedMember.Global
    public static System.Collections.Generic.IEnumerable<string> TargetDLLs
    {
        get
        {
            if (FixScriptCounter)
                yield return "VRage.Library.dll";
            if (FixMeshLookups)
                yield return "VRage.Render11.dll";
        }
    }

    // ReSharper disable once UnusedMember.Global
    public static void Patch(Mono.Cecil.AssemblyDefinition assembly)
    {
        if (assembly.Name.Name == "VRage.Library")
            Shared.Patches.IlInjectorPrepatch.Prepatch(assembly);
        else if (assembly.Name.Name == "VRage.Render11")
            ClientPlugin.Patches.Render.MeshHashPrepatch.Prepatch(assembly);
    }

    // ReSharper disable once UnusedMember.Global
    public static void Finish()
    {
        ClientPlugin.Plugin.InstallEarlyBootstrap();
    }
}
