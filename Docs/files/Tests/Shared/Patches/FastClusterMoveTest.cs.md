# `Tests/Shared/Patches/FastClusterMoveTest.cs`

*xUnit tests flying a fast body out of and into a crowd on the game's own `MyClusterTree`, with and without [`FastClusterMove.cs`](../../../Shared/Patches/Physics/FastClusterMove.cs.md).*

|  |  |
| --- | --- |
| **Module** | [Tests](../../../../modules/tests.md) |
| **Source** | [`FastClusterMoveTest.cs`](../../../../../Tests/Shared/Patches/FastClusterMoveTest.cs) (218 lines) |
| **Kind** | xUnit test class |
| **Role** | Unit test |

## Purpose

Built only where the game is installed (`GAME_BIN64`): it links `FastClusterMove.cs` with a publicized `VRage.Math`. A private tree holds a crowd of 60 bodies within 15 km and a ship with a subpart body; activation handlers count how often each body is re-added (woken).

- The game alone re-adds crowd bodies as the ship leaves at 10 km/s (the known positive).
- With the fix, a departure leaves the crowd untouched and the subpart rides with the ship.
- An arrival, and a ship that turns back at walking speed, end in the crowd's cluster.
- A static asteroid on the path ends up in the ship's cluster; one off to the side does not stop the solo cluster.
- A slow body is left to the game.

---

*[Handbook](../../../../TOC.md) · [Module: Tests](../../../../modules/tests.md) · [Index](../../../../Index.md)*
