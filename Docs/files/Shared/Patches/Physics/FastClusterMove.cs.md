# `Shared/Patches/Physics/FastClusterMove.cs`

*Gives a fast body that leaves its Havok cluster a cluster of its own, instead of the game's `ReorderClusters` rebuilding every cluster around it.*

|  |  |
| --- | --- |
| **Module** | [Physics Patches](../../../../modules/physics.md) |
| **Source** | [`FastClusterMove.cs`](../../../../../Shared/Patches/Physics/FastClusterMove.cs) |
| **Kind** | Internal static class |
| **Role** | Performance fix logic, game-free |

## Purpose

`MyClusterTree.MoveObject` reorders whenever a body's box leaves its cluster's box. The reorder removes every body within 10 km from its Havok world and adds it to a new one, awake, and splits the moving body off only about 20 km out. A ship at 10 km/s leaves its cluster about once a second, so a departure from a crowded place rebuilds the crowd two or three times.

`TryMove` takes such a move instead: the fast body and the fast bodies overlapping its old or new box leave their cluster and go into a new one of `IdealClusterSize` around them. The old cluster keeps its other bodies. For a grid teleport, the prefix first queries the worlds and static objects along the swept group bounds. Ordinary movement under physics can still pass through bodies in other worlds. When the body of a solo cluster slows down, the cluster is merged by the game's `ReorderClusters` if it overlaps other clusters or static bodies (static bodies are in one Havok world only, so a solo cluster never has them); otherwise it stays as a lone cluster.

"Fast" is the tick detector of the cluster plugin (`FastMotionTracker.Step`), fed by the moves the game reports: speed is the distance between two reported positions over the game frames between them, never the physics velocity. A body enters after `TickSteps` (3) steps in a row faster than the threshold plus `EnterMarginFraction` (1%), and leaves after 3 steps slower than `ExitFraction` (80%) of it. The threshold is the `FastClusterMoveSpeed` option, 1000 m/s by default: the cluster plugin's threshold (sync distance / 3 s) at the default 3000 m sync distance.

## Key members

| Member | Kind | Description |
| --- | --- | --- |
| `TryMove` | Static method | Called before `MoveObject`. `true`: handled (solo cluster made, or merged back); `false`: the game's code runs. Takes the game frame and the threshold, so tests drive it without a session. |
| `Step` | Static method | Measures motion from the first position reported for each game frame. |
| `IsTeleportPathClear` | Static method | Checks whether the group can move together and whether its next hop crosses a foreign body. |
| `Reset` | Static method | Forgets all state, for a new tree (tests). |
| `Moves` / `Carried` / `LeftInPlace` / `Merges` | Counters | Solo moves, bodies they carried, bodies left in place, merges back. |

## References

- [`MyClusterTreeFastPatch.cs`](MyClusterTreeFastPatch.cs.md)
- [`FastClusterMoveTest.cs`](../../../Tests/Shared/Patches/FastClusterMoveTest.cs.md)

---

*[Handbook](../../../../TOC.md) · [Module: Physics Patches](../../../../modules/physics.md) · [Index](../../../../Index.md)*
