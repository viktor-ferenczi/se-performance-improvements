# `Shared/Patches/Physics/MyClusterTreeFastPatch.cs`

*Prefix on `MyClusterTree.MoveObject` that hands fast bodies leaving their cluster to [`FastClusterMove.cs`](FastClusterMove.cs.md).*

|  |  |
| --- | --- |
| **Module** | [Physics Patches](../../../../modules/physics.md) |
| **Source** | [`MyClusterTreeFastPatch.cs`](../../../../../Shared/Patches/Physics/MyClusterTreeFastPatch.cs) (49 lines) |
| **Kind** | Static Harmony patch class |
| **Role** | Performance patch |

## Purpose

Gated by `Config.FixFastClusterMoves` (on by default on the client, off on the server: a fast ship collides with nothing outside its own cluster), read in `Configure()`, so it can be switched during the game. When `FastClusterMove.TryMove` handles a move the game's `MoveObject` is skipped. A move that leaves other bodies in place logs one line with the position and the number of bodies the game would have rebuilt.

## Patch targets

| Target | Patch | Effect |
| --- | --- | --- |
| `MyClusterTree.MoveObject` | Prefix | Solo cluster for a fast body leaving its cluster; the game's code otherwise. |

## References

- [`FastClusterMove.cs`](FastClusterMove.cs.md)
- [`MyClusterTreePatch.cs`](MyClusterTreePatch.cs.md)

---

*[Handbook](../../../../TOC.md) · [Module: Physics Patches](../../../../modules/physics.md) · [Index](../../../../Index.md)*
