using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using VRage.Network;

namespace StateSyncProbe;

// SE-2602: counts what the replication server does per tick, and snapshots each client's queue.
public static class ReplicationStats
{
    public static long Filter,
        Schedule,
        SendState,
        Streaming,
        Create,
        Destroy,
        FilterTime,
        SendUpdateTime;
    private static FieldInfo clientStates;

    public static void Patch()
    {
        var h = new Harmony("state-sync-probe");
        var t = typeof(MyReplicationServer);
        void Time(string name, string post)
        {
            h.Patch(
                AccessTools.Method(t, name),
                prefix: new HarmonyMethod(
                    typeof(ReplicationStats).GetMethod(
                        nameof(Start),
                        BindingFlags.Static | BindingFlags.NonPublic
                    )
                )
                {
                    priority = Priority.First,
                },
                postfix: new HarmonyMethod(
                    typeof(ReplicationStats).GetMethod(
                        post,
                        BindingFlags.Static | BindingFlags.NonPublic
                    )
                )
                {
                    priority = Priority.Last,
                }
            );
        }
        void Count(string name, string counter)
        {
            var m = AccessTools.Method(t, name);
            var p = new HarmonyMethod(
                typeof(ReplicationStats).GetMethod(
                    "Inc" + counter,
                    BindingFlags.Static | BindingFlags.NonPublic
                )
            );
            h.Patch(m, prefix: p);
        }
        Count("FilterStateSync", "Filter");
        Time("FilterStateSync", nameof(FilterPost));
        Time("SendUpdate", nameof(SendUpdatePost));
        Count("ScheduleStateGroupSync", "Schedule");
        Count("SendStreamingEntry", "Streaming");
        Count("SendReplicationCreate", "Create");
        Count("RemoveForClient", "Destroy");
        h.Patch(
            AccessTools.Method(AccessTools.TypeByName("VRage.Network.MyClient"), "SendStateSync"),
            prefix: new HarmonyMethod(
                typeof(ReplicationStats).GetMethod(
                    nameof(IncSendState),
                    BindingFlags.Static | BindingFlags.NonPublic
                )
            )
        );
        clientStates = AccessTools.Field(t, "m_clientStates");
    }

    private static void Start(out long __state) =>
        __state = System.Diagnostics.Stopwatch.GetTimestamp();

    private static void FilterPost(long __state) =>
        FilterTime += System.Diagnostics.Stopwatch.GetTimestamp() - __state;

    private static void SendUpdatePost(long __state) =>
        SendUpdateTime += System.Diagnostics.Stopwatch.GetTimestamp() - __state;

    private static void IncFilter() => Filter++;

    private static void IncSchedule() => Schedule++;

    private static void IncSendState() => SendState++;

    private static void IncStreaming() => Streaming++;

    private static void IncCreate() => Create++;

    private static void IncDestroy() => Destroy++;

    // PROBE_CHECK=1: per client, the state groups of objects the client has (not pending)
    // that are still dirty for it but in no queue: "lost" now, "stuck" when also lost 10 s before.
    // Their changes would not reach the client until the group gets dirty again.
    private static readonly bool Check =
        System.Environment.GetEnvironmentVariable("PROBE_CHECK") == "1";
    private static readonly System.Collections.Generic.Dictionary<
        object,
        System.Collections.Generic.HashSet<MyStateDataEntry>
    > LastLost = new();
    public static long LostTotal,
        StuckTotal;

    private static string CheckClient(
        object c,
        VRage.Library.FastPriorityQueue<MyStateDataEntry> queue,
        System.Collections.Generic.Dictionary<IMyStateGroup, MyStateDataEntry> groups,
        VRage.Collections.MyConcurrentDictionary<
            IMyReplicable,
            VRage.Replication.MyReplicableClientData
        > reps
    )
    {
        var endpoint = (
            (MyClientStateBase)AccessTools.Field(c.GetType(), "State").GetValue(c)
        ).EndpointId;
        var lost = new System.Collections.Generic.HashSet<MyStateDataEntry>();
        int dirty = 0;
        foreach (var pair in groups)
        {
            var e = pair.Value;
            if (
                e.Owner == null
                || e.Group.IsStreaming
                || !reps.TryGetValue(e.Owner, out var data)
                || data.IsPending
            )
                continue;
            if (!e.Group.IsStillDirty(endpoint))
                continue;
            dirty++;
            if (!queue.Contains(e))
                lost.Add(e);
        }
        LastLost.TryGetValue(c, out var before);
        int stuck = 0;
        if (before != null)
            foreach (var e in lost)
                if (before.Contains(e))
                    stuck++;
        LastLost[c] = lost;
        LostTotal += lost.Count;
        StuckTotal += stuck;
        return $"dirty={dirty} lost={lost.Count} stuck={stuck}";
    }

    public static string Line(int ticks)
    {
        double per(long v) => ticks == 0 ? 0 : (double)v / ticks;
        var sb = new StringBuilder();
        double ms(long v) =>
            ticks == 0 ? 0 : v * 1000.0 / System.Diagnostics.Stopwatch.Frequency / ticks;
        sb.Append($" sendupdate_ms={ms(SendUpdateTime):F3} filter_ms={ms(FilterTime):F3}");
        FilterTime = SendUpdateTime = 0;
        sb.Append(
            $" rep_filter/t={per(Filter):F1} schedule/t={per(Schedule):F0} sendstate/t={per(SendState):F1} streaming/t={per(Streaming):F2} create/t={per(Create):F1} remove/t={per(Destroy):F2}"
        );
        Filter = Schedule = SendState = Streaming = Create = Destroy = 0;
        try
        {
            var server = MyMultiplayer.Static?.ReplicationLayer as MyReplicationServer;
            if (server != null && clientStates?.GetValue(server) is IDictionary states)
            {
                long frame = (long)
                    AccessTools
                        .Field(typeof(MyReplicationLayer), "SyncFrameCounter")
                        .GetValue(server);
                var ct = AccessTools.TypeByName("VRage.Network.MyClient");
                var fReps = AccessTools.Field(ct, "Replicables");
                var fQueue = AccessTools.Field(ct, "DirtyQueue");
                var fGroups = AccessTools.Field(ct, "StateGroups");
                var prio = AccessTools.Field(
                    typeof(VRage.Library.FastPriorityQueue<MyStateDataEntry>.Node),
                    "Priority"
                );
                foreach (DictionaryEntry e in states)
                {
                    var c = e.Value;
                    int pending = 0,
                        reps = 0;
                    foreach (var kv in (IEnumerable)fReps.GetValue(c))
                    {
                        reps++;
                        var data = (VRage.Replication.MyReplicableClientData)
                            kv.GetType().GetProperty("Value").GetValue(kv);
                        if (data.IsPending)
                            pending++;
                    }
                    var queue = fQueue.GetValue(c);
                    int n = (int)queue.GetType().GetProperty("Count").GetValue(queue),
                        due = 0,
                        i = 0;
                    foreach (var entry in (IEnumerable)queue)
                    {
                        if ((long)prio.GetValue(entry) < frame)
                            due++;
                        if (++i > n)
                            break;
                    }
                    int groups = ((ICollection)fGroups.GetValue(c)).Count;
                    sb.Append($" [q={n} due={due} groups={groups} reps={reps} pend={pending}");
                    if (Check)
                        sb.Append(
                            " "
                                + CheckClient(
                                    c,
                                    (VRage.Library.FastPriorityQueue<MyStateDataEntry>)queue,
                                    (System.Collections.Generic.Dictionary<
                                        IMyStateGroup,
                                        MyStateDataEntry
                                    >)
                                        fGroups.GetValue(c),
                                    (VRage.Collections.MyConcurrentDictionary<
                                        IMyReplicable,
                                        VRage.Replication.MyReplicableClientData
                                    >)
                                        fReps.GetValue(c)
                                )
                        );
                    sb.Append("]");
                }
            }
        }
        catch (Exception ex)
        {
            sb.Append(" stats_error=" + ex.GetType().Name + ":" + ex.Message);
        }
        return sb.ToString();
    }
}
