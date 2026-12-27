# `ServerPlugin/Config/PerformanceConfig.cs`

*XML-serialized server configuration implementing [`IPluginConfig.cs`](../../Shared/Config/IPluginConfig.cs.md); each property corresponds to one toggleable performance fix.*

|  |  |
| --- | --- |
| **Module** | [Server Plugin Entry Point](../../../modules/server-plugin.md) |
| **Source** | [`PerformanceConfig.cs`](../../../../ServerPlugin/Config/PerformanceConfig.cs) (660 lines) |
| **Kind** | Class extending `PluginSdk.Config.PluginConfig`, implementing `IPluginConfig` |
| **Role** | Configuration |

## Purpose

`PerformanceConfig` is the single source of truth for all performance fix toggles on the server. It derives from `PluginSdk.Config.PluginConfig` (which supplies `INotifyPropertyChanged` via `SetField`) and implements [`IPluginConfig.cs`](../../Shared/Config/IPluginConfig.cs.md) so Harmony patches in the `Shared` project can gate on it through [`Common.cs`](../../Shared/Plugin/Common.cs.md).`Config` without any direct reference to the server assembly.

The class is decorated with `[Tab]` and `[Section]` attributes from PluginSdk so Quasar can render a structured admin UI automatically. Properties are grouped into seven sections: **Core** (global enable), **World load & networking**, **Simulation**, **Requires server restart**, **Optional (off by default)**, and **Programmable blocks** (the PB script cache, the PB access skip and the PB counter, run limits and frame budget, whatever their default), and **PB on worker thread** (the `ScriptOffMain*` options and the thread decision log). The "optional" group holds the fixes left off on the server after weighing their server-side risk against their gain (SE-635): the conveyor lookup cache, the block access cache (compiled out) and the two that change what players see (LCD surface visibility, projected block disabling). They default to `false` on the server, while everything else defaults to `true`, as it does on the client. Fixes that require a server restart are grouped separately to make the constraint explicit in the UI.

Each property uses a C# 13 field keyword (`set => SetField(ref field, value)`) to fire `PropertyChanged` on mutation, which [`Plugin.cs`](../Plugin.cs.md) subscribes to in order to persist the updated file immediately via `ConfigStorage.SaveXml`.

## Key members

| Member | Kind | Description |
| --- | --- | --- |
| `CompilationCacheRoot` | Property | Root for both compilation caches. Defaults to `Performance`, relative to the instance’s `Storage` folder. Absolute paths are supported. Changes apply on restart. |
| `CompileOnWorkerThreads` | Boolean property | Run mod and PB compilations on worker threads. Enabled by default. |
| `MaxConcurrentCompilations` | Integer property | Shared worker limit for mod and PB compilation. Accepts 1–16 and defaults to 2. |
| `Enabled` | Property | Master switch; disables all patches when `false`. Default: `true`. |
| `FixGridMerge` / `FixGridPaste` | Properties | Suppress redundant conveyor/world updates during merge and paste. Default: `true`. |
| `FixGridGroups` | Property | Suppresses resource updates while grids move between groups. Default: `true`. |
| `CacheMods` / `CacheScripts` | Properties | Cache compiled mods and PB scripts across restarts. Default: `true`. |
| `FixGarbageCollection` | Property | Skips selected `GC.Collect` calls to avoid long pauses. Default: `true`. |
| `FixSafeZone` / `FixSafeAction` | Properties | Cache safe-zone `IsSafe` and `IsActionAllowed` results. Default: `true`. |
| `FixConveyor` | Property | Caches conveyor network reachability lookups. Default: `false` (optional). |
| `FixAccess` | Property | Caches block access rights. Default: `false` (optional). |
| `FixTerminal` | Property | Skips the PB access walk when nothing it depends on changed. Default: `true`. |
| `FixMemoryStats` | Property | Reads the process memory size for the statistics once per second. Default: `true`. |
| `FixTargetGroups` | Property | Refreshes the turret target groups in linear instead of quadratic time. Default: `true`. |
| `PhysicsClusterPadding` | Property | Local padding in meters used by the physics cluster tree (500–10,000, default 500). |
| `UpgradeImageSharp` | Property | Decodes planet maps and PNG textures with the bundled newer ImageSharp. Default: `true`. |
| `FixVoxelStream` | Property | Compresses planets off the game thread when sending them to clients (needs restart). Default: `false`. |
| `SkipVoxelPreload` | Property | Skips loading the vanilla asteroid voxel files on start (needs restart). Default: `true`. |
| `FixXmlDeserialization` | Property | Reuses the XML readers' name IDs so worlds, blueprints and definitions parse faster from XML. Default: `true`. |
| `BackgroundGridInit` | Property | Builds grids created through `MyEntities.CreateFromObjectBuilderParallel` on a thread of their own instead of stopping the server until they are built (needs restart). Default: `false`. |
| `HavokThreadCountMode` / `HavokThreadCount` | Properties | Auto requests two workers on cluster nodes. Standalone servers reserve one core and cap the pool at six. Game keeps engine defaults. The count defaults to the constant 6, the same in Quasar and on every node. |
| `PinHavokThreads` | Property | Keep the game thread and Havok workers on separate cores sharing L3 on eligible cluster nodes. Parallel PB workers reuse the Havok cores. Requires restart. |
| `FixToolbar` | Property | Server-side stub (`get => false; set { }`): the toolbar is client only, so the option is not offered. |
| `FixProjection` | Property | Disables functional blocks in projected grids. Default: `false` (optional). |

## References

- [`IPluginConfig.cs`](../../Shared/Config/IPluginConfig.cs.md) — shared interface this class implements
- [`Plugin.cs`](../Plugin.cs.md) — loads, persists, and subscribes to this config
- [`Common.cs`](../../Shared/Plugin/Common.cs.md) — receives the config via `SetPlugin` and exposes it to all patches

---

*[Handbook](../../../TOC.md) · [Module: Server Plugin Entry Point](../../../modules/server-plugin.md) · [Index](../../../Index.md)*
