using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Gui;
using Sandbox.Game.Screens;
using Sandbox.Game.World;
using Sandbox.Graphics.GUI;
using VRage.FileSystem;
using VRage.Game.Models;
using VRage.Plugins;
using VRage.Scripting;

namespace JoinProbe;

// Driven by rig.py through files in <user data>/JoinProbe: takes the commands in "cmd" and appends
// one tab separated line per event to "events".
//
//   join <ip:port>     joins through the game's own JoinServer, from the menu or another server
//   load <folder>      loads an offline world
//   animations         runs the game's animation preload alone
//   leave              unloads the world and goes to the main menu
//   set <name> <value> sets a Performance client option in the running game
//   fingerprint <0|1>  hashes the script texts on their way into the compiler (costs time)
//   warm <0|1>         experiment: read the files of the last world's mods while in the menu
//   sbc <0|1>          experiment: read a mod's definition files ahead
//   exit
public class Plugin : IPlugin
{
    private static string folder;
    private static readonly object EventLock = new();
    private static readonly Dictionary<string, (double Ms, int Calls)> Steps = new();
    private static long joinStart;
    private static string joining;
    private static volatile bool loadBegan;
    private static TimeSpan pauseStart;
    private static int[] gcStart;
    private static TimeSpan cpuStart;
    private static bool offline;
    private static bool hashScripts;
    private static bool sbcAhead;
    private static readonly SortedDictionary<string, string> ScriptHashes = new();
    private int frame;
    private bool inWorld;

    public void Init(object gameInstance)
    {
        folder = Path.Combine(MyFileSystem.UserDataPath, "JoinProbe");
        Directory.CreateDirectory(folder);
        var harmony = new Harmony("JoinProbe");
        Time(harmony, typeof(MySession), "LoadMultiplayer");
        harmony.Patch(
            AccessTools.Method(
                typeof(MySession),
                "Load",
                [
                    typeof(string),
                    typeof(VRage.Game.MyObjectBuilder_Checkpoint),
                    typeof(ulong),
                    typeof(bool),
                    typeof(bool),
                ]
            ),
            new HarmonyMethod(typeof(Plugin), nameof(Before)) { priority = Priority.First },
            finalizer: new HarmonyMethod(typeof(Plugin), nameof(After))
        );
        Time(harmony, typeof(MySession), "PreloadAnimations");
        Time(harmony, typeof(MyScriptManager), "LoadData");
        Time(harmony, typeof(MyScriptManager), "Compile");
        Time(harmony, typeof(MyDefinitionManager), "LoadData");
        harmony.Patch(
            AccessTools.Method(typeof(MyDefinitionManager), "GetDefinitionBuilders"),
            new HarmonyMethod(typeof(Plugin), nameof(ReadDefinitionsAhead))
        );
        harmony.Patch(
            AccessTools.Method("VRage.Scripting.MyVRageScriptingInternal:CompileAsync"),
            new HarmonyMethod(typeof(Plugin), nameof(HashScripts)) { priority = Priority.First }
        );
        Event("init", Environment.ProcessorCount.ToString());
    }

    public void Dispose() { }

    private static void Time(Harmony harmony, Type type, string name) =>
        harmony.Patch(
            AccessTools.Method(type, name),
            new HarmonyMethod(typeof(Plugin), nameof(Before)) { priority = Priority.First },
            finalizer: new HarmonyMethod(typeof(Plugin), nameof(After)) { priority = Priority.Last }
        );

    private static void Before(MethodBase __originalMethod, out long __state)
    {
        __state = Stopwatch.GetTimestamp();
        if (__originalMethod.Name is "LoadMultiplayer" or "Load")
        {
            loadBegan = true;
            Event("load-begin", "");
        }
    }

    private static void After(MethodBase __originalMethod, long __state, Exception __exception)
    {
        var key = $"{__originalMethod.DeclaringType!.Name}.{__originalMethod.Name}";
        lock (Steps)
        {
            Steps.TryGetValue(key, out var step);
            Steps[key] = (
                step.Ms + Stopwatch.GetElapsedTime(__state).TotalMilliseconds,
                step.Calls + 1
            );
        }
        if (__exception != null)
            Event("step-failed", $"{key} {__exception.GetType().Name} {__exception.Message}");
    }

    private static void HashScripts(string assemblyName, ref IEnumerable<Script> scripts)
    {
        if (!hashScripts || assemblyName == null)
            return;
        var list = scripts.ToArray();
        scripts = list;
        var text = string.Join("\0", list.Select(s => s.Name + "\0" + s.Code));
        lock (ScriptHashes)
            ScriptHashes[Path.GetFileName(assemblyName)] = $"{list.Length}:{Hash(text)}";
    }

    private static void ReadDefinitionsAhead(VRage.Game.MyModContext context)
    {
        if (sbcAhead && !context.IsBaseGame && Directory.Exists(context.ModPathData))
            ReadFiles(
                Directory.GetFiles(context.ModPathData, "*.sbc", SearchOption.AllDirectories)
            );
    }

    private static long ReadFiles(string[] files)
    {
        long bytes = 0;
        System.Threading.Tasks.Parallel.ForEach(
            files,
            () => new byte[1 << 16],
            (file, _, buffer) =>
            {
                try
                {
                    using var stream = File.OpenRead(file);
                    int n;
                    while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                        Interlocked.Add(ref bytes, n);
                }
                catch (IOException) { }
                return buffer;
            },
            _ => { }
        );
        return bytes;
    }

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];

    private static void Event(string name, string detail)
    {
        lock (EventLock)
            File.AppendAllText(
                Path.Combine(folder, "events"),
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{(DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds:F3}\t{name}\t{detail.Replace('\n', ' ').Replace('\t', ' ')}\n"
                )
            );
    }

    public void Update()
    {
        frame++;
        if (frame == 60)
            Event("menu", "");
        // Leaving, or the game giving up on a lost connection
        if (inWorld && MySession.Static == null)
            Event("world-closed", "");
        inWorld = MySession.Static != null;
        if (frame % 5 == 0)
        {
            var path = Path.Combine(folder, "cmd");
            if (File.Exists(path))
            {
                var commands = File.ReadAllLines(path);
                File.Delete(path);
                foreach (var command in commands)
                    try
                    {
                        Run(command.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                    }
                    catch (Exception e)
                    {
                        Event("command-failed", command + " " + e);
                    }
            }
        }

        if (
            joining != null
            && loadBegan
            && MySession.Static is { Ready: true }
            && (offline || MyMultiplayer.Static is { IsServer: false })
            && MyScreenManager.GetFirstScreenOfType<MyGuiScreenLoading>() == null
        )
            Joined();
        else if (frame % 30 == 0)
        {
            var box = MyScreenManager.GetFirstScreenOfType<MyGuiScreenMessageBox>();
            var text = box?.MessageText?.ToString() ?? "";
            // Progress dialogs of the join are message boxes too
            if (box != null && !text.Contains("please wait"))
            {
                Event("message-box", text);
                box.CloseScreenNow();
                joining = null;
            }
        }
    }

    private static void Joined()
    {
        var total = Stopwatch.GetElapsedTime(joinStart).TotalMilliseconds;
        var line = new StringBuilder();
        void Add(string key, double value) =>
            line.Append(string.Create(CultureInfo.InvariantCulture, $"{key}={value:F1} "));
        Add("total", total);
        lock (Steps)
        {
            foreach (var step in Steps)
            {
                Add(step.Key, step.Value.Ms);
                Add(step.Key + "#", step.Value.Calls);
            }
        }
        Add("gcPause", (GC.GetTotalPauseDuration() - pauseStart).TotalMilliseconds);
        for (var i = 0; i < 3; i++)
            Add("gc" + i, GC.CollectionCount(i) - gcStart[i]);
        Add("cpu", (Process.GetCurrentProcess().TotalProcessorTime - cpuStart).TotalMilliseconds);
        Add("rssMB", Process.GetCurrentProcess().WorkingSet64 / 1048576.0);
        Add("heapMB", GC.GetTotalMemory(false) / 1048576.0);
        Event("joined", line.ToString());
        joining = null;
        Event("fingerprint", Fingerprint());
    }

    // What the join loaded, to compare the plugin on and off
    private static string Fingerprint()
    {
        var definitions = MyDefinitionManager
            .Static.GetAllDefinitions()
            .Select(d => $"{d.Id} {d.Context?.ModId} {d.Enabled} {d.DisplayNameText}")
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();
        var scripts = MyScriptManager
            .Static.Scripts.Select(s =>
                $"{Path.GetFileName(s.Key.ToString())} {s.Value.GetTypes().Length}"
            )
            .ToList();
        var models = (IDictionary)AccessTools.Field(typeof(MyModels), "m_models").GetValue(null);
        var animations = new List<string>();
        foreach (var model in models.Values.Cast<MyModel>().ToList())
        {
            if (model.Animations == null || !model.AssetName.Contains("Animations"))
                continue;
            var sum = 0.0;
            var keys = 0;
            foreach (var bone in model.Animations.Clips.SelectMany(c => c.Bones))
            foreach (var k in bone.Keyframes)
            {
                keys++;
                sum += k.Time + k.Rotation.X + k.Rotation.W + k.Translation.Y + k.InvTimeDiff;
            }
            animations.Add(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{model.AssetName} {model.Bones?.Length} {keys} {sum:R}"
                )
            );
        }
        animations.Sort(StringComparer.Ordinal);
        string texts;
        lock (ScriptHashes)
        {
            texts = string.Join("\n", ScriptHashes.Select(p => p.Key + p.Value));
            ScriptHashes.Clear();
        }
        // The script list keeps its order: it is the order of registration
        return $"definitions={definitions.Count}:{Hash(string.Join("\n", definitions))} "
            + $"scripts={scripts.Count}:{Hash(string.Join("\n", scripts))} "
            + $"animations={animations.Count}:{Hash(string.Join("\n", animations))} "
            + $"texts={(texts.Length == 0 ? "-" : Hash(texts))} "
            + $"errors={VRage.Game.MyDefinitionErrors.GetErrors().Count}";
    }

    private static void Run(string[] words)
    {
        Event("command", string.Join(" ", words));
        switch (words[0])
        {
            case "join":
            case "load":
                offline = words[0] == "load";
                joining = words[1];
                loadBegan = false;
                lock (Steps)
                    Steps.Clear();
                pauseStart = GC.GetTotalPauseDuration();
                gcStart = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
                cpuStart = Process.GetCurrentProcess().TotalProcessorTime;
                joinStart = Stopwatch.GetTimestamp();
                if (offline)
                    MySessionLoader.LoadSingleplayerSession(words[1]);
                else
                    MyJoinGameHelper.JoinServer(words[1]);
                break;
            case "animations":
                // Only joining a server preloads them, so an offline client has to call it
                var start = Stopwatch.GetTimestamp();
                AccessTools
                    .Method(typeof(MySession), "PreloadAnimations")
                    .Invoke(null, [@"Models\Characters\Animations"]);
                Event(
                    "animations",
                    Stopwatch
                        .GetElapsedTime(start)
                        .TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture)
                );
                break;
            case "leave":
                joining = null;
                MySessionLoader.UnloadAndExitToMenu();
                Event("left", "");
                break;
            case "set":
                var config = AppDomain
                    .CurrentDomain.GetAssemblies()
                    .Select(a => a.GetType("ClientPlugin.Config"))
                    .First(t => t?.GetProperty(words[1]) != null);
                var current = config.GetField("Current")!.GetValue(null);
                var property = config.GetProperty(words[1])!;
                property.SetValue(
                    current,
                    Convert.ChangeType(
                        words[2],
                        property.PropertyType,
                        CultureInfo.InvariantCulture
                    )
                );
                break;
            case "fingerprint":
                hashScripts = words[1] == "1";
                break;
            case "sbc":
                sbcAhead = words[1] == "1";
                break;
            case "warm":
                // The folders come from the rig's list, like the plugin's list of the last world
                var files = File.ReadAllLines(Path.Combine(folder, "warm"))
                    .SelectMany(f => Directory.GetFiles(f, "*", SearchOption.AllDirectories))
                    .Where(f => f.EndsWith(".cs") || f.EndsWith(".sbc"))
                    .ToArray();
                new Thread(() =>
                {
                    var warmStart = Stopwatch.GetTimestamp();
                    var bytes = ReadFiles(files);
                    Event(
                        "warmed",
                        $"files={files.Length} MB={bytes >> 20} ms={Stopwatch.GetElapsedTime(warmStart).TotalMilliseconds:F0}"
                    );
                })
                {
                    IsBackground = true,
                    Priority = ThreadPriority.Lowest,
                }.Start();
                break;
            case "exit":
                Sandbox.MySandboxGame.ExitThreadSafe();
                break;
            default:
                throw new ArgumentException(words[0]);
        }
    }
}
