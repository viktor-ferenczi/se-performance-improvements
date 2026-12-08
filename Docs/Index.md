# Index

Every documented source file, grouped by module. See the [Handbook (TOC)](TOC.md) for the guided, top-down view.

**111 files across 16 modules.**

## [Client Plugin Entry Point](modules/client-plugin.md)

| File | Path | Summary |
| --- | --- | --- |
| [`Config.cs`](files/ClientPlugin/Config.cs.md) | `ClientPlugin/Config.cs` | Declares all client-side performance-fix toggles as `bool` properties decorated with settings-framework attributes, forming the single source of truth for both the in-game dialog and the shared Harmony patch guards. |
| [`Plugin.cs`](files/ClientPlugin/Plugin.cs.md) | `ClientPlugin/Plugin.cs` | Pulsar `IPlugin` entry point that initialises Harmony patches, registers the shared plugin common state, and opens the in-game settings dialog on demand. |
| [`Preloader.cs`](files/ClientPlugin/Preloader.cs.md) | `ClientPlugin/Preloader.cs` | Namespace-less preloader hook Pulsar calls before the game starts; installs the early Harmony bootstrap so the `"Early"` patch category is applied before the game's own startup preloading. |

## [Client Settings UI Framework](modules/client-settings.md)

| File | Path | Summary |
| --- | --- | --- |
| [`ConfigStorage.cs`](files/ClientPlugin/Settings/ConfigStorage.cs.md) | `ClientPlugin/Settings/ConfigStorage.cs` | Serialises and deserialises `Config.Current` as an XML file in the user's Space Engineers storage folder. |
| [`Button.cs`](files/ClientPlugin/Settings/Elements/Button.cs.md) | `ClientPlugin/Settings/Elements/Button.cs` | `[Button]` attribute and `IElement` implementation that exposes a `void`-returning `Action` method on `Config` as a clickable button in the settings dialog. |
| [`Checkbox.cs`](files/ClientPlugin/Settings/Elements/Checkbox.cs.md) | `ClientPlugin/Settings/Elements/Checkbox.cs` | `[Checkbox]` attribute and `IElement` implementation that renders a `bool` config property as a checkbox, label and description row with immediate write-through to `Config.Current`. |
| [`Color.cs`](files/ClientPlugin/Settings/Elements/Color.cs.md) | `ClientPlugin/Settings/Elements/Color.cs` | `[Color]` attribute and `IElement` implementation that renders a `VRageMath.Color` property as a label, colour-preview button, and hex textbox. |
| [`Control.cs`](files/ClientPlugin/Settings/Elements/Control.cs.md) | `ClientPlugin/Settings/Elements/Control.cs` | Immutable wrapper around a `MyGuiControlBase` that carries layout hints (`FixedWidth`, `FillFactor`, `MinWidth`, `RightMargin`, `Offset`, `OriginAlign`) consumed by the active `Layout.cs`. |
| [`Dropdown.cs`](files/ClientPlugin/Settings/Elements/Dropdown.cs.md) | `ClientPlugin/Settings/Elements/Dropdown.cs` | `[Dropdown]` attribute and `IElement` implementation that renders an `enum`-typed config property as a label + combo-box, automatically populating items from enum member names. |
| [`Element.cs`](files/ClientPlugin/Settings/Elements/Element.cs.md) | `ClientPlugin/Settings/Elements/Element.cs` | `IElement` interface — the contract every settings-dialog attribute must implement to supply typed GUI controls to `SettingsGenerator`. |
| [`Keybind.cs`](files/ClientPlugin/Settings/Elements/Keybind.cs.md) | `ClientPlugin/Settings/Elements/Keybind.cs` | `[Keybind]` attribute and `IElement` implementation that renders a `Binding.cs`-typed config property as a label, key-assignment button, and Ctrl/Alt/Shift checkboxes. |
| [`Separator.cs`](files/ClientPlugin/Settings/Elements/Separator.cs.md) | `ClientPlugin/Settings/Elements/Separator.cs` | `[Separator]` attribute and `IElement` implementation that inserts an orange section-caption label followed by a full-width horizontal rule between groups of settings. |
| [`Slider.cs`](files/ClientPlugin/Settings/Elements/Slider.cs.md) | `ClientPlugin/Settings/Elements/Slider.cs` | `[Slider]` attribute and `IElement` implementation that renders a `float` or `int` config property as a label, range slider, and live value label, with optional manual numeric entry. |
| [`Textbox.cs`](files/ClientPlugin/Settings/Elements/Textbox.cs.md) | `ClientPlugin/Settings/Elements/Textbox.cs` | `[Textbox]` attribute and `IElement` implementation that renders a `string` config property as a label + free-text input box. |
| [`Layout.cs`](files/ClientPlugin/Settings/Layouts/Layout.cs.md) | `ClientPlugin/Settings/Layouts/Layout.cs` | Abstract base class that every layout strategy must implement: it declares the screen size, the control-creation step, and the positioning step. |
| [`None.cs`](files/ClientPlugin/Settings/Layouts/None.cs.md) | `ClientPlugin/Settings/Layouts/None.cs` | A no-op `Layout.cs` that places all controls at the origin with no containers — used as the initial placeholder layout before the dialog is opened. |
| [`Simple.cs`](files/ClientPlugin/Settings/Layouts/Simple.cs.md) | `ClientPlugin/Settings/Layouts/Simple.cs` | `Layout.cs` that arranges controls in a vertically scrollable single-column list, distributing horizontal space according to each `Control`'s fill-factor. |
| [`SettingsGenerator.cs`](files/ClientPlugin/Settings/SettingsGenerator.cs.md) | `ClientPlugin/Settings/SettingsGenerator.cs` | Reflects over `Config` properties and methods at startup to build an `AttributeInfo` list, then drives the active `Layout` to materialise GUI controls and wire them to the live config. |
| [`SettingsScreen.cs`](files/ClientPlugin/Settings/SettingsScreen.cs.md) | `ClientPlugin/Settings/SettingsScreen.cs` | `MyGuiScreenBase` subclass that hosts the plugin settings controls and triggers config persistence when the dialog is closed. |
| [`Binding.cs`](files/ClientPlugin/Settings/Tools/Binding.cs.md) | `ClientPlugin/Settings/Tools/Binding.cs` | Value type representing a keyboard shortcut (key + Ctrl/Alt/Shift modifiers) with press-detection helpers. |
| [`Tools.cs`](files/ClientPlugin/Settings/Tools/Tools.cs.md) | `ClientPlugin/Settings/Tools/Tools.cs` | Shared utility class providing automatic PascalCase-to-label conversion, text wrapping for descriptions and tooltips, and hex-colour parsing/formatting helpers used across the settings element classes. |

## [Server Plugin Entry Point](modules/server-plugin.md)

| File | Path | Summary |
| --- | --- | --- |
| [`PerformanceConfig.cs`](files/ServerPlugin/Config/PerformanceConfig.cs.md) | `ServerPlugin/Config/PerformanceConfig.cs` | XML-serialized server configuration implementing `IPluginConfig.cs`; each property corresponds to one toggleable performance fix. |
| [`Plugin.cs`](files/ServerPlugin/Plugin.cs.md) | `ServerPlugin/Plugin.cs` | Dedicated-server plugin entry point: applies the Harmony patches in two phases (uncategorized early via the Preloader bootstrap, the "Late" category from `Init`), loads config, and drives the per-tick update loop. |
| [`Preloader.cs`](files/ServerPlugin/Preloader.cs.md) | `ServerPlugin/Preloader.cs` | Namespace-less preloader hook the Magnetar dedicated-server loader calls before the game starts; installs the early Harmony bootstrap so the plugin's patches are applied before world-load mod/script compilation. |
| [`PerformanceStats.cs`](files/ServerPlugin/Stats/PerformanceStats.cs.md) | `ServerPlugin/Stats/PerformanceStats.cs` | Publishes each captured `StatisticsSnapshot.cs` through the Magnetar PluginSdk statistics API under the `Performance` provider name, so the Quasar Agent can collect and chart the plugin's cache hit rates and conveyor call counts. |

## [Shared Plugin Core](modules/shared-plugin-core.md)

| File | Path | Summary |
| --- | --- | --- |
| [`IPluginConfig.cs`](files/Shared/Config/IPluginConfig.cs.md) | `Shared/Config/IPluginConfig.cs` | Shared configuration contract: one toggle per performance fix (plus the Havok thread count mode and number), and `INotifyPropertyChanged` so both platforms can react to live config updates. |
| [`Common.cs`](files/Shared/Plugin/Common.cs.md) | `Shared/Plugin/Common.cs` | Shared bootstrap and static state hub: `SetPlugin` wires up the logger, config, filesystem directories and patch configuration once per process; `AttachPlugin` (re)points the shared accessors, letting the server swap its early stand-in for the live instance. |
| [`ICommonPlugin.cs`](files/Shared/Plugin/ICommonPlugin.cs.md) | `Shared/Plugin/ICommonPlugin.cs` | Contract that both client and server plugin classes must implement so `Common.cs` can accept either without a circular assembly reference. |
| [`Statistics.cs`](files/Shared/Stats/Statistics.cs.md) | `Shared/Stats/Statistics.cs` | Central switch and driver for the plugin's runtime statistics: gates collection on the `CollectStatistics` option, captures the patch and cache counters into a `StatisticsSnapshot.cs` once per period and hands it to the host's `Publisher`. |
| [`StatisticsSnapshot.cs`](files/Shared/Stats/StatisticsSnapshot.cs.md) | `Shared/Stats/StatisticsSnapshot.cs` | Host-agnostic, point-in-time capture of the plugin's runtime statistics: one `CacheStatEntry` per instrumented cache plus the conveyor `PullItem` / `PullItems` call counts for the period. |

## [Logging](modules/logging.md)

| File | Path | Summary |
| --- | --- | --- |
| [`IPluginLogger.cs`](files/Shared/Logging/IPluginLogger.cs.md) | `Shared/Logging/IPluginLogger.cs` | Environment-agnostic logging contract used by all patch code in the `Shared` project. |
| [`LogFormatter.cs`](files/Shared/Logging/LogFormatter.cs.md) | `Shared/Logging/LogFormatter.cs` | Thread-safe, allocation-minimising log message formatter that prepends a plugin prefix and appends full exception chains. |
| [`PluginLogger.cs`](files/Shared/Logging/PluginLogger.cs.md) | `Shared/Logging/PluginLogger.cs` | Concrete `IPluginLogger.cs` implementation that writes to the game's `MyLog` via `LogFormatter.cs`. |

## [Shared Tools & Data Structures](modules/tools.md)

| File | Path | Summary |
| --- | --- | --- |
| [`Cache.cs`](files/Shared/Tools/Cache.cs.md) | `Shared/Tools/Cache.cs` | Generic time-bounded key/value cache protected by a reader/writer lock. |
| [`CacheStat.cs`](files/Shared/Tools/CacheStat.cs.md) | `Shared/Tools/CacheStat.cs` | Lightweight, non-thread-safe accumulator for cache hit-rate statistics used in DEBUG builds. |
| [`CodeChange.cs`](files/Shared/Tools/CodeChange.cs.md) | `Shared/Tools/CodeChange.cs` | Data class describing a detected mismatch between the expected and actual IL hash of a patched game method. |
| [`CompilationQueue.cs`](files/Shared/Tools/CompilationQueue.cs.md) | `Shared/Tools/CompilationQueue.cs` | Bounds concurrent asynchronous work and admits waiting requests in FIFO order. |
| [`ConveyorStat.cs`](files/Shared/Tools/ConveyorStat.cs.md) | `Shared/Tools/ConveyorStat.cs` | Non-thread-safe call-count and failure-rate accumulator for the conveyor reachability cache. |
| [`EnsureCode.cs`](files/Shared/Tools/EnsureCode.cs.md) | `Shared/Tools/EnsureCode.cs` | Custom attribute that verifies the IL hash of a Harmony-patched game method at plugin startup, detecting game updates that would break a patch. |
| [`GameAssembliesToPublicize.cs`](files/Shared/Tools/GameAssembliesToPublicize.cs.md) | `Shared/Tools/GameAssembliesToPublicize.cs` | Assembly-level `[IgnoresAccessChecksTo]` declarations listing every game assembly publicized by Krafs.Publicizer. |
| [`Hashing.cs`](files/Shared/Tools/Hashing.cs.md) | `Shared/Tools/Hashing.cs` | Static utility providing FNV-1a string hashing, IL-body hashing for Harmony `MethodInfo`/`ConstructorInfo`, and a combining hash accumulator. |
| [`IgnoresAccessChecksToAttribute.cs`](files/Shared/Tools/IgnoresAccessChecksToAttribute.cs.md) | `Shared/Tools/IgnoresAccessChecksToAttribute.cs` | Provides the `IgnoresAccessChecksToAttribute` class required at runtime when the plugin is loaded by Pulsar/Magnetar rather than built directly in an IDE. |
| [`LegacyModRewriters.cs`](files/Shared/Tools/LegacyModRewriters.cs.md) | `Shared/Tools/LegacyModRewriters.cs` | Legacy fallback for `ModRewriterVersions.cs`: recognizes the pre-`Rewrite`-hook dotnet-compat and linux-compat builds loaded by old Pulsar and Magnetar releases by their compiler-hook marker types, so their content IDs still feed the compilation cache keys. |
| [`ModRewriterVersions.cs`](files/Shared/Tools/ModRewriterVersions.cs.md) | `Shared/Tools/ModRewriterVersions.cs` | Detects the loaded mod-rewriting plugins and hashes their content IDs, so the code of each rewriter contributes to the mod and in-game script compilation cache keys. |
| [`MySessionExtensions.cs`](files/Shared/Tools/MySessionExtensions.cs.md) | `Shared/Tools/MySessionExtensions.cs` | Extension methods on `MySession` exposing the internal `m_updateAllowed` flag through publicized direct access. |
| [`ObjectPools.cs`](files/Shared/Tools/ObjectPools.cs.md) | `Shared/Tools/ObjectPools.cs` | Shared `StringBuilder` pool backed by the game's `MyConcurrentBucketPool`, reducing GC pressure from frequent string formatting. |
| [`PerformanceStorage.cs`](files/Shared/Tools/PerformanceStorage.cs.md) | `Shared/Tools/PerformanceStorage.cs` | Resolves the compilation cache folders and migrates plugin files from the previous layout. |
| [`PreloaderHelpers.cs`](files/Shared/Tools/PreloaderHelpers.cs.md) | `Shared/Tools/PreloaderHelpers.cs` | Static helper class for Mono.Cecil-based preloader patches: IL index search, hash verification, and debug IL recording over `Collection<Instruction>`. |
| [`RateLimiter.cs`](files/Shared/Tools/RateLimiter.cs.md) | `Shared/Tools/RateLimiter.cs` | Simple token-bucket rate limiter that caps the number of log messages (or any action) permitted per reporting period. |
| [`RewriterIdentity.cs`](files/Shared/Tools/RewriterIdentity.cs.md) | `Shared/Tools/RewriterIdentity.cs` | Content ID of a rewriter plugin that survives a rebuild from unchanged source, and the redirect from older builds' random assembly names to the loaded build. |
| [`RwLock.cs`](files/Shared/Tools/RwLock.cs.md) | `Shared/Tools/RwLock.cs` | Lightweight spin-based reader/writer lock implemented as static helpers over a shared `int` counter, plus a convenience wrapper class. |
| [`RwLockDictionary.cs`](files/Shared/Tools/RwLockDictionary.cs.md) | `Shared/Tools/RwLockDictionary.cs` | `Dictionary<TK, TV>` subclass with embedded spin-based reader/writer locking, used as the backing store for all plugin caches. |
| [`RwLockHashSet.cs`](files/Shared/Tools/RwLockHashSet.cs.md) | `Shared/Tools/RwLockHashSet.cs` | `HashSet<T>` subclass with embedded spin-based reader/writer locking, used for thread-safe set membership tracking. |
| [`ScriptCacheKey.cs`](files/Shared/Tools/ScriptCacheKey.cs.md) | `Shared/Tools/ScriptCacheKey.cs` | Builds the cache key of a compiled script assembly as one SHA-1 over an ordered sequence of strings. |
| [`TranspilerHelpers.cs`](files/Shared/Tools/TranspilerHelpers.cs.md) | `Shared/Tools/TranspilerHelpers.cs` | Static helper class for Harmony transpiler patches: IL search, hash verification, debug IL recording, and deep-clone utilities for `CodeInstruction` sequences. |
| [`TwoLayerCache.cs`](files/Shared/Tools/TwoLayerCache.cs.md) | `Shared/Tools/TwoLayerCache.cs` | Two-layer cache that combines a lock-free immutable read path with a synchronized mutable write path for minimal read overhead. |
| [`UintCache.cs`](files/Shared/Tools/UintCache.cs.md) | `Shared/Tools/UintCache.cs` | Specialised time-bounded cache that packs a `uint` value and a tick-based expiry into a single `ulong`, eliminating per-entry object allocation. |
| [`Workarounds.cs`](files/Shared/Tools/Workarounds.cs.md) | `Shared/Tools/Workarounds.cs` | Shim extension methods that paper over missing or broken game/framework APIs, currently providing a null-safe `GetValueOrDefault` for `Dictionary<MyDefinitionId, MyDefinitionBase>`. |

## [Patch Infrastructure](modules/patch-infrastructure.md)

| File | Path | Summary |
| --- | --- | --- |
| [`PatchHelpers.cs`](files/Shared/Patches/PatchHelpers.cs.md) | `Shared/Patches/PatchHelpers.cs` | Central patch engine: verifies the targeted game methods (via `EnsureCode.cs`) then applies the Harmony patches in phases — the `"Early"` category from the preloader bootstrap, the uncategorized ones, then the deferred `"Late"` category — logging each applied patch, plus the per-tick update and configuration hooks for every patch module. |

## [Grid Merge & Paste Patches](modules/merge-and-paste.md)

| File | Path | Summary |
| --- | --- | --- |
| [`MyConveyorLinePatch.cs`](files/Shared/Patches/MergeAndPaste/MyConveyorLinePatch.cs.md) | `Shared/Patches/MergeAndPaste/MyConveyorLinePatch.cs` | Suppresses `MyConveyorLine.UpdateIsWorking` calls for the entire duration of a grid merge, deferring the work until the merge completes. |
| [`MyCubeGridPatchForMergeAndPaste.cs`](files/Shared/Patches/MergeAndPaste/MyCubeGridPatchForMergeAndPaste.cs.md) | `Shared/Patches/MergeAndPaste/MyCubeGridPatchForMergeAndPaste.cs` | Coordinates the merge and paste performance fixes on `MyCubeGrid`: gates conveyor updates during merges via a thread-local depth counter and suppresses all world updates during paste operations. |
| [`MyGroupsPatch.cs`](files/Shared/Patches/MergeAndPaste/MyGroupsPatch.cs.md) | `Shared/Patches/MergeAndPaste/MyGroupsPatch.cs` | Currently disabled (`#if DISABLED`): intended to track when grids are being moved between logical groups so resource-distributor updates can be suppressed during those transitions. |
| [`MyResourceDistributorComponentPatch.cs`](files/Shared/Patches/MergeAndPaste/MyResourceDistributorComponentPatch.cs.md) | `Shared/Patches/MergeAndPaste/MyResourceDistributorComponentPatch.cs` | Currently disabled (`#if DISABLED`): suppresses `MyResourceDistributorComponent.UpdateBeforeSimulation` during grid group changes and defers the update to a worker thread via `MarkForUpdate()`. |

## [Conveyor System Patches](modules/conveyor.md)

| File | Path | Summary |
| --- | --- | --- |
| [`MyAssemblerPatch.cs`](files/Shared/Patches/Conveyor/MyAssemblerPatch.cs.md) | `Shared/Patches/Conveyor/MyAssemblerPatch.cs` | Caches the assemblers reachable from a cooperative-mode assembler, so the master lookup on every production tick no longer walks the whole conveyor network. |
| [`MyCubeBlockPatchForConveyor.cs`](files/Shared/Patches/Conveyor/MyCubeBlockPatchForConveyor.cs.md) | `Shared/Patches/Conveyor/MyCubeBlockPatchForConveyor.cs` | Invalidates the conveyor reachability cache when a conveyor-endpoint block changes its functional state. |
| [`MyCubeGridPatchForConveyor.cs`](files/Shared/Patches/Conveyor/MyCubeGridPatchForConveyor.cs.md) | `Shared/Patches/Conveyor/MyCubeGridPatchForConveyor.cs` | Invalidates or drops the conveyor reachability cache in response to grid lifecycle and topology events. |
| [`MyGridConveyorSystemPatch.cs`](files/Shared/Patches/Conveyor/MyGridConveyorSystemPatch.cs.md) | `Shared/Patches/Conveyor/MyGridConveyorSystemPatch.cs` | Caches conveyor-network reachability results per logical grid group to eliminate redundant pathfinding on large ships and bases. |
| [`MyPathFindingSystemEnumeratorPatch.cs`](files/Shared/Patches/Conveyor/MyPathFindingSystemEnumeratorPatch.cs.md) | `Shared/Patches/Conveyor/MyPathFindingSystemEnumeratorPatch.cs` | Disabled debug-only patch that counted individual graph-traversal steps in `MyPathFindingSystem<IMyConveyorEndpoint>.Enumerator.MoveNext`. |
| [`MyPathFindingSystemPatch.cs`](files/Shared/Patches/Conveyor/MyPathFindingSystemPatch.cs.md) | `Shared/Patches/Conveyor/MyPathFindingSystemPatch.cs` | Disabled debug-only patch that counted `MyPathFindingSystem<IMyConveyorEndpoint>.Reachable` call and failure rates via `ConveyorStat.cs`. |
| [`MyPathfindingDataPatch.cs`](files/Shared/Patches/Conveyor/MyPathfindingDataPatch.cs.md) | `Shared/Patches/Conveyor/MyPathfindingDataPatch.cs` | Disabled experimental patch that replaced `MyPathfindingData.Timestamp` backing storage with a `ThreadLocal<long>` to avoid lock contention. |
| [`MyShipConnectorPatchForConveyor.cs`](files/Shared/Patches/Conveyor/MyShipConnectorPatchForConveyor.cs.md) | `Shared/Patches/Conveyor/MyShipConnectorPatchForConveyor.cs` | Drops the conveyor reachability cache when a ship connector's connection state changes. |
| [`PullItemStats.cs`](files/Shared/Patches/Conveyor/PullItemStats.cs.md) | `Shared/Patches/Conveyor/PullItemStats.cs` | Debug-only statistics helper that counts `PullItem` and `PullItems` calls dispatched through the conveyor system. |

## [Physics Patches](modules/physics.md)

| File | Path | Summary |
| --- | --- | --- |
| [`MyClusterTreePatch.cs`](files/Shared/Patches/Physics/MyClusterTreePatch.cs.md) | `Shared/Patches/Physics/MyClusterTreePatch.cs` | Replaces the O(N×M) nested loop in `MyClusterTree.ReorderClusters` with a set-union approach of lower time complexity. |
| [`MyClusterTreeFastPatch.cs`](files/Shared/Patches/Physics/MyClusterTreeFastPatch.cs.md) | `Shared/Patches/Physics/MyClusterTreeFastPatch.cs` | Prefix on `MyClusterTree.MoveObject` handing fast bodies that leave their cluster to `FastClusterMove`. |
| [`MyCubeGridTeleportFastPatch.cs`](files/Shared/Patches/Physics/MyCubeGridTeleportFastPatch.cs.md) | `Shared/Patches/Physics/MyCubeGridTeleportFastPatch.cs` | Prefix on `MyCubeGrid.Teleport` moving a fast grid group with its physics on, so its moves reach `FastClusterMove`. |
| [`FastClusterMove.cs`](files/Shared/Patches/Physics/FastClusterMove.cs.md) | `Shared/Patches/Physics/FastClusterMove.cs` | Gives a fast body leaving its cluster a cluster of its own instead of rebuilding the clusters around it. |
| [`MyWindowsSystemPatch.cs`](files/Shared/Patches/Physics/MyWindowsSystemPatch.cs.md) | `Shared/Patches/Physics/MyWindowsSystemPatch.cs` | Postfix answering `OptimalHavokThreadCount`, which decides how many worker threads the Havok physics job pool gets. |
| [`PhysicsFixes.cs`](files/Shared/Patches/Physics/PhysicsFixes.cs.md) | `Shared/Patches/Physics/PhysicsFixes.cs` | Shared utility class exposing a helper to reconfigure `MyClusterTree` cluster-size parameters at runtime. |

## [Safe Zone Patches](modules/safe-zone.md)

| File | Path | Summary |
| --- | --- | --- |
| [`MySafeZonePatch.cs`](files/Shared/Patches/SafeZone/MySafeZonePatch.cs.md) | `Shared/Patches/SafeZone/MySafeZonePatch.cs` | Caches `MySafeZone.IsSafe` and `IsActionAllowed` results for ~2 seconds and replaces `IsOutside(BoundingBoxD)` with an allocation-free distance check. |
| [`MySessionComponentSafeZonesPatch.cs`](files/Shared/Patches/SafeZone/MySessionComponentSafeZonesPatch.cs.md) | `Shared/Patches/SafeZone/MySessionComponentSafeZonesPatch.cs` | Caches `MySessionComponentSafeZones.IsActionAllowedForSafezone` results for ~2 seconds, reducing overhead from high-frequency safe-zone action checks. |

## [Keen Overhead Removal](modules/keen-overhead-removal.md)

| File | Path | Summary |
| --- | --- | --- |
| [`GcCollectPatch.cs`](files/Shared/Patches/Bullshit/GcCollectPatch.cs.md) | `Shared/Patches/Bullshit/GcCollectPatch.cs` | Removes explicit `GC.Collect` and `IVRageSystem.CollectGC` call sites from several game methods to eliminate multi-second GC pauses during world load, unload and gameplay. |
| [`MyWindowsSystemPatchForStats.cs`](files/Shared/Patches/Bullshit/MyWindowsSystemPatchForStats.cs.md) | `Shared/Patches/Bullshit/MyWindowsSystemPatchForStats.cs` | Serves `MyWindowsSystem.ProcessPrivateMemory` from a cache refreshed once per second, so the per-frame statistics update stops reading procfs on Linux. |
| [`PerfCountingRewriterPatch.cs`](files/Shared/Patches/Bullshit/PerfCountingRewriterPatch.cs.md) | `Shared/Patches/Bullshit/PerfCountingRewriterPatch.cs` | Disables `VRage.Scripting.Rewriters.PerfCountingRewriter.Rewrite` so mod Roslyn syntax trees are returned unchanged, removing the Mod API call-statistics instrumentation overhead. |

## [Memory Allocation Patches](modules/memory-allocation.md)

| File | Path | Summary |
| --- | --- | --- |
| [`MyDefinitionIdToStringPatch.cs`](files/Shared/Patches/Memory/MyDefinitionIdToStringPatch.cs.md) | `Shared/Patches/Memory/MyDefinitionIdToStringPatch.cs` | Caches `MyDefinitionId.ToString()` results in a two-layer cache to eliminate repeated string allocations from a hot path. |
| [`MyPlayerCollectionPatch.cs`](files/Shared/Patches/Memory/MyPlayerCollectionPatch.cs.md) | `Shared/Patches/Memory/MyPlayerCollectionPatch.cs` | Rate-limits `MyPlayerCollection.SendDirtyBlockLimits` to once every 180 ticks (~3 seconds) to reduce network and CPU overhead from too-frequent block-limit syncs. |
| [`MySandboxGamePatchForVoxelPreload.cs`](files/Shared/Patches/Voxel/MySandboxGamePatchForVoxelPreload.cs.md) | `Shared/Patches/Voxel/MySandboxGamePatchForVoxelPreload.cs` | Marks the window in which `MySandboxGame.PerformPreloading` runs, so the vanilla asteroid voxel storages it would eagerly load on game start can be skipped. |
| [`MyStorageBasePatchForVoxelPreload.cs`](files/Shared/Patches/Voxel/MyStorageBasePatchForVoxelPreload.cs.md) | `Shared/Patches/Voxel/MyStorageBasePatchForVoxelPreload.cs` | Drops the voxel storage loads the startup preload asks for, and only those, by returning `null` from `MyStorageBase.LoadFromFile`. |
| [`MyStorageExtensionsPatch.cs`](files/Shared/Patches/Voxel/MyStorageExtensionsPatch.cs.md) | `Shared/Patches/Voxel/MyStorageExtensionsPatch.cs` | Eliminates per-call `MyStorageData` allocations in `IMyStorageExtensions.GetMaterialAt` by maintaining a fixed-size pool of reusable storage objects. |

## [World Loading Patches](modules/world-loading.md)

| File | Path | Summary |
| --- | --- | --- |
| [`MyDefinitionManagerPatch.cs`](files/Shared/Patches/DefinitionManager/MyDefinitionManagerPatch.cs.md) | `Shared/Patches/DefinitionManager/MyDefinitionManagerPatch.cs` | Eliminates redundant double-lookup and log flooding in `MyDefinitionManager.GetBlueprintDefinition` via a transpiler that replaces the ContainsKey+indexer pattern with a single `GetValueOrDefault` call. |
| [`ImageLoader.cs`](files/Shared/Patches/Image/ImageLoader.cs.md) | `Shared/Patches/Image/ImageLoader.cs` | Decodes an image through the bundled ImageSharp and, in debug builds, logs size, time and a hash of the decoded pixels for both this and the game's decoder. |
| [`ImageSharpRuntime.cs`](files/Shared/Patches/Image/ImageSharpRuntime.cs.md) | `Shared/Patches/Image/ImageSharpRuntime.cs` | Loads a renamed copy of the shipped ImageSharp 2.1.13 beside the game's own 2019 beta and decodes images through reflection with the same pixel format selection as `MyImage.Load`. |
| [`MyImagePatch.cs`](files/Shared/Patches/Image/MyImagePatch.cs.md) | `Shared/Patches/Image/MyImagePatch.cs` | Prefix on `MyImage.Load` that routes image decoding to the bundled ImageSharp, falling back to the game's decoder on any failure. |
| [`CompilationWorkers.cs`](files/Shared/Patches/ScriptCompiler/CompilationWorkers.cs.md) | `Shared/Patches/ScriptCompiler/CompilationWorkers.cs` | Queues mod and programmable-block compilations on the same set of workers. |
| [`EditorCompilation.cs`](files/Shared/Patches/ScriptCompiler/EditorCompilation.cs.md) | `Shared/Patches/ScriptCompiler/EditorCompilation.cs` | Checks programmable-block editor code through the shared worker queue. |
| [`ModCompilation.cs`](files/Shared/Patches/ScriptCompiler/ModCompilation.cs.md) | `Shared/Patches/ScriptCompiler/ModCompilation.cs` | Batches mod compilation at world startup and registers completed assemblies in discovery order. |
| [`MyScriptCompilerPatch.cs`](files/Shared/Patches/ScriptCompiler/MyScriptCompilerPatch.cs.md) | `Shared/Patches/ScriptCompiler/MyScriptCompilerPatch.cs` | Caches compiled mod and in-game script assemblies to disk, short-circuiting the Roslyn compilation step on subsequent world loads. |
| [`ProgrammableBlockCompilation.cs`](files/Shared/Patches/ScriptCompiler/ProgrammableBlockCompilation.cs.md) | `Shared/Patches/ScriptCompiler/ProgrammableBlockCompilation.cs` | Submits live programmable-block compiles without waiting on the simulation thread. |
| [`XmlSerializationReaderPatch.cs`](files/Shared/Patches/Serialization/XmlSerializationReaderPatch.cs.md) | `Shared/Patches/Serialization/XmlSerializationReaderPatch.cs` | Reuses the name IDs of the game's generated XML readers per name table instead of rebuilding them for every polymorphic element. |

## [Simulation & Block Patches](modules/simulation-and-blocks.md)

| File | Path | Summary |
| --- | --- | --- |
| [`MyLcdSurfaceComponentPatch.cs`](files/ServerPlugin/Patches/TextPanel/MyLcdSurfaceComponentPatch.cs.md) | `ServerPlugin/Patches/TextPanel/MyLcdSurfaceComponentPatch.cs` | Suppresses `MyLcdSurfaceComponent.UpdateVisibility` on dedicated servers, where LCD surface visibility updates have no effect. Lives in the server plugin only. |
| [`MyWheelPatch.cs`](files/ServerPlugin/Patches/Wheel/MyWheelPatch.cs.md) | `ServerPlugin/Patches/Wheel/MyWheelPatch.cs` | Suppresses wheel-trail generation on dedicated servers by short-circuiting `MyWheel.CheckTrail` when `Sync.IsDedicated` is true. Lives in the server plugin only. |
| [`MyCubeBlockPatch.cs`](files/Shared/Patches/Block/MyCubeBlockPatch.cs.md) | `Shared/Patches/Block/MyCubeBlockPatch.cs` | Caches the result of `MyCubeBlock.GetUserRelationToOwner` per entity/identity pair to avoid repeated ownership lookups (file is currently compiled out via `#if UNTESTED`). |
| [`MyTerminalBlockPatch.cs`](files/Shared/Patches/Block/MyTerminalBlockPatch.cs.md) | `Shared/Patches/Block/MyTerminalBlockPatch.cs` | Caches the result of `MyTerminalBlock.HasPlayerAccessReason` per entity/identity pair to avoid repeated terminal-access checks (file is currently compiled out via `#if UNTESTED`). |
| [`MyCharacterPatch.cs`](files/Shared/Patches/Character/MyCharacterPatch.cs.md) | `Shared/Patches/Character/MyCharacterPatch.cs` | Disables server-side character footprint rendering and body-contact audio by short-circuiting the relevant branches in `MyCharacter.RigidBody_ContactPointCallback` on dedicated servers. |
| [`MyShipConnectorPatch.cs`](files/Shared/Patches/Connector/MyShipConnectorPatch.cs.md) | `Shared/Patches/Connector/MyShipConnectorPatch.cs` | Fixes a connector state-synchronisation bug by replacing `UpdateConnectionState` with a patched version that avoids redundant re-initialization and stale state on the server (file is currently compiled out via `#if UNTESTED`). |
| [`MyEntityPatchForProjection.cs`](files/Shared/Patches/Projection/MyEntityPatchForProjection.cs.md) | `Shared/Patches/Projection/MyEntityPatchForProjection.cs` | Disables functional blocks on physics-less preview (projected) grids the moment they are added to the scene, preventing wasteful updates and projection-era bugs such as projected welders welding in creative mode. |
| [`MySolarGameLogicComponentPatch.cs`](files/Shared/Patches/SolarPanel/MySolarGameLogicComponentPatch.cs.md) | `Shared/Patches/SolarPanel/MySolarGameLogicComponentPatch.cs` | Drops changes of a solar panel's `MaxOutput` smaller than a configurable threshold, so the grid's power network recomputes its distribution far less often. |
| [`MyGridTargetingPatch.cs`](files/Shared/Patches/TargetingSystem/MyGridTargetingPatch.cs.md) | `Shared/Patches/TargetingSystem/MyGridTargetingPatch.cs` | Makes the per-frame refresh of a turret grid's target groups linear in the number of grids in range instead of quadratic. |
| [`MyGridTerminalSystemPatch.cs`](files/Shared/Patches/TerminalSystem/MyGridTerminalSystemPatch.cs.md) | `Shared/Patches/TerminalSystem/MyGridTerminalSystemPatch.cs` | Skips the per-run refresh of `IsAccessibleForProgrammableBlock` on every terminal block when the owner, the blocks and their ownership have not changed since the last run. |
| [`MyToolbarItemTerminalGroupPatch.cs`](files/Shared/Patches/Toolbar/MyToolbarItemTerminalGroupPatch.cs.md) | `Shared/Patches/Toolbar/MyToolbarItemTerminalGroupPatch.cs` | Caches the terminal actions collected for a block group on a cockpit toolbar, so the per-frame toolbar refresh stops walking every block of the group. |
| [`MyWindTurbinePatch.cs`](files/Shared/Patches/WindTurbine/MyWindTurbinePatch.cs.md) | `Shared/Patches/WindTurbine/MyWindTurbinePatch.cs` | Caches the result of the `MyWindTurbine.IsInAtmosphere` property getter per turbine entity for approximately 30 seconds to avoid repeated atmosphere checks. |

## [Tests](modules/tests.md)

| File | Path | Summary |
| --- | --- | --- |
| [`CompilationQueueTest.cs`](files/Tests/Shared/Tools/CompilationQueueTest.cs.md) | `Tests/Shared/Tools/CompilationQueueTest.cs` | Exercises the shared worker limit, fault and cancellation handling, and session shutdown. |
| [`FastClusterMoveTest.cs`](files/Tests/Shared/Patches/FastClusterMoveTest.cs.md) | `Tests/Shared/Patches/FastClusterMoveTest.cs` | Flies a fast body out of and into a crowd on the game's own `MyClusterTree`, with and without the fix. |
| [`PerformanceStorageTest.cs`](files/Tests/Shared/Tools/PerformanceStorageTest.cs.md) | `Tests/Shared/Tools/PerformanceStorageTest.cs` | Verifies cache paths and legacy migration in isolated filesystem fixtures. |
| [`RateLimiterTest.cs`](files/Tests/Shared/Tools/RateLimiterTest.cs.md) | `Tests/Shared/Tools/RateLimiterTest.cs` | xUnit test verifying the core quota-and-reset behaviour of `RateLimiter.cs`. |

