# `Shared/Patches/Conveyor/MyConveyorLinePatchForConveyor.cs`

*Clears the conveyor reachability cache when a line stops working because a tube or endpoint broke.*

|  |  |
| --- | --- |
| **Module** | [Conveyor System Patches](../../../../modules/conveyor.md) |
| **Source** | [`MyConveyorLinePatchForConveyor.cs`](../../../../../Shared/Patches/Conveyor/MyConveyorLinePatchForConveyor.cs) (43 lines) |
| **Kind** | Static Harmony patch class |
| **Role** | Performance patch — cache invalidation |

## Purpose

`MyConveyorLine.UpdateIsWorking` flags the network for recomputation only when a line loses or gets power. A line that stops because a tube or an endpoint was damaged, ground down or removed changes silently. Without this patch the cache kept answering "connected" until the ownership update that follows every such change, later in the same tick. For an endpoint the line is cut one tick after the damage, when the clear at the time of the damage is already outdated.

## Key members

| Member | Kind | Description |
| --- | --- | --- |
| `UpdateIsWorkingPrefix` | Harmony Prefix on `UpdateIsWorking` | Remembers whether the line worked. |
| `UpdateIsWorkingPostfix` | Harmony Postfix on `UpdateIsWorking` | Calls `InvalidateCache` if the line worked and is no longer functional. |

## Patch targets

| Target | Patch | Effect |
| --- | --- | --- |
| `MyConveyorLine.UpdateIsWorking` | Prefix, Postfix | Clears the cache of the grid group when a line is cut. |

## References

- [`MyGridConveyorSystemPatch.cs`](MyGridConveyorSystemPatch.cs.md) — cache owner; `InvalidateCache` is called here
- [`MyCubeBlockPatchForConveyor.cs`](MyCubeBlockPatchForConveyor.cs.md) — clears the cache at the time of the damage
- [conveyor](../../../../modules/conveyor.md) — module overview

---

*[Handbook](../../../../TOC.md) · [Module: Conveyor System Patches](../../../../modules/conveyor.md) · [Index](../../../../Index.md)*
