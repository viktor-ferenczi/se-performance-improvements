# `Shared/Config/IPluginConfig.cs`

*Shared configuration contract: one toggle per performance fix (plus the Havok thread count mode and number), and `INotifyPropertyChanged` so both platforms can react to live config updates.*

|  |  |
| --- | --- |
| **Module** | [Shared Plugin Core](../../../modules/shared-plugin-core.md) |
| **Source** | [`IPluginConfig.cs`](../../../../Shared/Config/IPluginConfig.cs) (479 lines) |
| **Kind** | Interface extending `INotifyPropertyChanged` |
| **Role** | Configuration contract |

## Purpose

`IPluginConfig` is the sole configuration dependency of every Harmony patch in the `Shared` project. Patch prefix/postfix methods gate their work with a guard like `if (!Common.Config.Enabled || !Common.Config.FixXxx) return;`, reading through this interface so the patch code compiles and runs identically on both platforms.

The client implements this interface with its in-game settings dialog class (`ClientPlugin.Config`); the server implements it with [`PerformanceConfig.cs`](../../ServerPlugin/Config/PerformanceConfig.cs.md). Both implementations notify via `INotifyPropertyChanged` when a value changes, allowing [`Plugin.cs`](../../ServerPlugin/Plugin.cs.md) to re-persist the config to disk on Quasar-pushed updates.

Every property maps to a distinct performance fix described in `Docs/PerformanceFixes.md`. The server groups them into UI tabs (world load / networking, simulation, restart-required, and optional, the latter off by default on the server); the interface roughly follows those groups, but its order is not authoritative.

Most are `bool`. The exception is the Havok physics thread count, which is a `HavokThreadCountMode` (`Game`, `Auto` or `Manual`) plus an `int`; both are declared in this file, together with the `HavokThreads` helper holding the range (2..64) and the automatic value (`min(6, physicalCores - 1)`, with the logical processor count standing in when the topology cannot be read). That helper lives here rather than in the patch which applies it ([`MyWindowsSystemPatch.cs`](../Patches/Physics/MyWindowsSystemPatch.cs.md)), so a config class can use it in an attribute or a property default without touching `Common` while it is still being constructed.

## Key members

| Member | Kind | Description |
| --- | --- | --- |
| `CompilationCacheRoot` | Property | Root for both compilation caches. Defaults to `Performance`, relative to the instance’s `Storage` folder. Absolute paths are supported. Changes apply on restart. |
| `CompileOnWorkerThreads` | Boolean property | Run mod and PB compilations on worker threads. Enabled by default. |
| `MaxConcurrentCompilations` | Integer property | Shared worker limit for mod and PB compilation. Accepts 1–16 and defaults to 2. |
| `Enabled` | Property | Master kill-switch; when `false` all patches skip their logic. |
| `FixGridMerge` / `FixGridPaste` | Properties | Suppress conveyor/world updates during merge and paste operations. |
| `FixGridGroups` | Property | Suppress resource updates during grid-group transitions. |
| `CacheMods` / `CacheScripts` | Properties | Enable compiled-mod and PB-script caching. |
| `FixGarbageCollection` | Property | Skip selected `GC.Collect` calls. |
| `FixSafeZone` / `FixSafeAction` | Properties | Cache safe-zone membership and action-allowed results. |
| `FixConveyor` | Property | Cache conveyor network reachability lookups. |
| `FixAccess` / `FixTerminal` | Properties | Cache block access rights and PB access checks. |
| `FixScriptCounter` / `ScriptRunLimitMs` / `ScriptSoftLimitMs` | Properties | Per-thread PB instruction counter (needs restart, applied by the Preloader), the hard time limit per PB run in ms, and the soft limit that stops a script slower than it in 3 runs in a row. |
| `ScriptPlayerQuota` / `ScriptPlayerSoftLimitMs` / `ScriptPlayerHardLimitMs` / `ScriptPlayerQuotaExemptAdmins` | Properties | Per-player PB time quota per frame (`ScriptPlayerQuotaMode` Off, Report, Enforce): turns off a player's most expensive PBs until the rest fits over the hard limit, or the most expensive one over the soft limit in 3 frames in a row. See `ScriptQuota`. |
| `FixScriptProxies` | Property | Gives the PB scripts that may run on a worker thread proxies behind their roots, with the policy of `ScriptPolicyTable.cs` for every game member they call. |
| `FixScriptScheduler` / `ScriptFrameBudgetMs` | Properties | PB time budget per frame in ms; the scheduled runs over it wait for later frames. |
| `ScriptThreadCountMode` / `ScriptThreadCount` | Properties | PB worker thread count (`ScriptThreadCountMode`, `ScriptThreads`); not used until scripts run on a worker thread. |
| `ScriptOffMain*` | Properties | One per mechanism (`StandIn`) that lets scripts calling its members run on a worker thread; Sensing and Transfers are off by default. |
| `ScriptLogThreadDecisions` | Property | Logs where each PB's script runs and why, when a PB is first seen and when that changes. |
| `FixMemoryStats` | Property | Read the process memory size for the statistics once per second instead of every frame. |
| `FixTargetGroups` | Property | Refresh the turret target groups in linear instead of quadratic time. |
| `PhysicsClusterPadding` | Property | Local padding in meters used by the physics cluster tree (500–10,000, default 10,000). |
| `FastClusterMoveSpeed` | Property | Speed in m/s above which `FixFastClusterMoves` counts a body as fast. |
| `FixFastClusterMoves` | Property | Give a fast ship (Trade Lanes, warp drives) leaving its physics cluster a cluster of its own instead of rebuilding the clusters around it. |
| `FixToolbar` | Property | Cache the terminal actions of block groups on the toolbar (client only). |
| `FixProjection` | Property | Disable functional blocks in projected grids. |

## References

- [`PerformanceConfig.cs`](../../ServerPlugin/Config/PerformanceConfig.cs.md) — server-side implementation
- [`Common.cs`](../Plugin/Common.cs.md) — exposes the active implementation via `Common.Config`
- [`ICommonPlugin.cs`](../Plugin/ICommonPlugin.cs.md) — aggregates `IPluginConfig` as `Config`

---

*[Handbook](../../../TOC.md) · [Module: Shared Plugin Core](../../../modules/shared-plugin-core.md) · [Index](../../../Index.md)*
