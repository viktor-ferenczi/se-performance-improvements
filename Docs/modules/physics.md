# Physics Patches

Havok and physics-engine optimizations: a configurable Havok thread count, a faster `RigidBody` getter and a better-complexity cluster reordering algorithm.

The physics module addresses two distinct but related bottlenecks in the Havok-based physics engine used by Space Engineers.

The game thread helps the Havok workers process physics jobs. [MyWindowsSystemPatch.cs](../files/Shared/Patches/Physics/MyWindowsSystemPatch.cs.md) sets the worker count. Auto requests two workers per cluster node. On clients and standalone servers it reserves one physical core for the game thread and caps the pool at six. Manual sets an explicit count and Game keeps the engine's settings.

On regular nodes, [HavokAffinity.cs](../../ServerPlugin/Physics/HavokAffinity.cs) assigns the game thread and workers after startup. The game thread stays pinned across frames. The [PB worker pool](../../Shared/Tools/WorkerPool.cs) reuses the Havok cores after physics completes. [HavokPlacement.cs](../../ServerPlugin/Physics/HavokPlacement.cs) selects distinct cores using the topology from [LinuxCpu.cs](../../ServerPlugin/Physics/LinuxCpu.cs) or [WindowsCpu.cs](../../ServerPlugin/Physics/WindowsCpu.cs). See [configuration and fallback behavior](../PerformanceFixes.md#configurable-havok-physics-thread-count).

The second is a quadratic-time algorithm inside `MyClusterTree.ReorderClusters` that matches physics object data to clusters via an O(N×M) nested loop. [`MyClusterTreePatch.cs`](../files/Shared/Patches/Physics/MyClusterTreePatch.cs.md) replaces this with an O(N+M) set-union pass, reducing load time and mid-game lag when many grids are moving.

[`PhysicsClusterSettings.cs`](../files/Shared/Patches/Physics/PhysicsClusterSettings.cs.md) applies the physics cluster padding from the local configuration or the current multiplayer server.

## Files

| File | Summary |
| --- | --- |
| [`MyClusterTreePatch.cs`](../files/Shared/Patches/Physics/MyClusterTreePatch.cs.md) | Transpiler replacing the O(N×M) nested loop in `ReorderClusters` with an O(N+M) set-union algorithm. |
| [`MyWindowsSystemPatch.cs`](../files/Shared/Patches/Physics/MyWindowsSystemPatch.cs.md) | Postfix answering `OptimalHavokThreadCount`, which decides how many worker threads the Havok job pool gets. |
| [`PhysicsClusterSettings.cs`](../files/Shared/Patches/Physics/PhysicsClusterSettings.cs.md) | Applies the selected padding and handles the multiplayer override. |
| [`ClusterSplitPatch.cs`](../../ServerPlugin/Patches/ClusterSplitPatch.cs) | Checks both remaining axes when the longest axis has no cut. Server only. |

## How it fits together

The shared cluster tree patch uses `Configure()` to read `Config.FixPhysics` before Harmony applies it at startup. [`MyWindowsSystemPatch.cs`](../files/Shared/Patches/Physics/MyWindowsSystemPatch.cs.md) does not depend on `FixPhysics`: it resolves the thread count from `Config.HavokThreadCountMode` and `Config.HavokThreadCount` instead, and writes it back into `Config.HavokThreadCount` so the configuration always shows the count the game is going to get. The range and the automatic value live in `HavokThreads` next to the configuration, not in the patch, so a config object can use them in its defaults without touching `Common` while it is being constructed.

[`MyClusterTreePatch.cs`](../files/Shared/Patches/Physics/MyClusterTreePatch.cs.md) is the most architecturally complex: its transpiler rewrites a non-trivial IL sequence and delegates the replacement logic to `OptimizedImplementation`, which uses a per-thread `HashSet<ulong>` (`CollidedObjectKeysPool`) from a `ThreadLocal` pool. This avoids allocations on the hot path while remaining thread-safe.

[`PhysicsClusterSettings.cs`](../files/Shared/Patches/Physics/PhysicsClusterSettings.cs.md) sets the game’s ideal cluster size to twice the configured padding and keeps the stock border and split ratios. It reads the saved setting locally and holds the multiplayer override in memory.

The server checks `TryOtherClusterAxes` at startup, independently of `FixPhysics`. It defaults off.
When the game finds no cut on the longest axis, the patch ranks gaps on both remaining axes by
the number of dynamic bodies on the smaller side. Wider gaps win ties. Planet collision tiles
count as dynamic bodies, so a balanced body count need not balance the work on Havok threads.

A new cut needs half the configured padding plus 100 m of clear space **between the padded boxes**.
At 500 m padding that leaves 350 m free. The extra margin reduces splitting near the merge
threshold. It never delays a merge. Every static body in the original bounds must intersect
exactly one side. The two sides must keep hierarchies, physical groups and constraints intact.
The patch skips retry passes with reduced padding and rejects cuts that would expose another
unchecked longest-axis split. See the [regression probe](../../Tools/README.md#clustersplit).

The `[EnsureCode]` attribute on each transpiler guards against game updates silently breaking the IL rewrite — if the target method's hash changes, the patch is skipped and a warning is logged rather than corrupting physics state. See [`EnsureCode.cs`](../files/Shared/Tools/EnsureCode.cs.md) and [`TranspilerHelpers.cs`](../files/Shared/Tools/TranspilerHelpers.cs.md) for the shared infrastructure.

---

*[Handbook TOC](../TOC.md) · [Index](../Index.md)*
