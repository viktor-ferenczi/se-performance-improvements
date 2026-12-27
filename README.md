# Performance Improvements for Space Engineers

Various performance improvements to let the game and the server run smoother.
Each fix can be toggled individually, so you can tune the plugin to your world and hardware.

For support please join the [Pulsar Discord](https://discord.gg/z8ZczP2YZY).

Please consider supporting my work on [Patreon](https://www.patreon.com/semods) or one time via [PayPal](https://www.paypal.com/paypalme/vferenczi/).

*Thank you and enjoy!*

## Features

- Optimized grid operations (less redundant calculations)
- Optimized world loading (compilation cache)
- Improved algorithms (simulation, data structures)
- Less memory allocation (lower GC pressure)

<details>
<summary>Details</summary>

See [Docs/PerformanceFixes.md](Docs/PerformanceFixes.md) for the detailed technical description of
each fix and the related Keen support tickets, and the [Developer Handbook](Docs/TOC.md) for how
the code that implements them is organized.

**Grid operations**
- Faster grid merge and paste (skips redundant conveyor/world updates)
- Less lag on connector lock/unlock and rotor attach/detach (optimized grid group changes)

**World loading**
- Cache compiled mods and in-game (PB) scripts
- Decode planet maps and PNG textures with a newer ImageSharp
- Skip the preloading of the vanilla asteroid voxels on game start
- Parse worlds, blueprints and definitions from XML several times faster
- Fix the hash codes of the renderer's mesh lookups, which shortens the freeze at the end of loading planets with extreme voxel quality and the pauses while flying over them (client only)
- Compile game methods on a worker thread while the world loads, instead of on the game thread at the first spawn, save or fight (the list of methods is learned while playing on .NET; on .NET Framework only the serializers are warmed up)
- Compile the code of blocks new to the world on a worker thread while a grid streams in, is pasted, spawned or moved in from another server, before it goes live
- Build pasted and spawned grids on a thread of their own while the game goes on, instead of stopping the game until a large grid is built (a 10k-block station: 440-510 ms frame down to about 45 ms on a server; on by default on clients, off by default on servers; needs a restart)
- Eliminate long pauses from explicit `GC.Collect` calls
- Disable Mod API call statistics overhead

**Simulation & CPU**
- Read the process memory statistic once per second instead of every frame
- Cache safe zone checks (`IsSafe`, `IsActionAllowed`, optimized `IsOutside`), and let safe zones check the entities inside them without looking each one up every tick
- Skip the sound emitter updates of blocks on dedicated servers, which play no sound
- Cache wind turbine atmosphere checks
- Skip the landing gear and magnetic plate lock search while nothing they could lock to is near them (server, offline games and hosted multiplayer games)
- Fewer solar panel output updates: changes of a panel's output below a threshold are not passed on to the power network
- Skip the thruster flame damage check's physics query while nothing it could damage is in the flame (server, offline games and hosted multiplayer games)
- Cache conveyor network reachability lookups and the cooperative assembler master lookup
- Conveyor searches on several threads at once (the game's own, and mods scanning in parallel) no longer wait for each other on every conveyor port they pass
- Cache the toolbar actions of large block groups while seated
- Inventory changes recompute the grid mass of only the blocks whose inventory changed
- Physics optimizations (configurable Havok thread count, faster cluster reordering)
- Cluster nodes default to two physics workers. On multi-cache hosts, `PinHavokThreads` keeps the game thread and physics workers on separate cores sharing a cache. Parallel programmable block workers reuse those physics cores after simulation. Disable it if you manage affinity yourself. Restart the server after changing it.
- Reduce frequent memory allocations (`MyDefinitionId.ToString`, voxel material lookups, landing gear searches, inventory transfers, replication, block name search, HUD markers)
- Linear instead of quadratic refresh of turret target groups
- Refresh radio antennas' broadcaster and receiver sets only when something in range changed

- Sending an edited planet to a player compresses the planet in the background, for a much shorter freeze (hosted multiplayer games; dedicated servers have it off by default, `FixVoxelStream`)
- Players arriving at a large base: the server no longer keeps going over the state of the blocks they are still loading (dedicated servers and hosted multiplayer games)
- Less frequent sync of block counts and block access rights; PB access to blocks refreshed only when something changed
- Optional per-thread PB instruction counter (groundwork for running scripts on a worker thread) and configurable hard and soft PB run time limits
- Optional PB time quota per player: turns off a player's most expensive PBs when all their PBs together run too long in a frame (needs the per-thread PB instruction counter)
- Optional PB time budget per frame: scheduled PB runs over it wait for later frames, the longest waiting first
- Disable server-side character footprints and wheel trail tracking
- Put stationary, supported grid groups to sleep on dedicated servers. Enable **Sleep supported grids** in the simulation settings. Cluster nodes enable it by default. Unsupported ships in space and hovering ships stay under normal game physics.
- Push apart grids stuck inside each other after a collision, like a ship rammed into a station in a no-damage safe zone (server, offline games and hosted multiplayer games)
- Push grids stuck inside a planet or an asteroid out of it (server, offline games and hosted multiplayer games)
- Remove dynamic grids buried entirely inside a planet every 5 minutes (server, offline games and hosted multiplayer games)
- Stop ships joined by locked connectors from fighting each other: only the strongest ship not being flown keeps its dampeners and gyros slowing the group down (server, offline games and hosted multiplayer games)
- Disable functional blocks in projected grids
- Eliminate the blueprint-not-found log flooding from `GetBlueprintDefinition`
- Ore detectors read only the voxels within their range, not the whole box around it: about half the background CPU of the ore markers, mostly felt on planets. Markers past the range are gone, and on asteroids, which the game rotates, the detector now reads the rock around it instead of a misplaced box.
- Ore detector data for the Ore Detector GPS to Script mod: where the game already scans for an ore detector (the player sits in its grid), the mod takes that scan's ores instead of reading the voxels a second time.

</details>

## Documentation

| Document | What it covers |
| --- | --- |
| [Developer Handbook (TOC)](Docs/TOC.md) | Top-down tour of the codebase: architecture, modules and how the pieces fit together. **Start here** to understand or modify the plugin. |
| [Performance Fixes — Technical Details](Docs/PerformanceFixes.md) | The rationale for every individual fix: the symptom, the mechanism and the Keen support ticket. |
| [File Index](Docs/Index.md) | A flat, searchable list of every source file with a one-line summary and a link to its detailed page. |
| [Development](Docs/Development.md) | Building from source, the plugin version and how to bump it, local paths, deployment. |


## Installation

### Client

Have [Pulsar](https://github.com/SpaceGT/Pulsar) installed. Link to the Installer is in the README there.

1. Enable the **Performance** plugin from the **Plugins** dialog.
2. Apply and restart the game.

### Server

<details>
<summary>Quasar</summary>

Have [Quasar](https://github.com/CometWorks/quasar) installed and a server created.

1. Enable the **Performance** plugin in your config profile(s).
2. Restart the server, so it picks up the plugin

The configuration is on Quasar's Web UI.

The server leaves off the conveyor lookup cache, the two fixes that change what players
see (LCD surface visibility, functional blocks in projected grids), and enables the rest; the client enables everything.
</details>

<details>
<summary>Magnetar</summary>

For standalone [Magnetar](https://github.com/CometWorks/magnetar) 
you need to reference the Performance plugin from the `Current` profile.

Edit the profile:
- Linux: `~/.config/Magnetar/Profiles/Current.xml`
- Windows: `%AppData%\Magnetar\Legacy\Profiles\Current.xml`

Directly inside the `<GitHub>` element insert:
```xml
    <GitHubPluginConfig>
      <Id>454B0F55-C727-4DAB-B1A9-5AE6050A0932</Id>
    </GitHubPluginConfig>
```

Configuration file is `Performance.cfg`, created in the `SpaceEngineersDedicated` folder.
**FIXME:** Include a default config here, because only the ones with non-default values are saved.

The server leaves off the conveyor lookup cache, the two fixes that change what players
see (LCD surface visibility, functional blocks in projected grids), and enables the rest.
</details>

## Community & support

- [SE Mods Discord](https://discord.gg/PYPFPGf3Ca) — FAQ, troubleshooting, support, bug reports, discussion.
- [Pulsar Discord](https://discord.gg/z8ZczP2YZY) — community of plugin users.

## Credits

*In alphabetical order*

### Patreon

#### Admiral level supporters
- BetaMark
- Bishbash777
- Casinost
- Dorimanx
- wafoxxx

#### Captain level supporters
- CaptFacepalm
- DontFollowOrders
- Gabor
- Lazul
- Linux123123
- Lotan
- mkaito
- ransomthetoaster
- Raidfire

### Developers
- SpaceGT: client side Pulsar
- Avaness: client side Plugin Loader (legacy)
- mkaito: testing and design discussions
- zznty: contributed patches

### Testers
- CaveBadgerMan: SG Dimensions servers
- Dorimanx: contributed patches
- mkaito: testing with his heavy offline world
- Robot10: client side
- Multiple server admins for testing and feedback
- zznty

## Building from source

A pair of client and server plugins based on the
[Space Engineers server plugin template](https://github.com/CometWorks/server-plugin-template).
See [Docs/Development.md](Docs/Development.md) for building, versioning and deployment.
