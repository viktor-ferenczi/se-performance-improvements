// Not tested on .NET Framework, so it is left out there
#if NETCOREAPP
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using Sandbox.Game.World;
using Shared.Tools;
using VRage.FileSystem;
using VRage.Game.Models;

namespace ClientPlugin.Patches;

// Contributed by Fabi_137 (SE Join Loader).
//
// Joining the first server after a game start loads every character animation, one after the
// other on the game thread. The model cache is thread safe: it is locked, each model has a lock
// and an importer per thread. The game itself fills it from several threads in
// MyCharacter.Preload. The models stay loaded, so later joins find them in the cache.
// ReSharper disable once UnusedType.Global
[HarmonyPatch(typeof(MySession))]
internal static class ParallelAnimationsPatch
{
    // ReSharper disable once UnusedMember.Local
    [HarmonyPrefix]
    [HarmonyPatch("PreloadAnimations")]
    [EnsureCode("252efd63")]
    private static bool PreloadAnimationsPrefix(string relativeDirectory)
    {
        var config = Config.Current;
        if (!config.Enabled || !config.LoadAnimationsInParallel)
            return true;

        var content = MyFileSystem.ContentPath;
        var files = MyFileSystem.GetFiles(
            Path.Combine(content, relativeDirectory),
            "*.mwm",
            MySearchOption.AllDirectories
        );

        // A file failing to load is logged and skipped by the called method, same as before
        Parallel.ForEach(
            files ?? Enumerable.Empty<string>(),
            file =>
                MyModels.GetModelOnlyAnimationData(
                    file.Replace(content, string.Empty).TrimStart(Path.DirectorySeparatorChar)
                )
        );
        return false;
    }
}
#endif
