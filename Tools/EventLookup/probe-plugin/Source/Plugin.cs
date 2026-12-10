using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.World;
using VRage.Network;
using VRage.Plugins;

namespace EventProbe;

// Test plugin for FixEventLookup (SE-2599). Writes into EVENT_PROBE_DIR:
//
// ticks.log   every 10 s: tick rate, tick time percentiles and the main thread's busy time per
//             tick (MySession.Update, so not the wait for the next tick), and the option's state
// events.log  with EVENT_PROBE_PASSES=N: N passes, EVENT_PROBE_EVERY ticks apart, after
//             EVENT_PROBE_WARMUP ticks. Each pass walks every event table of the replication
//             layer and reports:
//             - how the call-site lookup (m_associateObjectLookup) is keyed: its comparer, and
//               how many keys share a default (Delegate.GetHashCode) hash with each other
//             - duplicates: keys that are equal delegates but different instances. Each one is
//               a getter created on every call; a reference comparer adds an entry per call
//             - resolve: every key looked up through the table (whatever comparer it has) and
//               through the vanilla miss path (getter(arg).Method -> m_methodInfoLookup) must
//               give the same call site
//             - bench: lookups of the same keys in a default-comparer and a reference-comparer
//               copy, ns per lookup, uniform and weighted by the calls counted in the window
//             - with EVENT_PROBE_COUNT=1: lookups per tick and the most frequent keys. Counting
//               patches MyEventTable.TryGet, so leave it off in timing runs.
public class Plugin : IPlugin
{
    private static readonly string Dir = Environment.GetEnvironmentVariable("EVENT_PROBE_DIR");
    private static readonly int Warmup = Env("EVENT_PROBE_WARMUP", 1200);
    private static readonly int Passes = Env("EVENT_PROBE_PASSES", 0);
    private static readonly int Every = Env("EVENT_PROBE_EVERY", 1800);
    private static readonly bool Count = Env("EVENT_PROBE_COUNT", 0) != 0;

    private static readonly FieldInfo TypeTableField = AccessTools.Field(
        typeof(MyReplicationLayerBase),
        "m_typeTable"
    );
    private static readonly FieldInfo IdToTypeField = AccessTools.Field(
        typeof(MyTypeTable),
        "m_idToType"
    );
    private static readonly FieldInfo LookupField = AccessTools.Field(
        typeof(MyEventTable),
        "m_associateObjectLookup"
    );
    private static readonly FieldInfo MethodInfoLookupField = AccessTools.Field(
        typeof(MyEventTable),
        "m_methodInfoLookup"
    );

    private readonly Stopwatch window = new();
    private readonly List<double> ticks = new(1024);
    private long last;
    private int tick;
    private int countStart;
    private int passesDone;

    // Main thread time in MySession.Update per tick, in Stopwatch ticks
    internal static readonly List<long> Busy = new(1024);

    // Counting comparers by event table (EVENT_PROBE_COUNT=1)
    private static readonly Dictionary<MyEventTable, CountingComparer> Counters = new();

    private static readonly Dictionary<Type, Func<Delegate, object, Delegate>> Invokers = new();
    private static readonly Dictionary<Type, Type> ConcreteTypes = new();

    private static int Env(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;

    public void Init(object gameInstance)
    {
        if (Dir == null)
            return;
        Directory.CreateDirectory(Dir);
        new Harmony("EventProbe").PatchAll(typeof(Plugin).Assembly);
    }

    public void Dispose() { }

    public void Update()
    {
        if (Dir == null || MySession.Static?.Ready != true)
            return;

        tick++;
        Ticks();

        // Also tables registered later
        if (Count && tick % 600 == 1)
            InstallCounters();

        if (passesDone < Passes && tick >= Warmup && (tick - Warmup) % Every == 0)
        {
            passesDone++;
            try
            {
                Pass();
            }
            catch (Exception e)
            {
                Write("events.log", $"pass {passesDone} failed: {e}\n");
            }
            if (passesDone == Passes)
                Write("events.log", "done\n");
        }
    }

    private static void Write(string file, string text) =>
        File.AppendAllText(Path.Combine(Dir, file), text);

    private static string OptionState()
    {
        var common = AccessTools.TypeByName("Shared.Plugin.Common");
        var config = common?.GetProperty("Config")?.GetValue(null);
        return config?.GetType().GetProperty("FixEventLookup")?.GetValue(config)?.ToString()
            ?? "na";
    }

    private void Ticks()
    {
        var now = Stopwatch.GetTimestamp();
        if (last != 0)
            ticks.Add((now - last) * 1000.0 / Stopwatch.Frequency);
        last = now;
        if (!window.IsRunning)
        {
            window.Start();
            return;
        }
        if (window.Elapsed.TotalSeconds < 10)
            return;

        var secs = window.Elapsed.TotalSeconds;
        ticks.Sort();
        var busy = Busy.Select(b => b * 1000.0 / Stopwatch.Frequency).OrderBy(b => b).ToList();
        Busy.Clear();
        var m = busy.Count;
        double B(double q) => m == 0 ? 0 : busy[Math.Min(m - 1, (int)(q * m))];
        var n = ticks.Count;
        double P(double q) => n == 0 ? 0 : ticks[Math.Min(n - 1, (int)(q * n))];
        Write(
            "ticks.log",
            string.Format(
                CultureInfo.InvariantCulture,
                "{0:O} tick={1} ticks={2} ups={3:F2} mean_ms={4:F3} p50_ms={5:F2} p99_ms={6:F2} max_ms={7:F2} busy_mean_ms={9:F3} busy_p50_ms={10:F3} busy_p99_ms={11:F2} busy_max_ms={12:F2} option={8}\n",
                DateTime.UtcNow,
                tick,
                n,
                n / secs,
                n == 0 ? 0 : ticks.Sum() / n,
                P(0.5),
                P(0.99),
                n == 0 ? 0 : ticks[n - 1],
                OptionState(),
                m == 0 ? 0 : busy.Sum() / m,
                B(0.5),
                B(0.99),
                m == 0 ? 0 : busy[m - 1]
            )
        );
        ticks.Clear();
        window.Restart();
    }

    private sealed class Table
    {
        public string Name;
        public Type OwnerType; // null for the static event table
        public MyEventTable EventTable;
        public ConcurrentDictionary<object, CallSite> Lookup;
        public ConcurrentDictionary<object, CallSite> DefaultCopy;
        public ConcurrentDictionary<object, CallSite> ReferenceCopy;
    }

    private static List<(string Name, Type Owner, MyEventTable EventTable)> EventTables()
    {
        var typeTable = (MyTypeTable)TypeTableField.GetValue(MyMultiplayer.ReplicationLayer);
        var infos = ((IEnumerable)IdToTypeField.GetValue(typeTable))
            .Cast<MySynchronizedTypeInfo>()
            .ToArray();
        var tables = new List<(string, Type, MyEventTable)>
        {
            ("<static>", null, typeTable.StaticEventTable),
        };
        tables.AddRange(infos.Select(i => (i.Type.Name, i.Type, i.EventTable)));
        return tables;
    }

    private static void InstallCounters()
    {
        foreach (var (_, _, eventTable) in EventTables())
        {
            if (Counters.ContainsKey(eventTable))
                continue;
            var counter = new CountingComparer();
            var lookup = (ConcurrentDictionary<object, CallSite>)LookupField.GetValue(eventTable);
            LookupField.SetValue(
                eventTable,
                new ConcurrentDictionary<object, CallSite>(lookup, counter)
            );
            Counters[eventTable] = counter;
        }
        foreach (var c in Counters.Values)
            c.Reset(); // the copies above called GetHashCode
    }

    private void Pass()
    {
        var sb = new StringBuilder();
        var tables = EventTables().Select(t => MakeTable(t.Name, t.Owner, t.EventTable)).ToList();
        var keyed = tables.SelectMany(t => t.Lookup.Keys.Select(k => (Table: t, Key: k))).ToList();
        var comparers = tables
            .GroupBy(t => ComparerName(t.Lookup))
            .Select(g => $"{g.Key}:{g.Count()}");
        sb.AppendLine(
            $"pass {passesDone} tick={tick} layer={MyMultiplayer.ReplicationLayer.GetType().Name} tables={tables.Count} tables_with_keys={tables.Count(t => t.Lookup.Count > 0)} keys={keyed.Count} comparers={string.Join(",", comparers)}"
        );

        // Keys sharing a default hash within one table land in one bucket chain there
        long probes = 0;
        var maxGroup = 0;
        foreach (var t in tables)
        {
            foreach (var g in t.Lookup.Keys.GroupBy(k => k.GetHashCode()))
            {
                var c = g.Count();
                probes += (long)c * c;
                maxGroup = Math.Max(maxGroup, c);
            }
        }
        sb.AppendLine(
            FormattableString.Invariant(
                $"default_hash: max_group={maxGroup} mean_group_per_key={(keyed.Count == 0 ? 0 : (double)probes / keyed.Count):F2}"
            )
        );

        // Micro benchmark on the live keys, before anything could cache their MethodInfo
        if (keyed.Count > 0)
        {
            var (d, r) = Bench(keyed);
            sb.AppendLine(
                FormattableString.Invariant($"bench_uniform: default_ns={d:F1} reference_ns={r:F1}")
            );
        }

        if (Count)
            CountReport(sb, tables);

        // Equal delegates that are different instances
        var duplicates = 0;
        foreach (var t in tables)
        {
            var keys = t.Lookup.Keys.ToList();
            for (var i = 0; i < keys.Count; i++)
            for (var j = i + 1; j < keys.Count; j++)
                if (!ReferenceEquals(keys[i], keys[j]) && keys[i].Equals(keys[j]))
                {
                    duplicates++;
                    if (duplicates <= 10)
                        sb.AppendLine($"  duplicate {t.Name}: {Describe(keys[i])}");
                }
        }
        sb.AppendLine($"duplicates={duplicates}");

        // Both lookup paths must give the same call site for every key
        int same = 0,
            differ = 0,
            failed = 0;
        foreach (var (t, key) in keyed)
        {
            try
            {
                t.Lookup.TryGetValue(key, out var site);
                t.DefaultCopy.TryGetValue(key, out var siteDefault);
                var vanilla = VanillaResolve(t, (Delegate)key);
                if (ReferenceEquals(site, vanilla) && ReferenceEquals(siteDefault, vanilla))
                    same++;
                else
                {
                    differ++;
                    if (differ <= 10)
                        sb.AppendLine(
                            $"  differ {t.Name}: {Describe(key)} table={site?.MethodInfo?.Name} vanilla={vanilla?.MethodInfo?.Name}"
                        );
                }
            }
            catch (Exception e)
            {
                failed++;
                if (failed <= 10)
                    sb.AppendLine(
                        $"  failed {t.Name}: {Describe(key)} {e.GetType().Name}: {e.Message}"
                    );
            }
        }
        sb.AppendLine($"resolve: keys={keyed.Count} same={same} differ={differ} failed={failed}");

        foreach (var t in tables.OrderByDescending(t => t.Lookup.Count).Take(5))
            sb.AppendLine($"  table {t.Name}: keys={t.Lookup.Count}");

        Write("events.log", sb.ToString());
    }

    private void CountReport(StringBuilder sb, List<Table> tables)
    {
        var window = Math.Max(1, tick - countStart);
        countStart = tick;
        var hits = new List<(Table Table, object Key, long N)>();
        long lookups = 0,
            equals = 0,
            equalsTicks = 0;
        foreach (var t in tables)
        {
            if (!Counters.TryGetValue(t.EventTable, out var c))
                continue;
            var (l, e, et, perKey) = c.Take();
            lookups += l;
            equals += e;
            equalsTicks += et;
            hits.AddRange(
                perKey.Where(kv => t.Lookup.ContainsKey(kv.Key)).Select(kv => (t, kv.Key, kv.Value))
            );
        }
        sb.AppendLine(
            FormattableString.Invariant(
                $"count: ticks={window} lookups_per_tick={(double)lookups / window:F1} equals_per_tick={(double)equals / window:F1} equals_per_lookup={(lookups == 0 ? 0 : (double)equals / lookups):F2} equals_ms_per_tick={equalsTicks * 1000.0 / Stopwatch.Frequency / window:F5} equals_ns_each={(equals == 0 ? 0 : equalsTicks * 1e9 / Stopwatch.Frequency / equals):F0}"
            )
        );
        var total = hits.Sum(h => h.N);
        if (total == 0)
            return;

        // About 200k lookups in the mix the game made them
        var weighted = new List<(Table, object)>();
        var scale = 200_000.0 / total;
        foreach (var h in hits)
            for (var i = 0; i < Math.Max(1, (int)(h.N * scale)); i++)
                weighted.Add((h.Table, h.Key));
        var rng = new Random(1);
        for (var i = weighted.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (weighted[i], weighted[j]) = (weighted[j], weighted[i]);
        }
        var (d, r) = Bench(weighted);
        sb.AppendLine(
            FormattableString.Invariant(
                $"bench_weighted: default_ns={d:F1} reference_ns={r:F1} est_saving_ms_per_tick={(d - r) * lookups / window / 1e6:F4}"
            )
        );
        foreach (var h in hits.OrderByDescending(h => h.N).Take(10))
        {
            var group = h.Table.Lookup.Keys.Count(k => k.GetHashCode() == h.Key.GetHashCode());
            sb.AppendLine(
                FormattableString.Invariant(
                    $"  top {(double)h.N / window:F2}/tick {h.Table.Name}: {Describe(h.Key)} hash_group={group}"
                )
            );
        }
    }

    private static Table MakeTable(string name, Type owner, MyEventTable eventTable)
    {
        var lookup = (ConcurrentDictionary<object, CallSite>)LookupField.GetValue(eventTable);
        var pairs = lookup.ToArray();
        return new Table
        {
            Name = name,
            OwnerType = owner,
            EventTable = eventTable,
            Lookup = lookup,
            DefaultCopy = new ConcurrentDictionary<object, CallSite>(pairs),
            ReferenceCopy = new ConcurrentDictionary<object, CallSite>(pairs, ByReference.Instance),
        };
    }

    // What MyEventTable.TryGet does on a miss: call the getter, look up the method it returns
    private static CallSite VanillaResolve(Table t, Delegate getter)
    {
#pragma warning disable SYSLIB0050
        var arg =
            t.OwnerType == null
                ? null
                : System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
                    Concrete(t.OwnerType)
                );
#pragma warning restore SYSLIB0050
        var method = Invoker(getter.GetType())(getter, arg).Method;
        var methods =
            (Dictionary<MethodInfo, CallSite>)MethodInfoLookupField.GetValue(t.EventTable);
        return methods.TryGetValue(method, out var site) ? site : null;
    }

    // Calls a getter without DynamicInvoke, which would cache its MethodInfo
    private static Func<Delegate, object, Delegate> Invoker(Type getterType)
    {
        if (Invokers.TryGetValue(getterType, out var invoker))
            return invoker;
        var g = Expression.Parameter(typeof(Delegate));
        var a = Expression.Parameter(typeof(object));
        var argType = getterType.GetGenericArguments()[0];
        var call = Expression.Invoke(
            Expression.Convert(g, getterType),
            Expression.Convert(a, argType)
        );
        invoker = Expression
            .Lambda<Func<Delegate, object, Delegate>>(
                Expression.Convert(call, typeof(Delegate)),
                g,
                a
            )
            .Compile();
        Invokers[getterType] = invoker;
        return invoker;
    }

    // A table of an abstract type serves its subclasses without events of their own
    private static Type Concrete(Type type)
    {
        if (!type.IsAbstract)
            return type;
        if (ConcreteTypes.TryGetValue(type, out var concrete))
            return concrete;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                types = e.Types.Where(t => t != null).ToArray();
            }
            concrete = types.FirstOrDefault(t => !t.IsAbstract && type.IsAssignableFrom(t));
            if (concrete != null)
                break;
        }
        ConcreteTypes[type] = concrete ?? type;
        return ConcreteTypes[type];
    }

    // ns per lookup, best of 7 interleaved rounds
    private static (double, double) Bench(List<(Table Table, object Key)> keys)
    {
        var rounds = Math.Max(1, 200_000 / keys.Count);
        var best = (Default: double.MaxValue, Reference: double.MaxValue);
        for (var i = 0; i < 7; i++)
        {
            best.Default = Math.Min(best.Default, Time(keys, rounds, t => t.DefaultCopy));
            best.Reference = Math.Min(best.Reference, Time(keys, rounds, t => t.ReferenceCopy));
        }
        return best;
    }

    private static double Time(
        List<(Table Table, object Key)> keys,
        int rounds,
        Func<Table, ConcurrentDictionary<object, CallSite>> pick
    )
    {
        var dicts = keys.Select(k => pick(k.Table)).ToArray();
        var ks = keys.Select(k => k.Key).ToArray();
        var found = 0;
        var sw = Stopwatch.StartNew();
        for (var r = 0; r < rounds; r++)
        for (var i = 0; i < ks.Length; i++)
            if (dicts[i].TryGetValue(ks[i], out _))
                found++;
        sw.Stop();
        if (found != rounds * ks.Length)
            throw new Exception($"bench lookups missed: {rounds * ks.Length - found}");
        return sw.Elapsed.TotalMilliseconds * 1e6 / ((double)rounds * ks.Length);
    }

    private static string ComparerName(ConcurrentDictionary<object, CallSite> d)
    {
        var comparer = d.GetType().GetProperty("Comparer")?.GetValue(d);
        return comparer?.GetType().Name ?? "unknown";
    }

    // Reads Method from a clone, so the key's own MethodInfo stays uncached
    private static string Describe(object key)
    {
        if (key is not Delegate d)
            return key.GetType().Name;
        var m = ((Delegate)d.Clone()).Method;
        return $"{m.DeclaringType?.FullName}.{m.Name} ({d.GetType().GetGenericArguments().FirstOrDefault()?.Name})";
    }
}

// Vanilla equality that counts its calls
internal sealed class CountingComparer : IEqualityComparer<object>
{
    private long lookups;
    private long equals;
    private long equalsTicks;
    private ConcurrentDictionary<object, System.Runtime.CompilerServices.StrongBox<long>> perKey =
        new(ByReference.Instance);

    public new bool Equals(object a, object b)
    {
        Interlocked.Increment(ref equals);
        // In the game's own caches and call pattern, unlike the micro benchmark
        var start = Stopwatch.GetTimestamp();
        var result = a.Equals(b);
        Interlocked.Add(ref equalsTicks, Stopwatch.GetTimestamp() - start);
        return result;
    }

    public int GetHashCode(object value)
    {
        Interlocked.Increment(ref lookups);
        Interlocked.Increment(
            ref perKey
                .GetOrAdd(value, _ => new System.Runtime.CompilerServices.StrongBox<long>())
                .Value
        );
        return value.GetHashCode();
    }

    public void Reset() => Take();

    public (long, long, long, Dictionary<object, long>) Take()
    {
        var keys = Interlocked.Exchange(ref perKey, new(ByReference.Instance));
        return (
            Interlocked.Exchange(ref lookups, 0),
            Interlocked.Exchange(ref equals, 0),
            Interlocked.Exchange(ref equalsTicks, 0),
            keys.ToDictionary(kv => kv.Key, kv => kv.Value.Value, ByReference.Instance)
        );
    }
}

internal sealed class ByReference : IEqualityComparer<object>
{
    internal static readonly ByReference Instance = new();

    bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);

    public int GetHashCode(object value) =>
        System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
}

[HarmonyPatch(typeof(MySession), nameof(MySession.Update))]
internal static class SessionUpdateTiming
{
    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Postfix(long __state) =>
        Plugin.Busy.Add(Stopwatch.GetTimestamp() - __state);
}
