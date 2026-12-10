using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using HarmonyLib;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using IngameTerminalBlock = Sandbox.ModAPI.Ingame.IMyTerminalBlock;
using ModTerminalBlock = Sandbox.ModAPI.IMyTerminalBlock;

namespace Shared.Patches
{
    // IMyGridTerminalSystem.SearchBlocksOfName, which PB scripts and mods call to find blocks
    // by part of their name, turns every block's name into a new string to search it. A
    // script that looks up its blocks on every run allocates the names of the whole grid
    // each time.
    //
    // This searches the same text with the same comparison (ordinal, ignoring case) in a
    // reused buffer. .NET only: on .NET Framework the span search would not be the same
    // comparison as the game's string search, so the game's code stays there.
    [HarmonyPatch(typeof(MyGridTerminalSystem))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyGridTerminalSystemSearchPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyGridTerminalSystemSearchPatch),
            () => Config.Enabled && Config.FixMemory
        );

#if NETCOREAPP
        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();
#else
        private static bool Prepare() => false;

        public static void Update() { }
#endif

        // PB scripts may run on worker threads
        [ThreadStatic]
        private static char[] buffer;

        private static bool NameContains(StringBuilder name, string value)
        {
#if NETCOREAPP
            var length = name.Length;
            var chars = buffer;
            if (chars == null || chars.Length < length)
                buffer = chars = new char[Math.Max(length, 64)];
            name.CopyTo(0, chars, 0, length);
            return chars
                .AsSpan(0, length)
                .Contains(value.AsSpan(), StringComparison.OrdinalIgnoreCase);
#else
            return name.ToString().IndexOf(value, StringComparison.OrdinalIgnoreCase) != -1;
#endif
        }

        [HarmonyPrefix]
        [HarmonyPatch("Sandbox.ModAPI.Ingame.IMyGridTerminalSystem.SearchBlocksOfName")]
        [EnsureCode("754b2b41")]
        private static bool IngameSearchBlocksOfNamePrefix(
            MyGridTerminalSystem __instance,
            string name,
            List<IngameTerminalBlock> blocks,
            Func<IngameTerminalBlock, bool> collect
        )
        {
            // A null name goes to the game's code, which throws for it
            if (name == null || !Config.Enabled || !Config.FixMemory)
            {
                return true;
            }

            blocks?.Clear();
            foreach (MyTerminalBlock block in __instance.m_blocks)
            {
                if (
                    NameContains(block.CustomName, name)
                    && block.IsAccessibleForProgrammableBlock
                    && (collect == null || collect(block))
                )
                {
                    blocks?.Add(block);
                }
            }

            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch("Sandbox.ModAPI.IMyGridTerminalSystem.SearchBlocksOfName")]
        [EnsureCode("ab0c9564")]
        private static bool ModSearchBlocksOfNamePrefix(
            MyGridTerminalSystem __instance,
            string name,
            List<ModTerminalBlock> blocks,
            Func<ModTerminalBlock, bool> collect
        )
        {
            if (name == null || blocks == null || !Config.Enabled || !Config.FixMemory)
            {
                return true;
            }

            blocks.Clear();
            foreach (MyTerminalBlock block in __instance.m_blocks)
            {
                if (NameContains(block.CustomName, name) && (collect == null || collect(block)))
                {
                    blocks.Add(block);
                }
            }

            return false;
        }
    }
}
