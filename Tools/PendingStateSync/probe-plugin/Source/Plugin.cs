using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Sandbox.Game.World;
using VRage.Plugins;

namespace StateSyncProbe;

// Test plugin for SE-2602 (Tools/PendingStateSync): IPlugin.Update runs once per game tick, so the
// time between two calls is the tick time. Every 10 s of wall time it appends a line to PROBE_LOG:
// "<utc> ticks=N ups=U sim=S mean_ms=M p50_ms= p99_ms= max_ms= gc0= gc1= gc2=", followed by the
// replication server counters of ReplicationStats with PROBE_REPLICATION=1.
public class Plugin : IPlugin
{
    private static readonly string LogPath = Environment.GetEnvironmentVariable("PROBE_LOG");
    private readonly Stopwatch window = new();
    private readonly List<double> ticks = new(1024);
    private long last;
    private long checkTicks;
    private int gc0,
        gc1,
        gc2;

    public void Init(object gameInstance)
    {
        if (LogPath != null && Environment.GetEnvironmentVariable("PROBE_REPLICATION") == "1")
            ReplicationStats.Patch();
    }

    public void Update()
    {
        if (LogPath == null || MySession.Static?.Ready != true)
            return;
        var now = Stopwatch.GetTimestamp();
        if (last != 0)
            ticks.Add((now - last) * 1000.0 / Stopwatch.Frequency);
        last = now;
        if (
            ReplicationStats.CheckEvery > 0
            && ++checkTicks % ReplicationStats.CheckEvery == 0
            && Environment.GetEnvironmentVariable("PROBE_REPLICATION") == "1"
        )
            ReplicationStats.CheckTick();
        if (!window.IsRunning)
        {
            window.Start();
            gc0 = GC.CollectionCount(0);
            gc1 = GC.CollectionCount(1);
            gc2 = GC.CollectionCount(2);
            return;
        }
        if (window.Elapsed.TotalSeconds < 10)
            return;
        var secs = window.Elapsed.TotalSeconds;
        ticks.Sort();
        double sum = 0;
        foreach (var t in ticks)
            sum += t;
        int n = ticks.Count;
        double P(double q) => n == 0 ? 0 : ticks[Math.Min(n - 1, (int)(q * n))];
        var ups = n / secs;
        File.AppendAllText(
            LogPath,
            $"{DateTime.UtcNow:O} ticks={n} ups={ups:F2} sim={ups / 60:F3} mean_ms={(n == 0 ? 0 : sum / n):F2} "
                + $"p50_ms={P(0.5):F2} p99_ms={P(0.99):F2} max_ms={(n == 0 ? 0 : ticks[n - 1]):F2} "
                + $"gc0={GC.CollectionCount(0) - gc0} gc1={GC.CollectionCount(1) - gc1} gc2={GC.CollectionCount(2) - gc2}"
                + (
                    Environment.GetEnvironmentVariable("PROBE_REPLICATION") == "1"
                        ? ReplicationStats.Line(n)
                        : ""
                )
                + "\n"
        );
        ticks.Clear();
        window.Restart();
        gc0 = GC.CollectionCount(0);
        gc1 = GC.CollectionCount(1);
        gc2 = GC.CollectionCount(2);
    }

    public void Dispose() { }
}
