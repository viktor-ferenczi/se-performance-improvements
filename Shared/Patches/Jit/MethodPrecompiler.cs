using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml;
using Sandbox;
using Sandbox.Definitions;
using Sandbox.Game.World;
using Shared.Config;
using Shared.Logging;
using Shared.Plugin;
using Shared.Tools;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;

namespace Shared.Patches.Jit;

// Compiles game methods on a worker thread once a world is ready, before the game thread
// first calls them (SE-2585). Without it, the first prefab spawn, the first autosave and the
// first fight each compile hundreds of methods on the game thread, in a single tick: 45-83 ms
// of JIT in one update on large worlds (SE-2584, note SE-2615).
//
// Two sources of methods:
//
// - Serializer warmup, both runtimes: an XML and a protobuf round trip of an empty object
//   builder of every block type defined in the world. That compiles the pregenerated XML
//   reader and writer methods of those types and makes protobuf-net emit and compile its
//   serializers for them, which nothing else can reach ahead of time: they are dynamic methods.
//
// - The method list, .NET only: while the world runs, the runtime's own JIT events tell which
//   methods are compiled for the first time. They are kept in a file in the compilation cache
//   folder, and the next session compiles them right after the world is ready. The file is
//   keyed by the game build, this plugin's version, the runtime and client or server, and each
//   entry by the MVID of its assembly, so a game or plugin update starts a new list.
//
// On .NET the methods compiled ahead get the same tier 0 code their first call would get, and
// tier up as usual later. On .NET Framework the warmup compiles them fully optimized, as the
// first call would.
public static class MethodPrecompiler
{
    private static IPluginConfig Config => Common.Config;
    private static IPluginLogger Log => Common.Logger;

    // Recorded methods are saved this often, because the dedicated server and the Linux client
    // usually exit without unloading the session
    private const int FlushIntervalMs = 60_000;

    private static readonly object FileLock = new object();

    private static bool sessionActive;
    private static bool recording;
    private static bool subscribed;
    private static CancellationTokenSource cancel;
    private static ManualResetEventSlim worldReady;
    private static string listPath;
    private static long nextFlush;

#if NETCOREAPP
    private static readonly object RecorderLock = new object();
    private static JitRecorder recorder;
#endif

    private static bool Enabled => Config.Enabled && Config.PrecompileMethods;

    // Called on every update from the main thread
    public static void Update()
    {
        if (!subscribed)
        {
            // Raised on the game thread by every kind of session load, once the definitions
            // and the mods' scripts are loaded, before the entities are
            // (by reflection: the publicized game assembly makes the plain event name
            // ambiguous with its backing field)
            subscribed = true;
            Action loading = () =>
            {
                if (Enabled)
                    StartSession();
            };
            Action unloading = EndSession;
            typeof(MySession).GetEvent("OnLoading").AddEventHandler(null, loading);
            typeof(MySession).GetEvent("OnUnloading").AddEventHandler(null, unloading);
        }

        if (!Enabled)
        {
            if (sessionActive)
                EndSession();
            return;
        }

        // The first update after loading. Recording from here on catches the methods the
        // first frames compile, before the world counts as ready ten frames later.
        if (sessionActive && !recording && MySandboxGame.IsGameReady)
        {
            recording = true;
            StartRecorder();
        }

        if (MySession.Static?.Ready != true)
            return;

        // Turned on in the middle of a session
        if (!sessionActive)
        {
            StartSession();
            return;
        }

        worldReady.Set();

        var now = Stopwatch.GetTimestamp();
        if (now < nextFlush)
            return;

        nextFlush = now + FlushIntervalMs * Stopwatch.Frequency / 1000;
        var recorded = DrainRecorder();
        if (recorded.Count != 0)
            ThreadPool.QueueUserWorkItem(_ => Save(recorded));
    }

    private static void StartSession()
    {
        if (sessionActive)
            EndSession();

        sessionActive = true;
        recording = false;
        nextFlush = Stopwatch.GetTimestamp() + FlushIntervalMs * Stopwatch.Frequency / 1000;

        // The definitions are read here on the game thread, a mod may still change them later
        var types = WarmupTypes();

        cancel = new CancellationTokenSource();
        worldReady = new ManualResetEventSlim();
        var token = cancel.Token;
        var ready = worldReady;
        var thread = new Thread(() => Run(types, ready, token))
        {
            Name = "Performance precompile",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
        };
        thread.Start();
    }

    private static void EndSession()
    {
        if (!sessionActive)
            return;

        sessionActive = false;
        cancel.Cancel();

        var recorded = DrainRecorder();
#if NETCOREAPP
        lock (RecorderLock)
        {
            recorder?.Dispose();
            recorder = null;
        }
#endif
        if (recorded.Count != 0)
            Save(recorded);
    }

    // Starts while the world loads: the listed methods of the assemblies loaded by then, and
    // the serializers. Once the world is ready, the methods of the assemblies loaded since,
    // like those of mods compiled late.
    private static void Run(List<Type> types, ManualResetEventSlim ready, CancellationToken token)
    {
        try
        {
            var stopwatch = Stopwatch.StartNew();

            listPath = ListPath();
            MethodList list;
            lock (FileLock)
                list = MethodList.Read(listPath);

            var first = MethodList.Prepare(list.Methods, MethodList.LoadedModules(), token);
            var listMs = stopwatch.ElapsedMilliseconds;

            var warmed = WarmUpSerializers(types, token);
            var warmupMs = stopwatch.ElapsedMilliseconds - listMs;

            ready.Wait(token);
            var second = MethodList.Prepare(first.NotLoaded, MethodList.LoadedModules(), token);

            Log.Info(
                $"Precompiled {first.Prepared} listed methods in {listMs} ms while loading and {second.Prepared} more once the world was ready ({second.NotLoaded.Count} not loaded, {first.Failed + second.Failed} failed), warmed up the serializers of {warmed} of {types.Count} types in {warmupMs} ms"
            );
        }
        catch (OperationCanceledException)
        {
            // The session ended first
        }
        catch (Exception e)
        {
            Log.Error(e, "Precompiling methods failed");
        }
    }

    private static string ListPath()
    {
        var kind = Sandbox.Engine.Platform.Game.IsDedicated ? "server" : "client";
        var key =
            $"{kind}|{Common.GameVersion}|{Common.PluginVersion}|{RuntimeInformation.FrameworkDescription}";
        string hash;
        using (var sha1 = SHA1.Create())
            hash = BitConverter
                .ToString(sha1.ComputeHash(Encoding.UTF8.GetBytes(key)), 0, 8)
                .Replace("-", "")
                .ToLowerInvariant();

        var folder = PerformanceStorage.OpenCache(Common.CompilationCacheDir, "PrecompiledMethods");
        RemoveUnused(folder);
        return Path.Combine(folder, $"{kind}-{hash}.methods");
    }

    // Lists of earlier game or plugin versions, which nothing has written for a month
    private static void RemoveUnused(string folder)
    {
        var cutoff = DateTime.UtcNow.AddDays(-30);
        foreach (var path in Directory.EnumerateFiles(folder, "*.methods*"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(path) < cutoff)
                    File.Delete(path);
            }
            catch (IOException)
            {
                // Another server sharing the folder may hold it, retry on a later start
            }
        }
    }

    private static MethodList DrainRecorder()
    {
        var recorded = new MethodList();
#if NETCOREAPP
        lock (RecorderLock)
            recorder?.DrainInto(recorded);
#endif
        return recorded;
    }

    private static void StartRecorder()
    {
#if NETCOREAPP
        lock (RecorderLock)
            recorder ??= new JitRecorder();
#endif
    }

    // Merges the recorded methods into the file. Another server sharing the cache folder may
    // have written it since this one read it, so the file is read again first.
    private static void Save(MethodList recorded)
    {
        try
        {
            var path = listPath;
            if (path == null)
                return;

            lock (FileLock)
            {
                var list = MethodList.Read(path);
                var before = list.Count;
                list.AddRange(recorded);
                var loaded = MethodList
                    .LoadedModules()
                    .Values.GroupBy(module => module.Assembly.GetName().Name)
                    .ToDictionary(group => group.Key, group => group.First().ModuleVersionId);
                var stale = list.RemoveStale(loaded);
                if (list.Count == before && stale == 0)
                    return;

                list.Write(path);
                Log.Debug(
                    $"Method list: {list.Count} methods, {list.Count - before + stale} new, {stale} stale removed"
                );
            }
        }
        catch (Exception e)
        {
            Log.Warning(e, "Saving the precompiled method list failed");
        }
    }

    // The object builder types to warm up: every block type defined in the world, the grid and
    // character which hold them, and the root objects of a save
    private static List<Type> WarmupTypes()
    {
        var types = new HashSet<Type>
        {
            typeof(MyObjectBuilder_CubeGrid),
            typeof(MyObjectBuilder_Character),
            // What a save writes
            typeof(MyObjectBuilder_Sector),
            typeof(MyObjectBuilder_Checkpoint),
            typeof(MyObjectBuilder_SessionSettings),
        };

        try
        {
            foreach (var definition in MyDefinitionManager.Static.GetAllDefinitions())
            {
                if (definition is MyCubeBlockDefinition)
                    types.Add(definition.Id.TypeId);
            }
        }
        catch (Exception e)
        {
            Log.Warning(e, "Listing the block types to warm up failed");
        }

        return types.ToList();
    }

    // An XML and a protobuf round trip of an empty object builder of each type. The calls go to
    // the serializers directly, because the game's wrappers log every failure, and an empty
    // object builder of some types fails to serialize.
    private static int WarmUpSerializers(List<Type> types, CancellationToken token)
    {
        var warmed = 0;
        var settings = new XmlReaderSettings { CheckCharacters = false };
        var protobuf = MyObjectBuilderSerializerKeen.Serializer;
        foreach (var type in types)
        {
            if (token.IsCancellationRequested)
                break;

            try
            {
                var builder = MyObjectBuilderSerializerKeen.CreateNewObject(type);
                if (builder == null)
                    continue;

                using (var stream = new MemoryStream())
                {
                    var xml = MyXmlSerializerManager.GetSerializer(type);
                    xml.Serialize(stream, builder);
                    stream.Position = 0;
                    xml.Deserialize(new MyXmlTextReader(stream, settings));
                }

                if (protobuf != null)
                {
                    using (var stream = new MemoryStream())
                    {
                        protobuf.Serialize(stream, builder);
                        stream.Position = 0;
                        protobuf.Deserialize(stream, null, type);
                    }
                }

                warmed++;
            }
            catch (Exception)
            {
                // Whatever did not compile here compiles on first use as before
            }
        }

        return warmed;
    }
}
