using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sandbox;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Localization;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using Sandbox.ModAPI.Ingame;
using Shared.Plugin;
using VRage;
using VRage.FileSystem;
using VRage.Game;
using VRage.ModAPI;
using VRage.Scripting;
using VRage.Utils;

namespace Shared.Patches;

[HarmonyPatch(typeof(MyProgrammableBlock))]
internal static class ProgrammableBlockCompilation
{
    private sealed class Request(string program, bool instantiate)
    {
        public readonly string Program = program;
        public bool Instantiate = instantiate;
    }

    private static readonly ConditionalWeakTable<MyProgrammableBlock, Request> Pending = new();

    // Blocks whose compile finished after their first update and whose script starts in the next one,
    // by the request that finished. In the game the script would be running by then.
    private static readonly ConditionalWeakTable<MyProgrammableBlock, Request> Late = new();

    [HarmonyPrefix]
    [HarmonyPatch("Closing")]
    private static void Forget(MyProgrammableBlock __instance) => Pending.Remove(__instance);

    // The script starts. A later start of the same block is one the game asked for.
    [HarmonyPrefix]
    [HarmonyPatch("CreateInstance")]
    private static void Started(MyProgrammableBlock __instance) => Late.Remove(__instance);

    [HarmonyPrefix]
    [HarmonyPatch("OnProgramTermination")]
    private static void Terminated(MyProgrammableBlock __instance)
    {
        // The game starts a script in the first update after the block is made, whatever stopped it
        // before that. Welding a projected block does: it gets its owner right after Init (DIS-291).
        // Keep the queued compile for that start. Later the script would be running, and stops, also
        // when it is compiled and waits for the next update to start.
        if (Late.Remove(__instance))
            __instance.m_needsInstantiation = false;
        if (!__instance.m_needsInstantiation)
            Pending.Remove(__instance);
    }

    // The terminal button and the vanilla network event both call this server handler.
    [HarmonyPrefix]
    [HarmonyPatch("Recompile")]
    private static bool Recompile(MyProgrammableBlock __instance, bool instantiate)
    {
        if (
            !Sync.IsServer
            || !CompilationWorkers.Enabled
            || !Pending.TryGetValue(__instance, out var request)
            || request.Program != __instance.m_programData
        )
            return true;

        if (instantiate)
        {
            request.Instantiate = true;
            __instance.m_needsInstantiation = false;
        }
        // Like the original, take back the message of a stop the queued compile recovers from
        if (__instance.m_terminationReason != MyProgrammableBlock.ScriptTerminationReason.None)
        {
            __instance.m_terminationReason = MyProgrammableBlock.ScriptTerminationReason.None;
            __instance.SetDetailedInfo("");
        }
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch("ExecuteCode")]
    private static bool ExecuteCode(
        MyProgrammableBlock __instance,
        ref string response,
        ref MyProgrammableBlock.ScriptTerminationReason __result
    )
    {
        if (__instance.CurrentAssembly != null || !Pending.TryGetValue(__instance, out _))
            return true;

        // A run before activation has no instance yet. Keep its transient state out of the terminal.
        response = string.Empty;
        __result = MyProgrammableBlock.ScriptTerminationReason.NoScript;
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch("Compile")]
    private static bool Compile(
        MyProgrammableBlock __instance,
        string program,
        string storage,
        bool instantiate
    )
    {
        var block = __instance;
        Pending.Remove(block);
        Late.Remove(block);
        if (!CompilationWorkers.Enabled || !Sync.IsServer)
            return true;

        var session = MySession.Static;
        block.m_scriptComponent.NeedsUpdate = MyEntityUpdateEnum.NONE;
        block.m_scriptComponent.UpdateFrequency = UpdateFrequency.None;
        if (
            !session.EnableIngameScripts
            || block.CubeGrid.IsPreview
            || !block.CubeGrid.CreatePhysics
        )
            return false;

        var request = new Request(program, instantiate);
        Pending.Add(block, request);
        // Init and the first physical simulation update both request a deferred instance.
        // The latter has already cleared m_needsInstantiation when it calls Recompile(false).
        bool needsInstance = !string.IsNullOrEmpty(program);
        // Init leaves it set for the first update, as in the game. Terminated depends on that.
        if (instantiate)
            block.m_needsInstantiation = false;
        block.CurrentAssembly = null;
        block.m_instance = null;
        block.m_terminationReason = MyProgrammableBlock.ScriptTerminationReason.None;
        var game = MySandboxGame.Static;
        var file = Path.Combine(MyFileSystem.UserDataPath, block.GetAssemblyName());
        var name = "PB: " + block.DisplayName + " (" + block.EntityId + ")";
        try
        {
            var compilation = MyVRage.Platform.Scripting.CompileIngameScriptAsync(
                file,
                program,
                out var diagnostics,
                name,
                "Program",
                "MyGridProgram",
                MyFakes.ENABLE_PROGRAMMABLE_BLOCK_MEMORY_LIMIT
            );
            _ = compilation.ContinueWith(
                finished =>
                {
                    var error = finished.Exception?.GetBaseException();
                    game.Invoke(
                        () =>
                        {
                            if (!Pending.TryGetValue(block, out var current) || current != request)
                                return;
                            Pending.Remove(block);
                            if (
                                block.Closed
                                || block.MarkedForClose
                                || MySession.Static != session
                                || !session.EnableIngameScripts
                                || block.CubeGrid.IsPreview
                                || !block.CubeGrid.CreatePhysics
                            )
                                return;
                            // The result may arrive before the block's first update, which clears this
                            bool late = !block.m_needsInstantiation;
                            block.m_needsInstantiation = false;
                            block.m_terminationReason = MyProgrammableBlock
                                .ScriptTerminationReason
                                .None;
                            try
                            {
                                if (error != null)
                                    throw error;
                                block.CurrentAssembly = finished.GetAwaiter().GetResult();
                                block.m_compilerErrors.Clear();
                                block.m_compilerErrors.AddRange(diagnostics.Select(m => m.Text));
                                if (block.CurrentAssembly == null)
                                    block.SetDetailedInfo(
                                        string.Join(Environment.NewLine, block.m_compilerErrors)
                                    );
                                else if (request.Instantiate)
                                    block.CreateInstance(
                                        block.CurrentAssembly,
                                        block.m_compilerErrors,
                                        storage
                                    );
                                else if (needsInstance)
                                {
                                    block.m_needsInstantiation = true;
                                    if (late)
                                        Late.Add(block, request);
                                    block.NeedsUpdate |= MyEntityUpdateEnum.EACH_FRAME;
                                }
                            }
                            catch (Exception failure)
                            {
                                ShowFailure(block, failure);
                            }
                        },
                        nameof(ProgrammableBlockCompilation)
                    );
                },
                System.Threading.Tasks.TaskScheduler.Default
            );
        }
        catch (Exception error)
        {
            Pending.Remove(block);
            ShowFailure(block, error);
        }
        return false;
    }

    private static void ShowFailure(MyProgrammableBlock block, Exception error)
    {
        Common.Logger.Error(
            error,
            "Could not finish compilation for programmable block {0}",
            block.EntityId
        );
        block.SetDetailedInfo(
            MyTexts.GetString(MySpaceTexts.ProgrammableBlock_Exception_ExceptionCaught)
                + error.Message
        );
    }
}
