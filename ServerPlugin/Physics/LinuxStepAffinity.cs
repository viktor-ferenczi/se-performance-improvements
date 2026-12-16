using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Sandbox.Engine.Physics;

namespace ServerPlugin.Physics;

// Linux threads inherit the creator's mask. Keep the game thread free outside physics
// so pools started later, including programmable block workers, can use all allowed CPUs.
[HarmonyPatch(typeof(MyPhysics), "StepWorlds")]
internal sealed class LinuxStepAffinity(int main, byte[] pinned, Action<Exception> onFailure)
{
    internal static LinuxStepAffinity Current;
    private readonly byte[] previous = new byte[pinned.Length];
    private bool active;

    private static bool Prepare() => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

    private static void Prefix(out LinuxStepAffinity __state) => __state = Current?.Enter();

    private static void Finalizer(LinuxStepAffinity __state) => __state?.Leave();

    private readonly int slot = Array.FindIndex(pinned, b => b != 0);

    private LinuxStepAffinity Enter()
    {
        if (active || LinuxCpu.gettid() != main)
            return null;
        try
        {
            LinuxCpu.ReadAllowed(0, previous);
            if ((previous[slot] & pinned[slot]) == 0)
                throw new InvalidOperationException(
                    "Physics CPU outside current game thread affinity"
                );
            LinuxCpu.Set(0, pinned);
            active = true;
            return this;
        }
        catch (Exception ex)
        {
            onFailure(ex);
            return null;
        }
    }

    private void Leave()
    {
        if (!active)
            return;
        active = false;
        try
        {
            LinuxCpu.Set(0, previous);
        }
        catch (Exception ex)
        {
            onFailure(ex);
        }
    }
}
