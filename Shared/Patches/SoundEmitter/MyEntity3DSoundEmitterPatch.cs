using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sandbox.Game.Entities;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;

namespace Shared.Patches
{
    // A dedicated server plays no sound: its MyAudio.Static is MyNullAudio, which never plays a
    // sound, is never close enough to hear one and has no loopable cues. Still, every block with
    // a sound emitter updates it every 10 ticks (MyCubeBlock.UpdateBeforeSimulation10 and the
    // weapon, tool and life support updates), which applies the emitter's pending delegate
    // lists and asks them whether a player could hear it. With null audio that update can only
    // return early, so on a dedicated server the patch skips it (SE-2600).
    //
    // Offline and hosted games play sound, so the patch applies only where Game.IsDedicated.
    [HarmonyPatch(typeof(MyEntity3DSoundEmitter))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    public static class MyEntity3DSoundEmitterPatch
    {
        private static IPluginConfig Config => Common.Config;

        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyEntity3DSoundEmitterPatch),
            () =>
                Config.Enabled
                && Config.FixDsSoundEmitters
                && Sandbox.Engine.Platform.Game.IsDedicated
        );

        private static bool Prepare() => Optional.Prepare();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Update() => Optional.Update();

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MyEntity3DSoundEmitter.Update))]
        [EnsureCode("cb96881e")]
        private static bool UpdatePrefix() => false;
    }
}
