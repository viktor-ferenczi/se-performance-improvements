# `Shared/Patches/ScriptCompiler/ProgrammableBlockCompilation.cs`

*Submits live programmable-block compiles without waiting on the simulation thread.*

|  |  |
| --- | --- |
| **Module** | [World Loading Patches](../../../../modules/world-loading.md) |
| **Source** | [`ProgrammableBlockCompilation.cs`](../../../../../Shared/Patches/ScriptCompiler/ProgrammableBlockCompilation.cs) (236 lines) |
| **Kind** | Static Harmony patch class |
| **Role** | Performance patch |

## Purpose

A source change supersedes the pending result for that block. Repeated requests for the same source reuse the pending compilation. A successful result activates on the game thread after the block and session are checked again. Compilation failure writes the diagnostics into the terminal.

## Key members

`Recompile` coalesces duplicate requests at the server event handler. `ExecuteCode` skips a run while the block is waiting for its assembly. `Compile` submits the current program and schedules completion. `Forget` drops the pending result when a block closes.

`Terminated` does the same when a script is stopped, except before the block's first update. Until then the game still has the script's start ahead of it (`m_needsInstantiation`), so it starts whatever happened in between. Welding a projected block depends on this: in survival the block gets its owner right after `Init`, and a change of the owner stops its script (DIS-291). The same change a few updates later leaves the script stopped until somebody recompiles it, with the plugin and without it. `Late` holds the blocks whose compile finished after their first update, until the script starts, so a stop also counts in the moment between the compile and the start. `Tools/PbRestart` checks these cases on a server.

## References

[Compilation settings](../../../../PerformanceFixes.md#caching-compiled-mods-and-in-game-scripts)

---

*[Handbook](../../../../TOC.md) · [Module: World Loading Patches](../../../../modules/world-loading.md) · [Index](../../../../Index.md)*
