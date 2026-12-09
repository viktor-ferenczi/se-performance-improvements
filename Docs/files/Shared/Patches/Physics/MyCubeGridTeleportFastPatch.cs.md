# `Shared/Patches/Physics/MyCubeGridTeleportFastPatch.cs`

*Prefix on `MyCubeGrid.Teleport` that moves a fast grid group with its physics on, so the move reaches [`FastClusterMove.cs`](FastClusterMove.cs.md).*

|  |  |
| --- | --- |
| **Module** | [Physics Patches](../../../../modules/physics.md) |
| **Source** | [`MyCubeGridTeleportFastPatch.cs`](../../../../../Shared/Patches/Physics/MyCubeGridTeleportFastPatch.cs) |
| **Kind** | Static Harmony patch class |
| **Role** | Performance patch |

## Purpose

The game's `Teleport` turns the physics of the grid group off and on, so the bodies leave the cluster tree and are added back; `EnsureClusterSpace` and `AddObject` then rebuild the clusters around them without any `MoveObject`. Trade Lanes teleports a ship every frame of a ride (SE-2521). The prefix steps every grid of the group in `FastClusterMove`'s detector, by entity id. Once the teleported grid reads fast, it calls `OnTeleport` on the blocks and moves each grid with `SetWorldMatrix` (physics on), which reports a `MoveObject` to [`MyClusterTreeFastPatch.cs`](MyClusterTreeFastPatch.cs.md). A grid that is not fast, a group with physics off or a static grid, and a group with a constraint to an entity outside it are left to the game. The game also handles occupied sweeps, hops at least as large as a cluster along an axis, groups whose bodies cannot move together, and destinations it can reach without reordering another occupied world. Gated by `FixFastClusterMoves`, like `MyClusterTreeFastPatch`.

## Patch targets

| Target | Patch | Effect |
| --- | --- | --- |
| `MyCubeGrid.Teleport` | Prefix | Fast grid groups move with physics on; the game's code otherwise. |

## References

- [`FastClusterMove.cs`](FastClusterMove.cs.md)
- [`MyClusterTreeFastPatch.cs`](MyClusterTreeFastPatch.cs.md)

---

*[Handbook](../../../../TOC.md) · [Module: Physics Patches](../../../../modules/physics.md) · [Index](../../../../Index.md)*
