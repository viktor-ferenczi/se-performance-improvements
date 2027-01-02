using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using Sandbox.Game.SessionComponents;
using VRage.Game.Entity;

namespace IgcRelay;

/// <summary>The fix in the Performance plugin (FixIgcBroadcasts), reached by reflection.</summary>
public static class Fix
{
    static readonly object config = AppDomain
        .CurrentDomain.GetAssemblies()
        .Where(a => a.GetType("Shared.Patches.IgcBroadcastPatch") != null)
        .Select(a => AccessTools.Property(a.GetType("Shared.Plugin.Common"), "Config"))
        .Single()
        .GetValue(null);

    public static readonly MethodInfo Update = AccessTools.Method(
        typeof(MyIGCSystemSessionComponent),
        nameof(MyIGCSystemSessionComponent.UpdateBeforeSimulation)
    );

    /// <summary>The option. Performance applies or removes the patch in its next update.</summary>
    public static bool On
    {
        set => AccessTools.Property(config.GetType(), "FixIgcBroadcasts").SetValue(config, value);
    }

    public static bool Applied =>
        Harmony
            .GetPatchInfo(Update)
            .Prefixes.Any(p => p.PatchMethod.DeclaringType?.Name == "IgcBroadcastPatch");

    /// <summary>
    /// Removes the transpiler that drops the shared answers before the message callbacks, so the callbacks get stale
    /// answers. The check has to find those.
    /// </summary>
    public static void RemoveCallbackGuard()
    {
        var guard = Harmony
            .GetPatchInfo(Update)
            .Transpilers.Single(p => p.PatchMethod.DeclaringType?.Name == "IgcBroadcastPatch");
        new Harmony("IgcRelay").Unpatch(Update, guard.PatchMethod);
    }

    /// <summary>Relay walks from a grid, without those of <see cref="Walk"/>.</summary>
    public static long Walks;

    static bool mine;

    /// <summary>The game's own answer: a relay walk of its own.</summary>
    public static bool Walk(MyEntity listener, MyDataBroadcaster antenna, long identity)
    {
        mine = true;
        try
        {
            return antenna != null
                && MyAntennaSystem
                    .Static.GetAllRelayedBroadcasters(
                        listener,
                        identity,
                        mutual: false,
                        new HashSet<MyDataBroadcaster>()
                    )
                    .Contains(antenna);
        }
        finally
        {
            mine = false;
        }
    }

    [HarmonyPatch(
        typeof(MyAntennaSystem),
        nameof(MyAntennaSystem.GetAllRelayedBroadcasters),
        typeof(MyEntity),
        typeof(long),
        typeof(bool),
        typeof(HashSet<MyDataBroadcaster>),
        typeof(bool)
    )]
    static class WalkPatch
    {
        static void Prefix()
        {
            if (!mine)
                Walks++;
        }
    }
}
