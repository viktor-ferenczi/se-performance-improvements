using HarmonyLib;
using Sandbox.Game.World;
using Shared.Plugin;
using VRageMath;
using VRageMath.Spatial;

namespace Shared.Patches
{
    // FixFastClusterMoves: see FastClusterMove. Applied with the option off too, so it can be
    // switched at runtime; then it only reads a flag per call.
    [HarmonyPatch(typeof(MyClusterTree), nameof(MyClusterTree.MoveObject))]
    public static class MyClusterTreeFastPatch
    {
        private static bool enabled;
        private static double speed;

        internal static bool Enabled => enabled;
        internal static double Speed => speed;

        public static void Configure()
        {
            enabled = Common.Config.Enabled && Common.Config.FixFastClusterMoves;
            speed = Common.Config.FastClusterMoveSpeed;
        }

        [HarmonyPrefix]
        private static bool Prefix(MyClusterTree __instance, ulong id, BoundingBoxD aabb)
        {
            if (
                !enabled
                || !FastClusterMove.TryMove(
                    __instance,
                    id,
                    aabb,
                    MySession.Static?.GameplayFrameCounter ?? 0,
                    speed,
                    out var leftInPlace
                )
            )
                return true;

            if (leftInPlace > 0)
                Common.Logger.Info(
                    $"A fast body left its physics cluster on its own at {aabb.Center.X:F0},{aabb.Center.Y:F0},{aabb.Center.Z:F0}; {leftInPlace} bodies stay in place (the game would have rebuilt their cluster)"
                );
            return false;
        }
    }
}
