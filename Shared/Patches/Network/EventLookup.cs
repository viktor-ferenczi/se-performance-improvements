using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.World;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.Network;

namespace Shared.Patches
{
    // Every MyMultiplayer.RaiseEvent finds its call site in MyEventTable.m_associateObjectLookup,
    // a dictionary keyed by the getter lambda (x => x.OnSomeEvent). A delegate hashes by its
    // target and type, and the non-capturing lambdas of a class share one target (the compiler's
    // <>c singleton), so the getters of one delegate type in a class share a hash and every
    // lookup compares method handles along the chain. On .NET Framework the hash is the
    // delegate type's alone, so even more getters collide.
    //
    // The getters are cached static instances, so this swaps each table's dictionary for one
    // keyed by reference: same entries, one compare per lookup. A miss still resolves the call
    // site through the getter's MethodInfo, as before, so the call site found never changes. A
    // getter made anew on every call would add an entry per call; the game makes none (probe in
    // Tools/EventLookup, SE-2599).
    //
    // No Harmony patch: a table is swapped once the session is ready, and new tables when the type
    // table grows. Turning the option off swaps them back. The swap relies on the lookup being a
    // pure cache, so it is done only while the methods below still hash as expected.
    public static class EventLookup
    {
        private static IPluginConfig Config => Common.Config;

        private static readonly AccessTools.FieldRef<
            MyReplicationLayerBase,
            MyTypeTable
        > TypeTable = AccessTools.FieldRefAccess<MyReplicationLayerBase, MyTypeTable>(
            "m_typeTable"
        );

        private static readonly AccessTools.FieldRef<
            MyTypeTable,
            List<MySynchronizedTypeInfo>
        > Types = AccessTools.FieldRefAccess<MyTypeTable, List<MySynchronizedTypeInfo>>(
            "m_idToType"
        );

        private static readonly AccessTools.FieldRef<
            MyEventTable,
            ConcurrentDictionary<object, CallSite>
        > Lookup = AccessTools.FieldRefAccess<MyEventTable, ConcurrentDictionary<object, CallSite>>(
            "m_associateObjectLookup"
        );

        // Method body hashes the swap relies on, as EnsureCode checks them for patches
        private static readonly (string Method, string Hashes)[] ExpectedCode =
        {
            ("ctor", "e4aa8968"),
            (nameof(MyEventTable.Get), "2007be6a"),
            (nameof(MyEventTable.TryGet), "7697b53b"),
        };

        private static bool? codeMatches;
        private static bool failed;
        private static MyTypeTable swept;
        private static int sweptTypes;
        private static bool sweptOn;

        // Called on every update
        public static void Update()
        {
            if (failed || MySession.Static?.Ready != true)
                return;

            // A failure turns off this fix only, not the plugin's other updates
            try
            {
                Sweep();
            }
            catch (Exception e)
            {
                failed = true;
                Common.Logger.Error(e, "FixEventLookup failed and is off until restart");
            }
        }

        private static void Sweep()
        {
            var on = Config.Enabled && Config.FixEventLookup && CodeMatches();
            var table = TypeTable(MyMultiplayer.ReplicationLayer);
            var types = Types(table);
            var count = types.Count;
            if (table == swept && on == sweptOn && count == sweptTypes)
                return;

            // Off, with none of this layer's tables swapped: leave the game's dictionaries alone
            if (!on && !(table == swept && sweptOn))
            {
                swept = table;
                sweptTypes = count;
                sweptOn = false;
                return;
            }

            // Only the tables added since the last sweep, unless the layer or the option changed
            var from = table == swept && on == sweptOn ? sweptTypes : 0;
            if (from == 0)
                Swap(table.StaticEventTable, on);
            // A copy: the type table may grow on another thread meanwhile
            foreach (var info in types.ToArray().Skip(from))
                Swap(info.EventTable, on);

            swept = table;
            sweptTypes = count;
            sweptOn = on;
        }

        private static void Swap(MyEventTable table, bool byReference)
        {
            // A lookup racing with the swap may add its entry to the old dictionary and miss in
            // the new one once: it is a cache, the next lookup fills it again
            ref var lookup = ref Lookup(table);
            lookup = byReference
                ? new ConcurrentDictionary<object, CallSite>(lookup, ByReference.Instance)
                : new ConcurrentDictionary<object, CallSite>(lookup);
        }

        private static bool CodeMatches()
        {
            if (codeMatches.HasValue)
                return codeMatches.Value;

            codeMatches = true;
            foreach (var (name, hashes) in ExpectedCode)
            {
                var hash = (
                    name == "ctor"
                        ? AccessTools
                            .Constructor(
                                typeof(MyEventTable),
                                new[] { typeof(MySynchronizedTypeInfo) }
                            )
                            .HashBody()
                        : AccessTools
                            .GetDeclaredMethods(typeof(MyEventTable))
                            .Single(m => m.Name == name && m.IsGenericMethodDefinition)
                            // Harmony reads the body of a closed method only
                            .MakeGenericMethod(typeof(object))
                            .HashBody()
                ).ToString("x8");
                if ($"|{hashes}|".Contains($"|{hash}|"))
                    continue;

                Common.Logger.Warning(
                    $"FixEventLookup is off: code change in MyEventTable.{name}; expected {hashes}, actual {hash}"
                );
                codeMatches = false;
            }
            return codeMatches.Value;
        }

        // The .NET Framework target has no built-in reference equality comparer
        private sealed class ByReference : IEqualityComparer<object>
        {
            internal static readonly ByReference Instance = new ByReference();

            bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);

            public int GetHashCode(object value) =>
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }
    }
}
