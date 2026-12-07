# `Tests/Shared/Patches/FastClusterMoveTest.cs`

*xUnit tests flying a fast body out of and into a crowd on the game's own `MyClusterTree`, with and without [`FastClusterMove.cs`](../../../Shared/Patches/Physics/FastClusterMove.cs.md).*

|  |  |
| --- | --- |
| **Module** | [Tests](../../../../modules/tests.md) |
| **Source** | [`FastClusterMoveTest.cs`](../../../../../Tests/Shared/Patches/FastClusterMoveTest.cs) (239 lines) |
| **Kind** | xUnit test class |
| **Role** | Unit test |

## Purpose

Built only where the game is installed (`GAME_BIN64`): it links `FastClusterMove.cs` with a publicized `VRage.Math`. A private tree holds a crowd of 60 bodies within 15 km and a ship with a subpart body; activation handlers count how often each body is re-added (woken).

- The game alone re-adds crowd bodies as the ship leaves at 10 km/s (the known positive).
- With the fix, a departure and a pass straight through the crowd leave it untouched, and the subpart rides with the ship.
- A ship that stops in the crowd, turns back slowly, or stops next to an asteroid is merged with them within a few frames.
- A body held at 1009 m/s and a single 50 km teleport are not fast.

---

*[Handbook](../../../../TOC.md) · [Module: Tests](../../../../modules/tests.md) · [Index](../../../../Index.md)*
