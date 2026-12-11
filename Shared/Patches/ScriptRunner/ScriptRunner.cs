using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Localization;
using Sandbox.ModAPI.Ingame;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage;
using VRage.Library.Compiler;
using VRage.Scripting;

namespace Shared.Patches
{
    // Runs programmable block scripts on any thread and applies the per-run time limits
    // (FixScriptCounter, ScriptRunLimitMs, ScriptSoftLimitMs). Needs the per-thread counter of
    // IlInjectorPrepatch, which the Preloader applies before the game loads; without it
    // everything here stays off.
    //
    // The hard limit, ScriptRunLimitMs, replaces the game's 3 s and stops a script in the middle
    // of a run. It is set before every run, as the counter's limit is per thread and the first
    // runs of a loaded script can have a higher one (ScriptGrace); every stop is logged. The soft limit, ScriptSoftLimitMs, is checked after a run: a script whose own
    // code (without the game's work before it, like the ownership walk) ran longer than that
    // SoftLimitRuns times in a row is stopped the same way. One slow run, say from a garbage
    // collection or a busy machine, does not stop a script; a script that is slow every time does.
    //
    // Execute runs a script the way MyProgrammableBlock.Run does on the server, minus the
    // DetailedInfo update, which raises network events and so belongs on the main thread
    // (MyProgrammableBlock.SetDetailedInfo). On a worker thread the caller must make sure
    // nothing else touches the block's grid group meanwhile: before the script starts, the game
    // writes the PB access flags of every block in the group.
    [HarmonyPatch]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class ScriptRunner
    {
        private static IPluginConfig Config => Common.Config;

        // The game's own limit and the text that goes with it
        public const int VanillaRunLimitMs = 3000;

        // The smallest limit accepted, as the settings allow 0.1 ms steps
        public const float MinLimitMs = 0.1f;

        // Runs in a row over the soft limit that stop a script
        public const int SoftLimitRuns = 3;

        // True if IlInjectorPrepatch made the counter per thread in this process
        public static readonly bool CounterPerThread =
            typeof(IlInjector)
                .GetField("m_numInstructions", BindingFlags.NonPublic | BindingFlags.Static)
                ?.IsDefined(typeof(ThreadStaticAttribute), false) == true;

        // Sets the time limit of the calling thread's runs, see IlInjectorPrepatch
        private static readonly Action<long> SetMaxAllowedTicks = CounterPerThread
            ? MakeSetter()
            : null;

        private static readonly MyLocalizationPackage Texts =
            typeof(MyTexts)
                .GetField("m_package", BindingFlags.NonPublic | BindingFlags.Static)
                ?.GetValue(null) as MyLocalizationPackage;

        // Set while this thread runs a script for Execute on a worker thread
        [ThreadStatic]
        private static bool offMain;

        private static float appliedLimitMs = VanillaRunLimitMs;
        private static string vanillaText;

        // Time of the last script run on this thread, -1 while ExecuteCode has not run one
        [ThreadStatic]
        private static long scriptTicks;

        // Whether the last outermost run on this thread had grace (ScriptGrace)
        [ThreadStatic]
        private static bool graceRun;

        // The limit of an outermost run, from its start
        private struct RunLimit
        {
            public long Start;
            public long Ticks;
            public bool Grace;
            public object Instance;
        }

        // Per PB: its runs in a row over the soft limit, and the script instance that has finished
        // a run
        private sealed class RunState
        {
            public int SlowRuns;
            public object Ran;
        }

        private static readonly ConditionalWeakTable<MyProgrammableBlock, RunState> RunStateOf =
            new ConditionalWeakTable<MyProgrammableBlock, RunState>();

        private static readonly Action<
            MyProgrammableBlock,
            MyProgrammableBlock.ScriptTerminationReason
        > Terminate = AccessTools.MethodDelegate<
            Action<MyProgrammableBlock, MyProgrammableBlock.ScriptTerminationReason>
        >(AccessTools.Method(typeof(MyProgrammableBlock), "OnProgramTermination"));

        // Patches the run path of every script, so it is applied only while it is used
        private static readonly OptionalPatch SoftLimit = new OptionalPatch(
            typeof(SoftLimitPatch),
            () => Enabled
        );

        // The run limit as of the last update, in milliseconds, for log lines
        public static float RunLimitMs => appliedLimitMs;

        public static bool Enabled => CounterPerThread && Config.Enabled && Config.FixScriptCounter;

        public static void Configure()
        {
            if (CounterPerThread)
                Common.Plugin.Log.Info(
                    $"PB instruction counter per thread: {IlInjectorPrepatch.Result}"
                );
            else if (Config.FixScriptCounter && !CounterPerThread)
            {
                Common.Plugin.Log.Warning(
                    $"FixScriptCounter is on, but the instruction counter is not per thread ({IlInjectorPrepatch.Result}). It takes effect after a restart."
                );
            }
        }

        // Called on every update: takes a changed ScriptRunLimitMs into the stop text and RunLimitMs
        // (each run reads the limit itself), and sets the text again after a language reload
        // replaced it
        public static void Update()
        {
            SoftLimit.Update();

            if (!CounterPerThread || Common.Plugin.Tick % 60 != 0)
                return;

            var limitMs = LimitMs;
            appliedLimitMs = limitMs;

            // The game formats the vanilla text with its 3 s constant, so a lower limit needs a text
            // of its own. A language reload brings the vanilla text back, which is kept for restoring.
            var current = MyTexts.GetString(MySpaceTexts.ProgrammableBlock_Exception_OutOfTime);
            if (limitMs < VanillaRunLimitMs)
            {
                var text =
                    $"Script execution terminated, script ran longer than this server's {Ms(limitMs)} ms limit per run. Spread the work over several runs.";
                if (current != text)
                {
                    vanillaText = current;
                    SetText(text);
                }
            }
            else if (vanillaText != null)
            {
                SetText(vanillaText);
                vanillaText = null;
            }
        }

        // True until the PB's script instance has finished a run, so also in the run that creates
        // the instance. The first run does one-off work: the JIT compiles every method it calls for
        // the first time, and many scripts set themselves up in it. A new instance comes with every
        // world load, cluster handover or wake, paste and recompile, so it is not a measure of what
        // the script costs. Valid while the limits are in effect (Enabled).
        public static bool FirstRun(MyProgrammableBlock pb) =>
            !RunStateOf.TryGetValue(pb, out var state)
            || state.Ran == null
            || state.Ran != pb.m_instance;

        // A limit for the player's eyes: 100, 2.5
        public static string Ms(float ms) => ms.ToString("0.#", CultureInfo.InvariantCulture);

        // The run limit as configured now, in milliseconds
        private static float LimitMs =>
            Enabled
                ? Math.Max(MinLimitMs, Math.Min(VanillaRunLimitMs, Config.ScriptRunLimitMs))
                : VanillaRunLimitMs;

        private static long Ticks(float ms) => (long)(ms * Stopwatch.Frequency / 1000.0);

        private static Action<long> MakeSetter()
        {
            var field = typeof(IlInjector).GetField(
                "m_maxAllowedTicks",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            var value = Expression.Parameter(typeof(long));
            return Expression
                .Lambda<Action<long>>(
                    Expression.Assign(Expression.Field(null, field), value),
                    value
                )
                .Compile();
        }

        private static void SetText(string text) =>
            Texts?.AddMessage(
                MySpaceTexts.ProgrammableBlock_Exception_OutOfTime.String,
                text,
                overwrite: true
            );

        // Runs the program on the calling thread with the vanilla checks and limits. Returns what
        // MyProgrammableBlock.ExecuteCode returns; pass the response to SetDetailedInfo on the main
        // thread afterwards, as MyProgrammableBlock.Run does.
        public static MyProgrammableBlock.ScriptTerminationReason Execute(
            MyProgrammableBlock pb,
            string argument,
            UpdateType updateSource,
            out string response
        )
        {
            if (Thread.CurrentThread == MySandboxGame.Static.UpdateThread)
                return pb.ExecuteCode(argument, updateSource, out response);

            if (!Enabled)
                throw new InvalidOperationException(
                    "Running a programmable block on a worker thread needs FixScriptCounter"
                );

            offMain = true;
            try
            {
                return pb.ExecuteCode(argument, updateSource, out response);
            }
            finally
            {
                offMain = false;
            }
        }

        private static bool Prepare() => CounterPerThread;

        // Sets the time limit of an outermost run on the thread that runs it, the higher one of a
        // grace run (ScriptGrace) included. A run nested in another (TryRun) shares the outer
        // run's clock and keeps its limit.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(MyProgrammableBlock), "RunSandboxedProgramActionCore")]
        private static void RunCoreLimitPrefix(MyProgrammableBlock __instance, out RunLimit __state)
        {
            __state = default;
            if (IlInjector.IsWithinRunBlock())
                return;

            var grace = ScriptGrace.InGrace(__instance);
            __state.Ticks = Ticks(grace ? ScriptGrace.LimitMs : LimitMs);
            __state.Grace = grace;
            __state.Instance = __instance.m_instance;
            SetMaxAllowedTicks(__state.Ticks);
            graceRun = grace;
            __state.Start = Stopwatch.GetTimestamp();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyProgrammableBlock), "RunSandboxedProgramActionCore")]
        private static void RunCoreLimitPostfix(
            MyProgrammableBlock __instance,
            MyProgrammableBlock.ScriptTerminationReason __result,
            RunLimit __state
        )
        {
            if (__state.Start == 0)
                return;

            var ticks = Stopwatch.GetTimestamp() - __state.Start;
            if (__state.Grace)
            {
                var limitMs = LimitMs;
                var over = ticks > Ticks(limitMs);
                ScriptGrace.Ran(__instance, __state.Instance, over);
                if (over && __result == MyProgrammableBlock.ScriptTerminationReason.None)
                    Common.Logger.Info(
                        $"PB grace run of \"{__instance.CustomName}\" ({__instance.EntityId}) on \"{__instance.CubeGrid?.DisplayName}\": "
                            + $"{1000.0 * ticks / Stopwatch.Frequency:0.0} ms, over the {Ms(limitMs)} ms limit per run (tick {Common.Plugin.Tick})"
                    );
            }

            // The time limit ends a run with InstructionOverflow once it is over the limit
            if (
                __result != MyProgrammableBlock.ScriptTerminationReason.InstructionOverflow
                || ticks < __state.Ticks
                || !Sandbox.Engine.Utils.MyFakes.ENABLE_PROGRAMMABLE_BLOCK_TIME_LIMIT
            )
                return;

            var owner = __instance.OwnerId != 0 ? __instance.OwnerId : __instance.BuiltBy;
            Common.Logger.Info(
                $"PB run limit stopped PB \"{__instance.CustomName}\" ({__instance.EntityId}) on \"{__instance.CubeGrid?.DisplayName}\" "
                    + $"of player {owner}: "
                    + $"the run took {1000.0 * ticks / Stopwatch.Frequency:0.0} ms, over the {1000.0 * __state.Ticks / Stopwatch.Frequency:0.#} ms limit per run"
                    + (__state.Grace ? " of a loaded script's first runs" : "")
                    + $" (tick {Common.Plugin.Tick})"
            );
        }

        // RunSandboxedProgramAction reports a run on a worker thread as a mod rule violation.
        // That report indexes the mod table with the thread's root mod id and throws when no mod
        // script was ever compiled, so runs started by Execute skip it.
        [HarmonyPrefix]
        [HarmonyPatch(
            typeof(MyVRageScriptingInternal),
            nameof(MyVRageScriptingInternal.ReportIncorrectBehaviour)
        )]
        [EnsureCode("8185b09b")]
        private static bool ReportIncorrectBehaviourPrefix(ref bool __result)
        {
            if (!offMain)
                return true;

            __result = false;
            return false;
        }

        // Applied only while the limits are in effect, see OptionalPatch
        [HarmonyPatch]
        private static class SoftLimitPatch
        {
            private static bool Prepare() => SoftLimit.Prepare();

            [HarmonyPrefix]
            [HarmonyPatch(typeof(MyProgrammableBlock), "ExecuteCode")]
            private static void ExecuteCodePrefix()
            {
                scriptTicks = -1;
            }

            // Times the script itself; also runs for the constructor, but the run of Main comes
            // after it and overwrites the time
            [HarmonyPrefix]
            [HarmonyPatch(typeof(MyProgrammableBlock), "RunSandboxedProgramActionCore")]
            private static void RunCorePrefix(out long __state)
            {
                __state = Stopwatch.GetTimestamp();
            }

            [HarmonyFinalizer]
            [HarmonyPatch(typeof(MyProgrammableBlock), "RunSandboxedProgramActionCore")]
            private static void RunCoreFinalizer(long __state)
            {
                scriptTicks = Stopwatch.GetTimestamp() - __state;
            }

            // A run nested in another (TryRun) is judged here before the outer run ends, so the
            // outer run's time, which includes it, is the one left for the outer postfix
            [HarmonyPostfix]
            [HarmonyPatch(typeof(MyProgrammableBlock), "ExecuteCode")]
            private static void ExecuteCodePostfix(
                MyProgrammableBlock __instance,
                ref MyProgrammableBlock.ScriptTerminationReason __result,
                ref string response
            )
            {
                // Only a completed run counts; a failed one has already ended the script
                if (__result != MyProgrammableBlock.ScriptTerminationReason.None || scriptTicks < 0)
                    return;

                var limitMs = Math.Max(MinLimitMs, Config.ScriptSoftLimitMs);
                var state = RunStateOf.GetOrCreateValue(__instance);
                if (graceRun)
                {
                    state.SlowRuns = 0;
                    return;
                }
                if (scriptTicks * 1000.0 <= limitMs * (double)Stopwatch.Frequency)
                {
                    state.SlowRuns = 0;
                    return;
                }

                if (++state.SlowRuns < SoftLimitRuns)
                    return;

                state.SlowRuns = 0;
                Terminate(
                    __instance,
                    MyProgrammableBlock.ScriptTerminationReason.InstructionOverflow
                );
                var text =
                    $"Script execution terminated, script ran longer than this server's {Ms(limitMs)} ms limit in {SoftLimitRuns} runs in a row. Spread the work over several runs.";
                response = string.IsNullOrEmpty(response) ? text : response + "\n" + text;
                __result = MyProgrammableBlock.ScriptTerminationReason.InstructionOverflow;
            }

            // After every other patch of the run has asked FirstRun
            [HarmonyFinalizer]
            [HarmonyPatch(typeof(MyProgrammableBlock), "ExecuteCode")]
            private static void ExecuteCodeFinalizer(MyProgrammableBlock __instance)
            {
                if (__instance.m_instance != null)
                    RunStateOf.GetOrCreateValue(__instance).Ran = __instance.m_instance;
            }
        }
    }
}
