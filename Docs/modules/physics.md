# Physics Patches

Havok and physics-engine optimizations: a configurable Havok thread count, a faster `RigidBody` getter and a better-complexity cluster reordering algorithm.

The physics module addresses two distinct but related bottlenecks in the Havok-based physics engine used by Space Engineers.

The first is the size of the Havok job thread pool. `MyPhysics.LoadData` takes it from `MyVRage.Platform.System.OptimalHavokThreadCount`, which the game answers with a hard `null`, so Havok sizes the pool from the machine on its own terms. [`MyWindowsSystemPatch.cs`](../files/Shared/Patches/Physics/MyWindowsSystemPatch.cs.md) answers that property instead: either automatically (`physicalCores - 1`; the default on both the client and the server) or with the number the operator configured. In the `Game` mode it answers nothing and the game's own sizing stands. It replaced a transpiler on `MyPhysics.LoadData` which wrote an `int` into a `Nullable<int>` local — invalid IL, disabled on .NET Core because it corrupted memory during world load.

The second is a quadratic-time algorithm inside `MyClusterTree.ReorderClusters` that matches physics object data to clusters via an O(N×M) nested loop. [`MyClusterTreePatch.cs`](../files/Shared/Patches/Physics/MyClusterTreePatch.cs.md) replaces this with an O(N+M) set-union pass, reducing load time and mid-game lag when many grids are moving.

[`PhysicsClusterSettings.cs`](../files/Shared/Patches/Physics/PhysicsClusterSettings.cs.md) applies the physics cluster padding from the local configuration or the current multiplayer server.

## Files

| File | Summary |
| --- | --- |
| [`MyClusterTreePatch.cs`](../files/Shared/Patches/Physics/MyClusterTreePatch.cs.md) | Transpiler replacing the O(N×M) nested loop in `ReorderClusters` with an O(N+M) set-union algorithm. |
| [`MyWindowsSystemPatch.cs`](../files/Shared/Patches/Physics/MyWindowsSystemPatch.cs.md) | Postfix answering `OptimalHavokThreadCount`, which decides how many worker threads the Havok job pool gets. |
| [`PhysicsClusterSettings.cs`](../files/Shared/Patches/Physics/PhysicsClusterSettings.cs.md) | Applies the selected padding and handles the multiplayer override. |

## How it fits together

All patch classes have a static `Configure()` method called by the plugin on startup and config change. The cluster tree patch sets an `enabled` flag from `Config.FixPhysics` there. [`MyWindowsSystemPatch.cs`](../files/Shared/Patches/Physics/MyWindowsSystemPatch.cs.md) does not depend on `FixPhysics`: it resolves the thread count from `Config.HavokThreadCountMode` and `Config.HavokThreadCount` instead, and writes it back into `Config.HavokThreadCount` so the configuration always shows the count the game is going to get. The range and the automatic value live in `HavokThreads` next to the configuration, not in the patch, so a config object can use them in its defaults without touching `Common` while it is being constructed.

[`MyClusterTreePatch.cs`](../files/Shared/Patches/Physics/MyClusterTreePatch.cs.md) is the most architecturally complex: its transpiler rewrites a non-trivial IL sequence and delegates the replacement logic to `OptimizedImplementation`, which uses a per-thread `HashSet<ulong>` (`CollidedObjectKeysPool`) from a `ThreadLocal` pool. This avoids allocations on the hot path while remaining thread-safe.

[`PhysicsClusterSettings.cs`](../files/Shared/Patches/Physics/PhysicsClusterSettings.cs.md) sets the game’s ideal cluster size to twice the configured padding and keeps the stock border and split ratios. It reads the saved setting locally and holds the multiplayer override in memory.

The `[EnsureCode]` attribute on each transpiler guards against game updates silently breaking the IL rewrite — if the target method's hash changes, the patch is skipped and a warning is logged rather than corrupting physics state. See [`EnsureCode.cs`](../files/Shared/Tools/EnsureCode.cs.md) and [`TranspilerHelpers.cs`](../files/Shared/Tools/TranspilerHelpers.cs.md) for the shared infrastructure.

---

*[Handbook TOC](../TOC.md) · [Index](../Index.md)*
