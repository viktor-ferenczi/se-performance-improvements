# `Shared/Patches/Physics/FastClusterMove.cs`

*Gives a body faster than 1010 m/s that leaves its Havok cluster a cluster of its own, instead of the game's `ReorderClusters` rebuilding every cluster around it.*

|  |  |
| --- | --- |
| **Module** | [Physics Patches](../../../../modules/physics.md) |
| **Source** | [`FastClusterMove.cs`](../../../../../Shared/Patches/Physics/FastClusterMove.cs) (250 lines) |
| **Kind** | Internal static class |
| **Role** | Performance fix logic, game-free |

## Purpose

`MyClusterTree.MoveObject` reorders whenever a body's box leaves its cluster's box. The reorder removes every body within 10 km from its Havok world and adds it to a new one, awake, and splits the moving body off only about 20 km out. A ship at 10 km/s leaves its cluster about once a second, so a departure from a crowded place rebuilds the crowd two or three times.

`TryMove` takes such a move instead: the fast body and the bodies overlapping its old or new box leave their cluster and go into a new one of `IdealClusterSize` around them. The old cluster keeps its other bodies. If any cluster the new box would overlap lies ahead of the body (its path enters the box, or it is inside the box and moving towards its center), `TryMove` declines and the game reorders as before, so the body joins that cluster and collides with what is there.

Static bodies (asteroid voxels, planet tree sectors) are not added to the solo cluster: a static body can be in only one Havok world, which the game's reorder picks. A static body whose box, grown by the ship's half size plus 100 m, contains the ship or lies on its path counts like a cluster ahead.

A solo cluster that overlaps other clusters or static bodies is watched on every move of its body: once the body has been slower than 1010 m/s for 60 frames, or heads into one of the overlapped clusters, the game's `ReorderClusters` merges them. Bodies in different clusters don't collide, so a slowed ship must not stay apart from what it is in.

## Key members

| Member | Kind | Description |
| --- | --- | --- |
| `TryMove` | Static method | Called before `MoveObject`. `true`: the move was handled (solo cluster made or merged back); `false`: the game's code runs. Takes the game frame as an argument, so tests drive it without a session. |
| `StaticMargin` | Constant | 100 m added to the ship's half size around a static body's box. |
| `MinSpeed` | Constant | 1010 m/s, above the common 1000 m/s speed caps. Speed is the larger of the reported velocity and the step since the last move. |
| `SoloClusters` | Dictionary | Solo clusters still watched, with the last frame their body was fast. |
| `Moves` / `Carried` / `LeftInPlace` / `Merges` | Counters | Solo moves, bodies they carried, bodies left in place, merges back. |

## References

- [`MyClusterTreeFastPatch.cs`](MyClusterTreeFastPatch.cs.md)
- [`FastClusterMoveTest.cs`](../../../Tests/Shared/Patches/FastClusterMoveTest.cs.md)

---

*[Handbook](../../../../TOC.md) · [Module: Physics Patches](../../../../modules/physics.md) · [Index](../../../../Index.md)*
