using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Sandbox.Game.Gui;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game.Gui;

namespace Shared.Patches
{
    // Every 10 ticks the local character's antenna receiver registers again each marker it
    // shows (antennas, beacons, players). MyHudLocationMarkers.RegisterMarker makes a new list
    // for every marker, and ProcessChanges drops the marker's previous list for the new one.
    // With many ships in antenna range that was a list and its array per marker per update.
    //
    // These replacements do the same, but take the lists from a pool and return the ones
    // ProcessChanges drops.
    [HarmonyPatch(typeof(MyHudLocationMarkers))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyHudLocationMarkersPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyHudLocationMarkersPatch),
            () => Config.Enabled && Config.FixMemory
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        private const int PoolLimit = 4096;
        private static readonly Stack<List<MyHudEntityParams>> Pool =
            new Stack<List<MyHudEntityParams>>();

        private static List<MyHudEntityParams> Rent()
        {
            lock (Pool)
                return Pool.Count != 0 ? Pool.Pop() : new List<MyHudEntityParams>();
        }

        private static void Return(List<MyHudEntityParams> list)
        {
            list.Clear();
            lock (Pool)
                if (Pool.Count < PoolLimit)
                    Pool.Push(list);
        }

        [HarmonyPrefix]
        [HarmonyPatch(
            nameof(MyHudLocationMarkers.RegisterMarker),
            typeof(long),
            typeof(MyHudEntityParams)
        )]
        [EnsureCode("b6130991")]
        private static bool RegisterMarkerPrefix(
            MyHudLocationMarkers __instance,
            long entityId,
            MyHudEntityParams hudParams
        )
        {
            lock (__instance.m_markerEntities)
            {
                __instance.m_markersToRemove.Remove(entityId);
                if (!__instance.m_markersToAdd.TryGetValue(entityId, out var list))
                {
                    list = Rent();
                    __instance.m_markersToAdd.Add(entityId, list);
                }

                if (!hudParams.ForceShow)
                {
                    foreach (var item in list)
                    {
                        if (!item.ForceShow)
                            return false;
                    }
                }

                list.Add(hudParams);
            }

            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MyHudLocationMarkers.ProcessChanges))]
        [EnsureCode("11a592d3")]
        private static bool ProcessChangesPrefix(MyHudLocationMarkers __instance)
        {
            var markers = __instance.m_markerEntities;
            var toAdd = __instance.m_markersToAdd;
            var toRemove = __instance.m_markersToRemove;
            lock (markers)
            {
                foreach (var item in toAdd)
                {
                    if (markers.TryGetValue(item.Key, out var previous) && previous != item.Value)
                        Return(previous);
                    markers[item.Key] = item.Value;
                }

                foreach (var entityId in toRemove)
                {
                    if (markers.TryGetValue(entityId, out var previous))
                    {
                        markers.Remove(entityId);
                        Return(previous);
                    }
                }

                if (toAdd.Count > 0 || toRemove.Count > 0)
                {
                    var flat = __instance.MarkerEntities;
                    flat.Clear();

                    // SortedList.Values allocates an enumerator, its indexer does not
                    var lists = markers.Values;
                    for (var i = 0; i < lists.Count; i++)
                        flat.AddRange(lists[i]);
                }

                toAdd.Clear();
                toRemove.Clear();
            }

            return false;
        }
    }
}
