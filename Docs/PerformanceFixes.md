# Performance Fixes — Technical Details

This document describes each performance fix the plugin applies, what it does and
why. Every fix has a matching toggle in the plugin configuration (the in-game
dialog on the client, Quasar on the server). It is safe to change most of these
options during the game; the ones that say **needs restart** only take effect
after restarting the game or the server.

For the focused overview and installation instructions see the [README](../README.md).
For how the code implementing these fixes is organized — module by module, file by
file — see the [Developer Handbook](TOC.md).

## Conveyor updates while merging grids

Disables the `MyConveyorLine.UpdateIsWorking` method while any grid merging
operation is in progress. It considerably reduces the merge time of grids with
long conveyor systems. At the end of `MyCubeGrid.MergeGridInternal` it calls
`GridSystems.ConveyorSystem.FlagForRecomputation()` on the grid to force
recalculating all `IsWorking` values to fix any side-effects of the optimization.

## Updates while pasting grids

Disables updates while pasting grids by setting `MySession.Static.m_updateAllowed`
to `false` while `MyCubeGrid.PasteBlocksServer` is running. It eliminates a lot of
unnecessary computations until the paste is done.

This one and the previous fix combined make grid merge and paste operations
~60-70% faster in heavy test worlds, at least for grids with lots of blocks and
conveyor ports. It adds up on multiplayer servers, especially if NPCs are pasted
automatically.

[Support ticket](https://support.keenswh.com/spaceengineers/pc/topic/22823-performance-unnecessary-updates-during-grid-merge-and-paste-operations)

## GC.Collect calls

*Contributed by zznty.*

The game makes explicit calls to `GC.Collect`, which may cause long pauses while
starting or stopping large worlds. It mostly affects large multiplayer servers
where worlds are big, but it can shave off a few hundred milliseconds of world
load (and close) time when loading offline games as well.

There are also calls elsewhere, for example in `MyPlanetTextureMapProvider` and
`MySimpleProfiler.LogPerformanceTestResults`, which may be invoked during
gameplay. The patched calls are logged at the DEBUG log level (see
[Debug logging](#debug-logging)).

Parallel GC should happen later and free up memory anyway. Consider disabling
this setting if your PC or server does not have at least 8 GB RAM.

## Process memory statistics read every frame

`MyGeneralStats.Update` runs once per frame and reads the process' private memory
size through `MyVRage.Platform.System.ProcessPrivateMemory`, which only feeds the
statistics log lines and the replication statistics. On Windows that is a single
`GetProcessMemoryInfo` call. On Linux the compatibility layer answers it with
`Process.PrivateMemorySize64`, which creates a `Process` object and parses
`/proc/<pid>/stat` and `status` on every call: with the other fixes in place it was
the largest remaining item on the main thread in three test worlds, about 0.5 ms
per frame, on the client and the dedicated server alike.

The fix refreshes the value at most once per second and serves it from a cache in
between. On Linux the refresh reads `VmData` from `/proc/self/status` itself, which is
the value .NET returns there, because the `Process` object allocates tens of kilobytes
per read (SE-2589). Nothing reads it more precisely than that: the statistics line is logged
once a minute and the replication statistics are sampled per second.

Measured in the "Conveyor Test Heavy" test world on a headless Linux client, main
thread frame time at idle went from 2.0 ms to 1.8 ms with all other fixes on.

## Mod API call statistics overhead

*Contributed by zznty.*

It may be a performance hog if many mods are used. This fix disables the
`VRage.Scripting.Rewriters.PerfCountingRewriter.Rewrite` method, so the API calls
are not rewritten, removing the overhead.

Measured 10% lower simulation CPU load in a heavily modded test world after
loading it with this fix enabled.

## Lag on grid group changes

There is serious lag on connector lock/unlock and rotor head attach/detach due to
grid group changes causing massive main thread workload, which could easily be
deferred to worker threads with minimal consequences.

This fix disables resource updates while grids are being moved between groups and
marks those resources for updating by a worker thread later.

[Support ticket](https://support.keenswh.com/spaceengineers/pc/topic/23278-lag-on-connector-lockunlock-and-rotor-head-attachdetach-due-to-grid-group-changes)

## Caching compiled mods and in-game scripts

The plugin caches successful mod and programmable block compilations on disk.
Both kinds of requests share a queue with two concurrent compilations by
default. Set `MaxConcurrentCompilations` to a value from 1 to 16 to change the shared limit.
Turn off `CompileOnWorkerThreads` to compile on the game thread. Existing queued jobs finish. The worker queue also runs when either disk cache is disabled. The loader
registers completed mods in their original order. In a running world, a PB
can take several ticks to become ready after a paste or edit. An edit replaces
the previous request for that block. Repeated Recompile clicks share the pending compilation
when the source is unchanged. A run requested before activation is skipped. Compile errors appear in its terminal.

`CompilationCacheRoot` defaults to `Performance`. Relative paths start at the
game instance’s `Storage` folder. An absolute path can point both caches at
a shared volume. Restart the game or server after changing the setting.
Compiled assemblies go in `Cache/CompiledMods` and `Cache/CompiledInGameScripts`
under the configured root. Use the same compiler settings on nodes sharing a
cache. Each node keeps its own compilation limit.

Plugins that rewrite scripts before they are compiled, like LinuxCompat, DotNetCompat and Bugfixes,
are part of the cache key: another version of one compiles the scripts again. Their settings can
matter too, like `IsolateMathStatics` of Bugfixes. The plugin can't read those, so once per world
load it runs such a rewriter on a small sample script and adds a hash of the result to the key.
After `IsolateMathStatics` is switched and the game or server restarted, scripts are compiled again.
A setting that doesn't change the sample goes unnoticed; delete the `Cache` folder after switching
one of those. If the sample can't be rewritten, scripts are compiled without the cache and the
error is in the log. LinuxCompat and DotNetCompat are left out of the sample run.

On a standard Windows install the default root is
`%AppData%/SpaceEngineers/Storage/Performance` on the client and
`%AppData%/SpaceEngineersDedicated/Storage/Performance` on Magnetar.
At startup the plugin creates `Storage` if needed and moves the old
`Performance` folder into it if the destination is missing. If both folders
exist, the plugin keeps the destination, removes recognized plugin files from
the old folder, and prunes empty directories. Other files stay where they are.
Debug output and ImageSharp files use the instance’s local `Storage/Performance`
folder even when the compilation caches are shared.

[Support ticket](https://support.keenswh.com/spaceengineers/pc/topic/23906-performance-cache-compiled-mods-and-in-game-scripts)

## MySafeZone caching and optimizations

### Caching the result of MySafeZone.IsSafe

`MySafeZone.IsSafe` is called very frequently for entities inside safe zones. This
is quite a bit of overhead in multiplayer worlds with many small grids and safe
zones.

The workaround is to cache the result of `MySafeZone.IsSafe` for up to 128
simulation ticks (~2 seconds). A side effect is that grid ownership changes are
reflected in safe zone behavior only up to 2 seconds later (1 second on average).

[Support ticket](https://support.keenswh.com/spaceengineers/pc/topic/24146-performance-mysafezone-issafe-is-called-frequently-but-not-cached)

### Optimized MySafeZone.IsOutside

`MySafeZone.IsOutside()` is implemented in a convoluted way. Replaced it with an
optimized implementation which does not instantiate any new bounding boxes.

Only the `MySafeZone.IsOutside(BoundingBoxD aabb)` override is replaced, because it
caused issues with many grids around safe zones.

### Caching the result of MySafeZone.IsActionAllowed

Due to the high call counts of busy servers this method benefits from caching. The
result is cached for 2 seconds, therefore the effect of changes in safe zone
configuration or grid safe-zone containment is delayed by up to 2 seconds, which is
acceptable considering the overall performance benefits.

### Safe zone entity loop without lookups

Option: `FixSafeZoneLoop`, on by default on the client and the server.

Every tick, on the server (dedicated, offline or hosting), each enabled safe zone with entities
inside walks the ids in its `m_containedEntities` set, looks each one up in the entity registry,
and pushes out, destroys or closes those that are dynamic and not safe. The set is locked for
the whole walk. In a zone with hundreds of parked ships nearly every entity is safe, yet each
one costs a lookup every tick: 0.063 ms per tick for the 603 grids in the busy zone of the Safe
Zone Space Test world on an otherwise idle server, 0.038 ms with the fix. What is left is the
physics state checks and `IsSafe`, which vanilla does too.

A transpiler jumps from the start of that `foreach` to a replacement. Each zone keeps its ids and
the entities they resolved to in two arrays. The arrays are rebuilt only when the id set changes,
which the set's `HashSet` version and count tell (on .NET a removal does not change the version,
but it changes the count; every add changes the version). A cached entity is looked up again when
it is closed or its id changed, the only ways an entity leaves the registry, and an id that did
not resolve is looked up every tick as before. The physics, `IsSafe` and action code is vanilla's,
in vanilla's order, so the same ammo, meteors and grids are destroyed, closed and pushed on the
same tick.

Tested with `Tools/DsSkips`: a probe compares the entities each zone would act on, computed the
vanilla way and from the cache, every 5 ticks while it blacklists a contained grid (so it gets
pushed out), converts it to static and back and turns the zone off and on. No difference in 1500
checks on a dedicated server and 1500 in an offline game, with up to 379 targets at once.

No Pulsar Hub or Magnetar Hub plugin patches `MySafeZone.UpdateBeforeSimulation` or
`MyEntity3DSoundEmitter.Update` (checked 2026-12-10). The safe zone fixes of this plugin work
together: the loop still calls `IsSafe`, so its cache applies.

### No sound emitter updates on dedicated servers

Option: `FixDsSoundEmitters`, server only, on by default.

Blocks update their sound emitter every 10 ticks (`MyCubeBlock.UpdateBeforeSimulation10`, the
weapon, tool and life support updates). The update applies the emitter's pending delegate lists,
asks them whether the local player could hear it, and starts or stops its looping sound. A
dedicated server has `MyNullAudio`: it never plays a sound, no sound is ever close enough to hear
and no cue loops, so the update can only return early. The patch skips
`MyEntity3DSoundEmitter.Update` where `Game.IsDedicated`; offline and hosted games keep it. In the
Conveyor Test Heavy world (1305 refineries, 855 assemblers) that saves 0.075 ms per tick, 6% of
the server's main thread time there. The
delegates it would call only read state (`IsControlledEntity`, `IsOnSameGrid` and the like), so
no game logic depends on the update running on a server.

The profile ranking named `MyEntity3DSoundEmitter.UpdateEntityEmitters`, but the time was in
the per-block `Update` calls. `UpdateEntityEmitters` stays: on a server it runs when a grid is
deleted or a player's character steps onto another grid, and it removes the emitters of closed
entities from the static emitter list, which would grow without it. The emitter updates it
makes go through the skipped `Update`.

## Reducing frequent memory allocations

Game update 1.202.066 (Automaton) attempted to fix
[the slowness](https://support.keenswh.com/spaceengineers/pc/topic/24210-performance-pre-calculate-or-cache-mydefinitionid-tostring-results),
but introduced a
[deadlock](https://support.keenswh.com/spaceengineers/pc/topic/27997-servers-deadlocked-on-load)
as a result, so the fix to `MyDefinitionId.ToString` has been put back into this
plugin.

## Fewer allocations in tick hot paths

A per-tick allocation profile (SE-2589, `Tools/Allocations`) of a dedicated server and an
offline client on large test worlds showed where the garbage of a running world comes from.
These fixes run with the other memory allocation fixes (`FixMemory`) and change no game
behavior:

- **Landing gears.** Every landing gear searches for something to lock onto every 10th tick,
  one parallel box query per lock position. The game makes a callback and a closure for each
  query, and another pair to get the result back to the main thread. The queries now use
  pooled objects whose callbacks are made once. With many parked ships this was a quarter
  of all allocations on the server.
- **Smart updater.** The server tells each grid whether another grid is within 3 km, every
  tick, and made a new list for each grid's query. With hundreds of ships close together the
  list grows to hundreds of entries per grid. The query now fills one reused list.
- **Replication server.** For every state group that changed in a tick, the server walks its
  clients, and each walk of the client dictionary allocated an enumerator, also with nobody
  connected. The clients are now copied once per tick into a reused list.
- **Inventory removal.** `MyInventory.RemoveItems` made the closure of its "spawn the removed
  items" callback on every call. Removals that don't spawn anything, which is every item
  moved by conveyors and production, now skip it.
- **Block search by name.** `SearchBlocksOfName`, which PB scripts and mods use to find blocks
  by part of their name, made a string of every block's name on each call. It now searches
  the names in a reused buffer with the same comparison (.NET 10 only; on .NET Framework the
  game's code stays).
- **HUD markers** (client). When markers are close together on the screen the HUD groups
  them, but it never returned the groups and the grouped markers to its pool, so it made new
  ones every frame. They now go back to the pool after the draw. This was about half of the
  client's allocations near a base with many antennas.
  Sorting the markers of a group compared their types with `Enum.CompareTo`, which boxes
  both values on every comparison. The sort now compares the numbers behind the enum.

- **HUD location markers** (client). Every 10 ticks the antenna receiver registers each
  marker again, and the HUD made a new list per marker and dropped the previous one. The
  lists now come from a pool and go back to it.
- **Localized texts.** `MyTexts.Get` turned the text into a string and ran the placeholder
  regex over it on every call, though almost no text has a placeholder. Texts known to have
  none are now returned right away; the check is redone after a language change.
- **Scenario markers** (client). The HUD cut the first 13 characters of each marked entity's
  name into a new string every frame to look for `MissionStart_`. It now compares in place.
- **Thruster flame damage.** Each damage check made a new block list and boxed the flame
  shapes on every set lookup. The list is reused and the set compares shape handles directly.
- **Refineries.** Each finished batch made a new object builder per input ore only to name
  the item type to remove. One builder per type is reused for that.
- **Inventory volume.** Every inventory change boxed each item to look up its mass and
  volume. The lookup now takes the item as it is.
- **Session components.** Each tick walked the session components' sorted sets, and each walk
  allocated its enumerator's stack. The walk now uses a copy made again only after a change.

Two of the plugin's own patches allocated too: the linear target group refresh below made a
delegate and a closure per grid it grouped, the largest single source on a server with many
grids near turrets, and the master assembler cache made a new list each time it refreshed.
Both now reuse their buffers.

## Linear target group refresh

A grid with turrets refreshes its
list of target groups
once per frame in `MyGridTargeting.RefreshGridConnections`: every top-most entity in
the turrets' range, grouped by physical connection. The game pops entities off the
query result and, for every grid, removes each physically connected grid from that
list with `List.Remove`, a linear search, so N grids in range cost N x N comparisons
per turret grid per frame. On a busy server with hundreds of grids around a few
turret grids that is real main thread time.

The fix does the same grouping with a set for the "not yet grouped" test, walking
the query result in the same order and asking the game for the same groups, so the
result is identical; it was checked group by group against the game's own algorithm
over thousands of refreshes with a probe. Measured in the "Many Lifters Slowness"
test world (600 grids in range of the turret grids), the refresh went from 2.3% of
the main thread's time to under 0.1%.

## Antenna refresh only on change

Every radio antenna rebuilds its broadcaster and receiver sets every 10 ticks
(`MyRadioAntenna.UpdateAfterSimulation10` calls `MyDataReceiver.UpdateBroadcastersInRange`): two
sphere queries over all broadcasters, a walk of the radio systems of its grid group, and a clear
and refill of both hash sets. With N antennas in range of each other that is N x N work every 10
ticks, also on a world where nothing moves. The game's relay graph (`MyAntennaSystem`) reads these
sets for the HUD antenna markers, the terminal's list of reachable grids and IGC between PBs.

`FixAntennaRefresh` skips the refresh while nothing that feeds the two sets changed since the
antenna's last refresh:

- the antenna itself: its position, grid, receiver and broadcaster state and broadcast radius,
- a broadcaster in the game's broadcaster tree (`MyRadioBroadcasters`) that was added, removed,
  moved or resized so that it crossed the edge of one of the antenna's two spheres (its 0.5 m
  receiver sphere grown by the broadcaster's radius, or its own broadcast sphere). The plugin
  keeps a log of the tree's changes, and each antenna reads only the entries since its last
  refresh, with the same double math as the game,
- any logical grid group change, radio system change, or receiver or broadcaster component added
  to or removed from an entity. These refresh every antenna.

Every antenna still runs the game's refresh at least once per second, which bounds the effect of
any change the list above misses. A refresh is the game's own code, so `OnBroadcasterFound` and
`OnBroadcasterLost` fire from there as before. Found fires when a refresh adds a broadcaster to
the set, which a skip never does. Lost fires when a remembered broadcaster lost its entity, which
removes its component and so refreshes every antenna.

The regression rig (`Tools/Antenna`) compares every antenna's sets with a fresh computation after
each update, and checks that the found/lost bookkeeping left nothing behind. On "Safe Zone Space
Test" (55 antennas), on a Magnetar server and on an offline client, with the fix on and off, with
and without stirring (grids with antennas moved, radius, broadcasting and power changed, grids
deleted), over 640,000 antenna updates were checked with no difference. With the world left
alone the fix skips 5 of 6 refreshes, with stirring about 79%. On the same world on a dedicated
server, the antenna updates took 0.24 ms of main thread time per tick without the fix and 0.05 ms
with it (minimum of 5 interleaved runs each, `Tools/Antenna/rig.py ab`, on a shared host, so
provisional).

Default: on, on the client and on the dedicated server. Turning it on during a game
works, but game code compiled before that may have inlined the small broadcaster tree methods
the fix listens to, so a restart is the safe way. Applies to Legacy and Interim, all OSes, the
dedicated server and offline or hosted games (multiplayer clients run the same antenna updates).

## Faction tag hashes

A radio relay can look up the same faction tag hundreds of times during one broadcast.
The game checks two dictionaries to identify NPC factions, one for faction definitions
and one for the factions in the current session. Each lookup normally hashes the tag
using the invariant culture's case-insensitive rules.

`CacheFactionTagHashes` defaults to on for clients and off for dedicated servers.
Restart after changing it. Each thread
holds at most 128 strings. Only the same string object can reuse a hash. The two dictionaries
still apply the game's comparison rules and read the current definitions and faction data
on every lookup. This also applies to ownership checks outside radio relays.

Performance installs the cache only on empty dictionaries that still use the game's
comparer. If another plugin created the main faction definition dictionary before
Performance started, the same checks apply at startup. When the dictionary already
contains entries or uses a custom comparer, Performance leaves it intact and logs a
warning. The session dictionary can still use the cache.

## State sync of objects a client is still loading

The server keeps a queue of dirty state groups for each client (inventories, terminal
properties, positions), ordered by when each is due. Every tick
`MyReplicationServer.FilterStateSync` takes the due entries off the queue and sends them, but
skips the ones whose object the client has not finished creating yet
(`MyReplicableClientData.IsPending`). It puts those back into the queue, due again after one to
two send intervals, for as long as they are dirty.

A client that comes into range of a large base gets thousands of new objects at once and takes
10 to 20 seconds to confirm them all. In the meantime their state groups go round the queue
again and again without being sent: about 16 thousand entries for the 20 thousand block base of
"Conveyor Test Heavy". With 6 clients flying around that base, `FilterStateSync` took 4.7 ms
per tick on average while some client was loading it and 1.6 ms otherwise. Five clients joining
at once dropped the server to 46 updates per second.

With **FixPendingStateSync** (on by default) the server sets those entries aside per client and
object, and queues them again as soon as the client confirms the object, the same way the game
requeues an entry it took. So the dirty state of every object a client has is in its queue,
as without the option. Entries of objects the client has are sent as before, and the rest of
`FilterStateSync` is the game's code. It also reuses one list per call instead of taking a new
one from the pool every time and never returning it. In the same test `FilterStateSync` took
2.5 ms per tick while clients were loading the base and 0.9 ms otherwise, the server sent about
as many state syncs per tick (313 against 339 while loading, 211 against 213 otherwise), and no
state group of a loaded object was left out of the queue with the option off or on. The rig's
check that looks at every tick while 6 clients arrive at the base together found none either,
in 15 arrivals with the option on and 3 with it off.

It runs on dedicated servers and in hosted multiplayer games. Turning the option off puts the
entries set aside back into the game's queue. The rig is `Tools/PendingStateSync`.

## Caching the result of wind turbine atmosphere checks

Since the result of `MyWindTurbine.IsInAtmosphere` does not change often, it can
safely be cached for a few seconds.

[Support ticket](https://support.keenswh.com/spaceengineers/pc/topic/24209-performance-cache-the-result-of-mywindturbine-isinatmosphere)

## Skipping idle landing gear lock searches

Every working landing gear and magnetic plate that is not locked looks for something to lock to
every 10 ticks wherever the game runs the server side: on dedicated servers, offline games and
hosted multiplayer games. `MyLandingGear.FindBodyParallel` queues one Havok box penetration query
per lock dummy, and the game runs these queries at the start of the next physics step. Almost all
of them find nothing, again and again, for gears on parked ships far from anything they could
lock to. The SE-2588 profiles showed 0.78 ms per tick of main thread time in these queries in the
"Safe Zone Space Test" world (706 grids, 1202 landing gears) and 0.85 ms in "Many Lifters
Slowness".

The plugin keeps an answer per gear: whether anything it could lock to reaches into its lock
boxes. While the answer is "nothing", the query is skipped. Without a body in the boxes the query
could not find one, so the gear sees an empty result as before, and `LockMode`, ReadyToLock and
auto-lock change on the same update as without the plugin.

An answer is made by looking at what the game's pruning structure lists near the lock boxes. The
gear's own grid, characters and safe zones are never lock targets. Another grid counts only if one
of its blocks reaches into a box (with 0.5 m to spare), because ships parked side by side overlap
in their bounding boxes but not in their blocks. Grids with doors or target dummies count within
2.5 m and grids with pistons within the longest piston extension, since their subparts have
collision of their own outside the blocks' cells. Anything else, like voxels or floating objects,
counts if its bounding box reaches into a box.

An answer holds until something changes near the gear. Space is divided into 32 m cubes, and
every entity move the game reports to its pruning structure, every entity added to the scene and
every block added to a grid marks the cubes it covers. An answer is dropped once a cube around
the gear (as far as the largest reach) was marked after it was made. Until nothing moved near the
gear for a second, the gear runs the game's query without the plugin making a new answer. So
gears on moving ships, or next to them, cost what they cost before. Characters are left out:
they are never lock targets.

Option `FixLandingGear`, on by default in both plugins. The patches are applied only while the
option is on. Mods and plugins that read or lock gears through `IMyLandingGear` (AutoDock, for
example) see the same lock modes.

Measured on Linux (.NET 10) on a dedicated server, main thread time per frame, not on an
exclusive host (provisional):

| World | Searches skipped | `ExecuteParallelRayCasts` off → on | `MySession.Update` off → on |
|---|---|---|---|
| Safe Zone Space Test | 100% | 0.65–0.70 → 0.04 ms | 2.33–2.68 → 1.60 ms |
| Many Lifters Slowness | 99.7% | 0.63–0.71 → 0.08 ms | 27.1–27.7 → 26.3 ms |
| Safe Zone, every ship pushed every second | 0% | 0.60–0.64 → 0.61 ms | 29.4–31.9 → 30.5–30.7 ms |

The plugin's own check costs 0.015 ms per frame in the first two worlds. The last row is the worst
case: everything moves all the time, nothing can be skipped, and the check costs 0.11 ms per frame
more than the game's queuing alone. The difference in the whole update is below the run-to-run
noise there.

The rig in `Tools/LandingGear` repeats every skipped search as a synchronous Havok query with the
game's own lock target test, at the moment the game would have run it, and logs it if that query
finds a lock target. It also pastes static cubes into the lock boxes of sleeping ships with
auto-lock on and off, unlocks them and removes the cubes again, and compares the lock mode trace
of every gear with the option off and on.

## Fewer solar panel output updates

Every change of a solar panel's `MaxOutput` raises `OnProductionChanged`, which makes the
grid's power network recompute its distribution on the next frame. Each panel recomputes its
output every 100 frames, on staggered frames, and the sun angle drifts constantly, so with
100+ panels on a grid the network recomputes nearly every frame.

The plugin drops the changes of `MaxOutput` smaller than `SolarPanelThresholdPercent` of the
panel's maximum output, 1% by default, in `OnSunAngleComputed` of both solar components. The
comparison is against the last applied value, so the error never exceeds the threshold. Zero
output is always passed on, so a panel turning on or going dark is reflected at once. Oxygen
farms and farm plots use the same solar components: an oxygen farm resets its gas output on
every change, and a farm plot sends its efficiency to the clients, so they gain too. The output
of panels, oxygen farms and farm plots lags behind the exact one by less than the threshold.

How many changes still pass depends on how fast the sun moves across the panels. On a 2 hour
sun cycle a panel's output changes by up to 1% in 11.5 seconds, so even at the steepest angle a
panel passes a change only every 12 seconds or so, instead of every 1.7. Measured on a server
with 1200 panels facing the same way, over 10 minutes while the sun moved from 60 to 30 degrees
off their normal: 672 changes passed per 10 seconds instead of 7200, and the distribution was
recomputed on 56 frames of 600 instead of all of them, 4.4 ms instead of 41 ms per 10 seconds
(the two runs side by side, not alone on the machine).
Panels facing the same way pass their changes together, within about 100 frames, every 12 to 20
seconds. Near the panels' peak output almost nothing passes. The rig is in `Tools/SolarPanel`.

Option `FixSolarPanel`, on by default in both plugins. The patch is applied only while the
option is on.

## Skipping empty thruster flame damage checks

Wherever the game runs the server side (dedicated servers, offline games, the host of a
multiplayer game), every flame of every working thruster checks for damage every 100 frames, idle
thrusters included. Each check creates a Havok capsule along the flame and runs a penetration
query with it on the main thread (`MyThrust.ThrustDamageShapeCast`). Almost always the flame
touches nothing but its own grid, or a safe zone around it.

The game deals damage from that query's hits to destroyable entities (characters, floating
objects, ...) and to the blocks of grids, but only to blocks that intersect the flame's box
(`DamageGrid`), never to the thruster itself. Voxels and safe zones take no flame damage. So the
plugin first looks at what is near the flame: if no grid has a block in the flame's box and no
other entity's AABB reaches into it, the query could not lead to any damage, and the plugin skips
it, leaving the hit list empty as when the query finds nothing. Otherwise the game runs its query
as before.

The neighbors come from the pruning structure, but not per flame: its boxes are padded around
anything that moved recently, so in a crowded parking area one flame's query returns over a hundred
entities and costs more than the Havok query. A grid's thrusters check on the same frame, so the
plugin makes one list of nearby entities per grid and frame and shares it between the flames. A new
entity anywhere starts the lists over. Something that teleports next to a flame in the middle of a
frame, after that grid's list was made, is seen at the flame's next check.

A dedicated server runs these checks every 100 frames only for grids near a connected player.
Grids no player sees check every 3600 frames or not at all (`MyTieredUpdateSystem`), which is why
a server without players hardly spends any time here.

Measured with the rig in `Tools/ThrusterDamage` (Linux, .NET 10, shared host, provisional),
Safe Zone Space Test and Many Lifters Slowness, 13232 thrusters, 132 flame checks per frame:

| ms per frame, min of 3 | Option off | Option on |
|---|---|---|
| Safe Zone, offline client: game update (`MySession.Update`) | 3.61 | 3.07 |
| Safe Zone, offline client: flame damage checks | 0.83 | 0.31 |
| Safe Zone, dedicated server: game update | 2.61 | 2.34 |
| Safe Zone, dedicated server: flame damage checks | 0.57 | 0.32 |
| Many Lifters, dedicated server: flame damage checks | 0.52 | 0.30 |

With the damage checks turned off altogether the client's game update takes 2.89 ms, so the option
saves about two thirds of what they cost. What is left is mostly the plugin's own look at the
thruster's grid. The server runs were made with every grid marked as seen by a player. In Many
Lifters the game update takes about 24 ms and varies more between runs than the saving.

Correctness: the rig's probe repeats every query the plugin skips (or would skip, with the option
off) and works out whether it would have damaged anything. That never happened, in over 3
million skipped queries. A scenario of 18 thrusters, firing and idle, aimed at blocks of their own
grid, armor, a container and characters at several distances, gives the same damage, target
health and query hits with the option off and on, on a dedicated server and an offline client.
Floating objects take the same path as characters. In both worlds more than 99.9% of the queries
are skipped.

Option `FixThrusterDamage`, on by default in both plugins. The patch is applied only while the
option is on.

## Less frequent sync of block counts for limit checking

Suppresses frequent calls to `MyPlayerCollection.SendDirtyBlockLimits`.

[Support ticket](https://support.keenswh.com/spaceengineers/pc/topic/24390-performance-myplayercollection-senddirtyblocklimits-is-called-too-frequently)

## Cache actions allowed by the safe zone

Caches the result of `MySafeZone.IsActionAllowed` and
`MySessionComponentSafeZones.IsActionAllowedForSafezone` for 2 seconds.

[Support ticket](https://support.keenswh.com/spaceengineers/pc/topic/24391-performance-safe-zone-isactionallowed)

## Separating grids stuck inside each other

A large ship rammed into a station inside a safe zone without damage can end up with
part of its hull inside the station: in the Octahedron world blocks of a Rhea got into
the lobby behind the glass pyramid and could not get back out through the windows. No
block breaks, so nothing lets the two grids come apart, and Havok solves the deep
penetration again on every physics step for as long as it lasts. Large collisions
elsewhere can do the same for a while.

The plugin hooks the grids' contact point callback
(`MyGridPhysics.RigidBody_ContactPointCallbackImpl`), which reports how deep each
contact is. Static grids get no callback, so every contact with a station comes from the
ship's side. A pair of grids with contact points deeper than 0.5 m on 60 updates, with no
gap longer than 30 updates, is stuck. The grids that may move are then teleported away
from the center of their contact points, towards their own center, 0.5 m per update
(30 m/s), until they have had no contact deeper than 5 cm for 5 updates. Then their
velocity is zeroed and the physics takes over again. A small grid's contact points are
always near its center, so when their center is closer than a quarter of the grid's radius
(at most 1 m) to the grid's center, the grid moves along the mean contact normal instead,
and only when that has no clear direction away from the other grid's center. Static grids,
and grids attached to a static grid by a connector or landing gear, never move. Of two
ships the lighter one moves more, by the inverse of their masses. Grids in the same
physical group (rotors, pistons, connectors) are left alone. Moving a grid teleports its
whole physical group, so a group is moved for one stuck pair at a time. The server moves
the grids, the clients see it through the normal position replication. It gives up after
300 m.

The depth of a contact is `HkContactPoint.NormalAndDistance.W`, the value the game reads
itself. `HkContactPoint.Distance` has the wrong field offset in `HavokWrapper.dll` and
returns the Y component of the contact normal. Before 1.19.2 the plugin read that, so any
contact whose normal pointed down the world's Y axis counted as 0.5 m deep. A rover resting
on a station whose up is the world's -Y was taken for stuck through each of its wheels and
thrown sideways by all of them at once, 2 m per update (issue #162).

Option `SeparateStuckGrids`, on by default in both plugins. The client plugin does it only
where the game runs as the server: offline games and the multiplayer games the client
hosts. A client joined to a remote server leaves it to that server. The repro rig is in
`Tools/StuckGrids`: `rig.py` on a Magnetar server, `client_test.py` in an offline client.

Measured on a Linux Magnetar server (polaris, alone on the host) with the Octahedron
Alpha Station in its no-damage safe zone and an IMDC Rhea (40 grids) placed 55 m deep
into the top of the station's glass pyramid. 90 seconds from the placement, three runs
each, interleaved:

| | update time | simulation speed | deep contact |
| --- | --- | --- | --- |
| without the fix | 22.7 - 23.5 ms | 0.72 - 0.74 | all 90 s |
| with the fix | 4.5 - 4.8 ms | 1.00 | 5 - 6 s, then moved out by 36.5 - 37.5 m |

With nothing stuck the update time was the same with and without the fix (5.2 - 5.5 ms
with the Rhea and its subgrids touching each other).

Those runs read the normal's Y as the depth (see above). Rerun with the true depth, one
run each on the same host, 90 seconds from the placement: the old code separated the Rhea
from the station after 9 seconds of deep contact (7.0 ms mean update time, simulation
speed 0.90) and also "separated" four pairs of grids that were not stuck. The new code
separated the Rhea after 4 seconds (5.4 ms, 0.97) and nothing else. The true depth of the
Rhea's contacts was 0.9 - 2.6 m.

The rover mode of the probe (`STUCK_ROVER`, issue #162) builds a static platform on a
planet and drops a rover prefab onto it. With `STUCK_PLATFORM_UP=0,-1,0` the platform
faces the world's -Y: the old code separated the 4 wheels from the platform 11 times and
threw the rover 430 m in 40 seconds, the new code left it standing.

## Pushing grids out of planets and asteroids

A grid that ends up partly inside a planet or an asteroid, teleported or rammed in, in a
safe zone without damage or with damage, costs the same as two grids stuck inside each
other: Havok solves the deep contact again on every step.

`StuckInVoxelPatch` hooks the same contact point callback as the stuck grids fix and
collects the contacts between a grid and a voxel body deeper than 5 cm. Havok reports
those less than 1 m deep even for a ship half inside an asteroid, and the depth comes and
goes, so it can't tell a stuck grid from a landed one. A grid touching a voxel body is
checked every 10 updates instead: up to 64 of its blocks, spread over the grid, are looked
up in the voxel's content. A block is buried when its center and all 8 corners of its box are
inside. When at least one in 20 of them is buried on 3 checks in a row, the grid is stuck. A
landed grid, a rover or a mining ship has no buried block. The center alone is not enough: a
block resting on the ground can have its center below the surface, like a corner block or a
slope lying on its face, or a wheel suspension, whose model leaves part of its cells empty.
Such debris was pushed up, fell back and was pushed again every 2 seconds, without end
(SE-937).
Unless the grid is static or attached to a static grid, it is teleported with its physical
group away from the voxel body's center, 0.5 m per update, until it has had no contact deeper than
5 cm for 5 updates and none of the sampled block centers is inside, and its velocity is
zeroed. A grid inside a voxel body costs as much as one crossing its surface, with no
contact points reported. It gives up after 300 m.

Option `PushGridsOutOfVoxels`, on by default in both plugins, only where the game is the
server, like `SeparateStuckGrids`. The probe in `Tools/StuckGrids` has a voxel mode
(`STUCK_VOXEL=planet|asteroid`, `STUCK_DEPTH`, `STUCK_SAFEZONE`) that spawns the voxel
body and places the ship into its surface, and a debris mode (`STUCK_DEBRIS`) that drops
single-block grids onto the Moon and reports how they settle.

Measured on a Linux Magnetar server (polaris, alone on the host) with an IMDC Rhea (40
grids) placed with its center on the surface of a Moon (19 km) or an asteroid
(Asteroid256-001), in a new no-damage safe zone or without one. 90 seconds from the
placement, two runs each, interleaved, option off and on:

| | without the fix | with the fix | with the fix, after 30 s |
| --- | --- | --- | --- |
| asteroid, safe zone | 303 - 395 ms, sim 0.08 - 0.09 | 58 - 75 ms, sim 0.88 | 5.3 - 5.5 ms, sim 1.00 |
| asteroid, no safe zone | 21 - 121 ms, sim 0.67 - 0.83 | 13 ms, sim 0.94 - 0.95 | 3.2 - 3.3 ms, sim 1.00 |
| planet, safe zone | 202 - 252 ms, sim 0.10 - 0.11 | 27 - 84 ms, sim 0.29 - 0.92 | 6.0 - 62.5 ms, sim 0.31 - 1.00 |
| planet, no safe zone | 19 - 24 ms, sim 0.93 - 0.95 | 8.5 - 9.0 ms, sim 0.97 - 0.98 | 4.8 - 5.1 ms, sim 1.00 |

The Rhea was out after 35 - 46 m, 10 - 15 s after the placement. Without a safe zone the
damage breaks the ship apart, which frees most of it on its own. In one of the planet runs
in the safe zone the Rhea, with pieces split off by then, kept bouncing on the ground in the
gravity after it was out, at 20 - 100 m/s, which cost most of the simulation speed as well.
The ship 300 m above the asteroid costs nothing (7 ms, sim 0.99).

## Removing grids buried inside a planet

Debris that falls through a planet's surface never settles. It sinks towards the planet's
center and jitters there, and the physics step keeps paying for it. On a cluster partition
18 such fragments and 3 wrecks cost 14 - 20 times as much per PCU as a normal partition.

`BuriedGridSweeper`, moved here from the cluster plugin, starts a sweep every
`BuriedGridSweepMinutes` (5 by default). A sweep checks 20 grids per update, so on a world
with thousands of grids it spreads over many updates instead of making one long frame. A
sweep that runs past the start of the next one cancels that one. It closes the dynamic grids
whose whole bounding sphere is more than 100 m below the planet's surface, measured straight
down from the grid's center on the heightmap, and whose sampled block centers (up to 64) are
all inside the planet's voxel content. The heightmap knows nothing about mined tunnels and
shafts, so the content check is what keeps a drone miner deep in a shaft. Every grid
connected to one by rotors, pistons or connectors must be buried as well, and none of them
may be static, so the buried wheel of a rover on the surface stays. What is on the grid,
power, inventory or a pilot, does not matter, and neither does whether its physics sleeps: a
ship that deep can't be reached in regular gameplay and got there by mistake. A grid resting
on the ground or only partly inside stays, `StuckInVoxelPatch` pushes it out. Each removal
is logged with the grid's name, entity id, block count and position.

Option `RemoveBuriedGrids`, on by default in both plugins, only where the game is the server.

## Calming ships joined by locked connectors

Ships locked together with a connector are one rigid body to the physics, but each keeps its
own dampeners and gyros. A pilot's input only reaches the thrusters and gyros of the grid with
the cockpit. The other ships see the group speed up or turn and work against it. With two equal
ships, the forces add up to 12 times what is left to move the group, and it reaches 1.2 m/s after
a 5 s push where it should reach 6.3 m/s. A plain stop has no such fight: the game shares the
group's mass between the dampeners (`MyThrusterBlockThrustComponent.CalculateMass`) and their
forces point the same way.

`ConnectedShipsPatch` works out the rule once a second on the server, and at once when a
connector locks or unlocks, for each set of ships joined by locked connectors. A ship is a grid
with everything on its rotors, pistons and hinges.

- A ship being flown, by a pilot or an autopilot, stays as it is.
- Of the rest, the ship with the strongest thrusters keeps its dampeners: the maximum thrust
  added up over the six directions, for working thrusters, on all its grids. Ships with dampeners
  turned off don't count. A tie goes to the ship being flown or pushed, then the lowest entity id.
- Gyros follow the same rule on their own, by gyro force, so a strong ship with no gyros doesn't
  leave the group with none.
- All other ships go quiet. Control input and overrides keep working on them, only the slowing
  down stops.

So a pilot in a weak ship still pushes against the strongest ship, which keeps its dampeners.

Every ship stays on in three cases:

- At rest: nobody pushes and the group is under 1 m/s and 0.05 rad/s. A ship without dampeners
  keeps 0.1 m/s in the solver, which kept an equal pair awake for 100 s instead of 15 s.
- In natural gravity, unless a grid of the ship keeping its dampeners can hold the whole group
  with 50% to spare, by the game's own check (`ComputeResidualMass`).
- Held by a static grid. The game already gives such ships fixed bodies, which dampeners and gyros
  can't move (`MyCubeGrid.CheckEarlyDeactivation`).

No setting changes. `DampenersEnabled` stays what the player or script set, is saved that way and
reads the same to scripts. The patch only changes how `ComputeBaseThrust` and `CalculateMass` read
it and skips the slowdown in `UpdateGyros`. The rule lives in memory and is rebuilt from what is
connected, so a disconnect, save and load, crash or handover has nothing to restore. A multiplayer
client does nothing, since the game turns off client prediction for ships in a connector
constraint (`MyCubeGrid.UpdatePredictionFlag`) and the server owns their physics.

Measured on Linux, game 1.210.014, on a server with no client, using `Tools/ConnectedShips`. The
first ship pushes or turns for 5 s, and the group stops from 20 m/s and 0.2 rad/s. The ratio is the
sum of the ships' forces over what's left of them, so 1 means nobody fights. Each cell is the
option off, then on.

| Ships | Speed after push (m/s) | Force ratio | Spin after turn (rad/s) | Torque ratio | Stop (s) |
|---|---|---|---|---|---|
| Two equal | 1.22, 6.30 | 11.95, 1.04 | 1.37, 2.20 | 2.45, 1.00 | 11.8, 17.1 |
| Big and small | 1.79, 4.45 | 4.33, 1.00 | 2.12, 2.25 | 1.14, 1.00 | 8.7, 8.5 |
| Chain of three | 0.60, 3.02 | 10.93, 1.00 | 0.63, 0.70 | 1.26, 1.00 | 38.1, 35.7 |
| Strongest has no gyros | 1.65, 4.88 | 5.60, 1.03 | none, none | | no stop in 60 s, both |

A plain stop of two equal ships takes longer, since fewer dampeners work until the group is under
1 m/s. In the last row the ships use 60% less thrust on the way, but neither run gets the last
0.1 m/s out of the group.

Option `CalmConnectedShips`, on by default in both plugins, only where the game is the server.

## Skipping redundant updates of PB access to blocks

Before every run of a programmable block the game calls
`MyGridTerminalSystem.UpdateGridBlocksOwnership` with the block's owner, which sets
`IsAccessibleForProgrammableBlock` on every terminal block of the grid group from the
owner's access rights. With a script running every tick on a large grid that walk is
most of the main thread's simulation time: 42% on the 33000 block grid of the "Grid
Size Scalability Test" world.

The flags depend on the owner asked for, on the blocks of the terminal system, on
block ownership and share modes, on faction relations and on the admin settings. The
first three are tracked exactly: an entry per terminal system remembers the owner the
flags were last computed for and a generation counter bumped when a block joins or
leaves a terminal system (`MyGridTerminalSystem.Add` / `Remove`) or ownership changes
(`MyCubeGrid.NotifyBlockOwnershipChange` / `ChangeGridOwnership`). A call with the
same owner and the same generation is skipped. Faction relation and admin setting
changes are not hooked, so an entry is also dropped after two seconds, which is the
longest a programmable block can keep access it should have lost, or lack access it
should have gained, for those two reasons. Two programmable blocks with different
owners on one grid still get a fresh walk each, as before.

An earlier version of this fix inhibited the calls per owner for four seconds
regardless of what happened in between, which was wrong when programmable blocks
with different owners alternated, and was compiled out; this one was verified with a
probe recomputing the flags after every skipped call (no wrong flag over thousands
of runs). Measured on that world, headless Linux client: main thread frame time
3.5 ms to 1.9 ms at 1920 programmable block runs per second, the walk gone from the
profile, hit rate 99.97%.

[Support ticket](https://support.keenswh.com/spaceengineers/pc/topic/24389-performance-frequent-update-of-pb-access-rights-to-blocks)

## Per-thread PB instruction counter and run time limit

`FixScriptCounter`, off by default, needs a restart. It is the groundwork for running
programmable block scripts on a worker thread, and on its own it changes nothing a player
sees.

The game counts the work of a running script in `VRage.Library.Compiler.IlInjector`: the
calls it injects into every block of a script, and the allocation tracking of the
MemorySafe collections, update plain static fields (instructions, call depth, stack limit,
time baseline, memory, a dead flag and one shared counter handle). Two scripts running at the
same time on two threads would reset and corrupt each other's counters. With the option on,
a Cecil prepatch marks those fields `[ThreadStatic]` and gives each thread its own counter
handle. Script IL does not change, so compiled script caches stay valid, and on the main
thread the counter behaves exactly as before. The Preloader reads the option from the config
file itself, since the patch must be in place before the game loads; with the option off it
leaves `VRage.Library` alone.

`ScriptRunner.Execute` runs a script on the calling thread with the game's own checks and
limits, so a runaway script on a worker thread is stopped by its own counter. On a worker
thread it keeps the game's "PB invoked from parallel thread" report from firing, which throws
on a server where no mod script was ever compiled.

`ScriptRunLimitMs` (0.1 to 1000 ms in steps of 0.1, default 100) is the hard limit. It replaces the game's 3 s
wall clock limit per run while `FixScriptCounter` is on. A script over it is stopped in the
middle of the run like one over the instruction limit, with a message that names the limit,
and stays stopped until it is recompiled, as in the game. Every such stop is logged with the PB,
its grid and owner, the run's time and the limit (`PB run limit stopped PB ...`). The prepatch
makes the limit per thread too, and the plugin sets it before every run.

`ScriptWakeRunLimitMs` (0.1 to 1000 ms in steps of 0.1, default 500) is the hard limit of the
first 10 runs of a script instance the server made when it loaded the PB: at a world load, a
cluster handover or wake, or a paste. Many scripts set themselves up again over their first
runs, and a step of that setup can take longer than the hard limit. On a cluster, a player's
inventory script was stopped in step 3 of its setup when their base was woken from offline,
while it ran fine afterwards (SE-2665). The constructor and `Save()` runs count as two of the 10. Neither the
soft limit nor the per-player quota counts these runs. A recompile, by the player or a mod,
makes an instance without grace, so a script that is too slow cannot get more time by
recompiling. Grace runs don't stack up in one frame: once one ran longer than `ScriptRunLimitMs`,
the other grace runs that can wait are held to a later frame. Those are the creation of a loaded
PB's instance and, with `FixScriptScheduler`, the runs from the update frequency; runs from
timers, buttons, other scripts and mods keep their grace. So waking 20 PBs with heavy setup
costs 20 frames of one heavy run each, not one frame of 20. Grace runs run on the main thread.
Each grace run over `ScriptRunLimitMs` is logged (`PB grace run of ...`), which shows the admin
which scripts need it and how much. Set it at or below `ScriptRunLimitMs` to turn it off.

`Tools/PbProfile/grace_test.py` tests it on an isolated Magnetar server, and the cluster's
`Test/pb_wake_grace_scenario.py` after a real handover and wake.

`ScriptSoftLimitMs` (0.1 to 100 ms, default 10) is the soft limit. It is checked after each run,
against the time of the script's own code, without the game's work before it such as the
ownership walk. A script over it in 3 runs in a row is stopped the same way, with its own
message; a run under it starts the count over. Both limits are wall clock time, so a short
stall of the whole process (a garbage collection, another busy program) counts against every
run in it. In a test with a 5 ms hard limit, 30 scripts that normally run for 1.4 ms were all
stopped by one stall of about 100 ms. The soft limit lets a script survive such a stall and
still stops one that is slow every time.

## PB time quota per player

`ScriptPlayerQuota`, `Off` by default, needs `FixScriptCounter`. All the programmable blocks of
one player share a time limit per frame. Every run is timed, the whole `ExecuteCode` including
the game's ownership walk before the script, whatever started it (update frequency, timers,
buttons, IGC, `TryRun`, mods) and on whatever thread it ran, the PB worker threads included.
A run nested in another (`TryRun`) counts within the outer run. Between frames the runs are
added up by the PB's owner, or by its builder if nobody owns it. PBs with neither share one
bucket.

Only the part of a script instance's first run over `ScriptPlayerSoftLimitMs` is counted. The
first run does one-off work that says nothing about what the script costs a frame: the JIT
compiles every method it calls, and many scripts set themselves up in it. A PB gets a new
instance with every world load, cluster handover or wake, paste and recompile. On a cluster,
counting all of those runs turned off the PBs of players whose grids had just arrived on a node:
big scripts on their own, and fleets of small ones whose first runs fell in consecutive frames.
The allowance is the soft limit, what a player may spend every frame anyway, so a new option is
not needed and raising the soft limit raises it too. Exempting the whole first run would let
every handover or paste cost a frame up to `ScriptRunLimitMs` per PB unchecked, so a player
whose many PBs all start heavy in the same frame still gets them turned off. The grace runs of
a loaded script (`ScriptWakeRunLimitMs`) are not counted at all; they are held to one heavy run
per frame instead.

The time the plugin spends making the proxy types of `FixScriptProxies` is not counted either.
A proxy type is made the first time any script on the server meets a game class, in whatever
run that happens: after a grid arrives, often not the first run. A script that lists its blocks
can meet a dozen classes in one run. Isy's Inventory Manager took 49 ms in its 3rd run after a
load for that, with only 62 counted instructions, and 3.9 ms without proxies (SE-2257). This is
the plugin's own cost, once per class and process, so a player can't repeat it to get free time.

A player whose PBs ran longer than `ScriptPlayerHardLimitMs` (0.1 to 1000 ms, default 100) in
a frame, or longer than `ScriptPlayerSoftLimitMs` (0.1 to 100 ms, default 10) in 3 frames in
a row, gets PBs turned off. Over the hard limit, the PBs that ran the longest in that frame are
turned off, the longest first, until the rest fits the hard limit; a burst like the heavy first
runs of many PBs after a handover or paste ends in one frame. Over the soft limit, which is
sustained load, the PB that ran the longest goes, one per 3 frames; a hitch that slows every run
of a frame then costs the player one PB, not all of them. A frame in which none of the player's PBs ran leaves the soft limit count
alone; a frame under the soft limit starts it over. Turning off keeps the script and its
state, which survive saves and cluster handovers, so the player only has to turn the block on
again. The PB's detailed info says why, and the owner gets a chat message at most once a
minute. Each turn-off is logged with the player, the times and the tick. `Report` logs what
`Enforce` would turn off, at most once a minute per player, and changes nothing.

NPC identities are never limited, admins only while `ScriptPlayerQuotaExemptAdmins` is off. The
hard limit is not checked in a frame with a full (gen 2) garbage collection, which stalls
every run in it; the soft limit still counts that frame. Each server, and each cluster node,
keeps its own counts.

The hard limit default matches `ScriptRunLimitMs`, so a single run between 25 and 100 ms is not
turned off on its own. The soft limit defaults to the same 10 ms as `ScriptSoftLimitMs` and
`ScriptFrameBudgetMs`: with the frame budget on and one PB thread, a player's queued runs rarely go
over 10 ms in a frame, and the quota mostly catches runs from timers, buttons and other scripts,
and players with PBs on several worker threads.

`Tools/PbProfile/quota_test.py` tests it on an isolated Magnetar server.

## PB time budget per frame

`FixScriptScheduler`, off by default, needs `FixScriptCounter`. The game runs every script
whose update frequency is due, in the after simulation update of its block, with no limit on
their total time. With the option on, those runs go to a queue instead, and once every entity
has had its update the queue runs on the main thread until the frame's PB time reaches
`ScriptFrameBudgetMs` (0.1 to 100 ms, default 10). The runs left over wait for the next frame. A
PB due again while it waits still runs once, with the update types of all its due runs, the
way the game merges them too.

The queue runs the PBs passed over the most times first, in random order among equal waits,
so with N PBs due and room for K runs a frame, no PB waits much longer than N/K frames. A run
starts only if the time used so far plus the longest of that PB's last 10 run times fits the
budget. A PB with no run times yet reserves nothing, and the first run of a frame always
starts, so the queue moves even when other work used the budget up. A run can therefore end
past the budget, by at most one run limit. Runs that come from timers, buttons, IGC
callbacks, other scripts (`TryRun`), mods and players are not delayed, since `TryRun` returns
the result of the run, but their time counts against the budget.

The run limit is not lowered when the budget can't keep up: a script stopped by the limit
loses its state and stays stopped until a player recompiles it. Scripts run less often
instead. When a PB waited more than 10 frames in a row, a warning in the log says, once a
minute, how many frames were over, how many runs were due and ran per frame, the longest
wait, and the PB time per frame.

`ScriptThreadCountMode` (Auto or Manual) and `ScriptThreadCount` set how many threads run
PB scripts, including the main thread. Auto uses the physical core count minus one,
with a minimum of two and a maximum of six, even on cluster nodes. Only
scripts with proxies (`FixScriptProxies`, below) run on a worker thread, and not while they
are in their grace runs (`ScriptWakeRunLimitMs`), which may have to be held. With the proxies on
and more than one thread, the queue first runs the other scripts on the main thread, then
the scripts with proxies in a parallel phase on all the threads, each thread with a budget
of its own. The main thread does nothing else meanwhile. Two PBs of one logical grid group
never run at the same time: a run writes the PB access flags of its whole group, and the
policy of the members a script calls assumes that nothing else changes the group during
the phase. The writes the proxies held back are made on the main thread after the phase,
PB by PB in EntityId order, so the result does not depend on which thread ran what. Then
each PB gets its DetailedInfo, as after a run on the main thread. A held back write that
fails is counted in the once a minute warning. The warning also says how many threads ran
and which share of the runs was parallel.

## Proxies for PB scripts

`FixScriptProxies`, off by default, prepares scripts for running on a worker thread. A script
reaches the game only through the roots it is given: `GridTerminalSystem`, `Me`, `Runtime` and
`IGC`. With the option on, a script that may run on a worker thread gets proxy objects behind
those roots instead of the game objects. Everything the script gets from a proxy is a proxy
too, so every game call it makes goes through one.

Whether a script may run on a worker thread is decided once per script instance, when the
PB creates it, by scanning the IL of the script assembly. Every PB loads its own copy of that
assembly, so the result is kept in memory by a hash of the script's source: the scan runs once
per distinct script while the game runs, not once per PB or recompile. Each game member it calls is looked
up in `ScriptPolicyTable.cs`, which says for every member of the game's script whitelist (about
900, apart from plain data types) what calling it on a worker thread would do:

- **pass**: it only reads, or writes only caches of objects of the script's own grid group,
  like a block's world matrix, which no other thread touches while the script runs. The
  proxy calls the game.
- **queue**: a write without a result, like a setter or `WriteText`. Generic methods can't
  be queued. On a worker thread the proxy records the call, with copies of its text and
  list arguments, and returns; the call is made on the main thread later. A script that sets
  a property and reads it back in the same run gets the value it set. Other effects of its
  writes show up a frame later. `WriteText` returns true while queued: the game returns false
  only while a player edits the text.
- **main**: anything else, for example creating store offers or starting a warhead
  countdown.

A policy can name the mechanism it relies on, like `pass@Terminal`, and there is a fourth
policy, **standin**, where the proxy calls a replacement written for worker threads; see the
next section.

A script that calls any main member, or a game member missing from the table, stays on the
main thread and keeps the game objects. So does a script whose IL can't be read. Every member
was classified from the decompiled game code. A static member is pass only if it uses its
block argument through the block's interfaces, since a proxy fails a type test or cast to a
game class. A unit test checks the table against a snapshot of the whitelist,
`Tests/Shared/Patches/ScriptWhitelist.txt`, so after a game update a refreshed snapshot shows
the new members (`Tools/PbProfile/whitelist.py` says how).

On the main thread the proxies only forward calls, so with the option on and the scripts
still on the main thread they behave as before, at the cost of one extra call per game call.
The option applies to scripts created after it changes: after a recompile or a world load.

With the option on, `MyCubeBlockDefinition.DisplayNameText` takes a lock on the definition,
because it builds the name in a buffer shared by all blocks of that type, and scripts read it
through `CustomName` and `DefinitionDisplayNameText`.

## Mechanisms that let more PB scripts run on a worker thread

About 60 members of the script whitelist are not safe to call on a worker thread as they are,
mostly because the game keeps scratch state for them in shared fields. Ten mechanisms make
them safe, each with its own option. A script runs on a worker thread only if every
mechanism its calls rely on is on; otherwise it runs on the main thread, with its proxies.
Turning an option off moves the scripts needing it back to the main thread from the next
frame. The options take effect only with the per-thread counter, the frame budget, the proxies
and more than one PB thread. In the client settings and in Quasar they sit, with the
decision log below, in the "PB on worker thread" group after the programmable block options.
The two that are off by default carry a higher risk, and their descriptions say why.

The patches behind them are applied at startup whenever the per-thread counter is on, whatever
the options say, and act only during the parallel phase, so outside it the game runs as
before. Applied later, a patched game method could still run unpatched where a caller compiled
earlier inlined it.

| Option | Default | Members | How |
| --- | --- | --- | --- |
| `ScriptOffMainSprites` | on | `DrawFrame`, `MySpriteDrawFrame.Dispose` | Nothing to do: submitting a frame only writes fields of that surface, which the main thread sends and renders later. |
| `ScriptOffMainAccess` | on | `CanAccess` | Reads. For a grid, the stand-in adds the owner fallback the game uses only on the main thread. |
| `ScriptOffMainTerminal` | on | `GetProperty`, `GetActionWithName`, `GetValue`, `SetValue`, `ApplyAction` and the rest of the terminal property and action API | The lookup scratch lists are per thread, and the control lists of a block type are made under a lock. Combobox limits are serialized. Values set and actions applied stay queued. `WriteValue` takes the formatter lock. |
| `ScriptOffMainDetailedInfo` | on | `DetailedInfo`, the farm plot's detailed info | A dirty text is refreshed under one lock, because the game's number formatting shares one `NumberFormatInfo`. Pistons, flight movement blocks, path recorders, jump drives and projectors write shared state while refreshing, so on a worker thread they return their last text and are refreshed on the main thread after the phase. |
| `ScriptOffMainIgc` | on | `RegisterBroadcastListener`, `AcceptMessage`, `SendBroadcastMessage`, `SendUnicastMessage`, `IsEndpointReachable` | The IGC session component's collections are locked in the phase. The antenna walk behind reachability is serialized; its result is cached per PB and frame. |
| `ScriptOffMainGravity` | on | Artificial and total gravity of ship controllers and parachutes | Before the phase the main thread brings the world matrix and box of every gravity generator up to date. With a gravity provider from a mod in the world, these scripts stay on the main thread. |
| `ScriptOffMainSensing` | off | Turret, turret controller and sensor targets, camera `Raycast`, `GetNearestPlayer`, `IsBeingHacked`, `CanControl` | Reads of entities the main thread updated, ray casts under the Havok world's own lock as the game's parallel ray casts do, and locks around the antenna walk and the planet voxel test. Off by default because it puts physics queries on worker threads. |
| `ScriptOffMainTransfers` | off | `TransferItemTo`, `TransferItemFrom`, `CanTransferItemTo`, `IsConnectedTo` | Reachability is checked on the worker, as the game does in its own background tasks, so the script gets the game's result. The move is made on the main thread after the phase, by item id. Off by default because the script sees the old inventory contents until its next run: a loop moving items until an inventory is empty would not end. |
| `ScriptOffMainTryRun` | on | `TryRun` | The other PB runs right away on the same thread if it is in the same grid group and its script may run on a worker thread too. Otherwise `TryRun` returns false, as it does for a busy PB. |
| `ScriptOffMainInventory` | on | `HasInventory`, `GetInventory`, `GetInventoryCount`, `Get/SetUseConveyorSystem`, `NextItemId` | While the proxies are on, these static helpers unwrap the proxy they get. `SetUseConveyorSystem` is made on the main thread after the phase. |

Store offers and orders, warhead countdowns, path recorder beacons and autopilot waypoint
matrices stay on the main thread.

`ScriptLogThreadDecisions`, off by default, logs for each PB where its script runs and why:
the members that keep it on the main thread, or the options it needs that are off. It logs a
PB when it is first seen and when the decision changes, so it can stay on on a live server.

Over a corpus of 219 compiling scripts (76 popular Workshop scripts and 143 from popular
blueprints), 29% could run on a worker thread without these mechanisms, 75% can with the
defaults and 99% with all of them on.

With the per-thread counter on, the `AppendDecimal` and `AppendFormatedDecimal` helpers the
game gives scripts get a `NumberFormatInfo` per thread. They set the decimal digits in one
shared instance right before formatting with it, so two scripts formatting at the same time on
two threads could get each other's digits.

## Less frequent update of block access rights

Caches the result of `MyCubeBlock.GetUserRelationToOwner` and
`MyTerminalBlock.HasPlayerAccessReason`. Off by default on the server; opt in
deliberately.

## Configurable Havok physics thread count

**Needs restart.** `MyPhysics.LoadData` sizes the Havok job thread pool from
`MyVRage.Platform.System.OptimalHavokThreadCount`, and the game's implementation of
that property is a hard `null`, so the parameterless `HkJobThreadPool()` runs and
Havok sizes the pool from the machine on its own terms — measured on a 16 logical
processor host, that is 7 worker threads. The property is the game's own extension
point for this answer and `MyPhysics.LoadData` is the only place it is read, so a
postfix on it is the whole fix; the job queue follows, since its size is derived from
the pool's.

Choose the pool size with `HavokThreadCountMode`.

- **Auto** uses two workers on cluster nodes. Clients and standalone servers use one
  per physical core minus one, bounded to 2–6.
- **Game** leaves both sizing and placement to the engine.
- **Manual** requests `HavokThreadCount` workers, between 2 and 64.

On regular cluster nodes, `PinHavokThreads` defaults to on. After startup, the game
thread and Havok workers stay on the CPUs of one L3 group until the plugin unloads. The
OS moves them between the cores of that group, so several nodes can share it.

Parallel PB workers stay on the same L3 group. Workers beyond its number of CPUs keep
the OS CPU set. This leaves the script thread count and frame budget unchanged.
On Linux, .NET gives each new thread the CPU mask of the process's main thread, which is
the game thread, whichever thread starts it. Later threads therefore stay on the group,
too. That is why no thread gets a CPU of its own: thread pool, garbage collector and JIT
threads would all end up on the game thread's CPU.

The launcher numbers regular slots on each host from zero in `CLUSTER_NODE_LOCAL_INDEX`.
The plugin first excludes cache groups without a separate physical core for each
Havok worker and the game thread. The index modulo the remaining group count selects a
cache. With two eligible CCDs, slots 0 and 1 therefore use different CCDs even if
both node names end in odd numbers.
Older launchers omit the index, so Performance falls back to the numeric suffix of
`CLUSTER_NODE_ID`. A malformed explicit index disables placement.
On hybrid CPUs the plugin prefers the highest performance class reported by Windows
or the Linux `cpu_core` list. A single uniform cache group needs no affinity changes.

Placement requires enough distinct cores in one group, a valid index and a
complete set of named `HkThread_` workers. Windows hosts with multiple processor groups
skip placement. Check the server log for the selected CPU IDs. Disable `PinHavokThreads`
and restart if an external scheduler already assigns individual threads.

The minimum is 2 rather than 1, because a pool of one is *not* single threaded
physics. The Havok worlds are still created and initialized for multithreading
(`HkWorld.InitMultithreading`) and still stepped through the multithreaded path
(`StepSimulation` with `multithreaded: true`, or `InitMtStep` / `ProcessAllJobs` /
`FinishMtStep` on the job queue), so a single worker pays all of the job dispatch and
waiting with nothing to overlap it with. Physics without threading is a different
switch entirely — `MyFakes.ENABLE_HAVOK_MULTITHREADING`, which the game exposes to
admins through `MyPhysics.SetScheduling` and which also decides how the worlds
themselves are created. Havok's own way to run the multithreaded code path on the
calling thread alone would be a pool of zero, but `HkJobThreadPool` hands the count
straight to the native library, so nothing on the managed side can establish what the
shipped build does with 0 or 1 without guessing.

Turning the physics fix off leaves the game's own sizing alone.

The upper end is capped by Havok itself, not by the plugin. Measured on a 16 logical
processor host, with a Star System world loaded and the worker threads counted by name
(`HkThread_1..N`):

| Setting | Havok worker threads |
| --- | --- |
| Physics fix off (the game's own sizing) | 7 |
| Earlier Auto implementation requesting 16 | 11 |
| Manual 24 | 11 |
| Manual 3 | 3 |

So the shipped library has an internal maximum of its own — 11 workers plus the calling
thread — and a number above that is neither an error nor an improvement, it simply stops
making a difference. The resolved count is logged at the DEBUG log level when the world
loads, which is the way to see what a setting actually asked for.

### Clients and standalone servers

Auto asks for one worker per *physical* core, minus one so the main thread keeps a
core of its own, capped at 6 — on an 8 core / 16 thread host, 6 workers. Physical rather than
logical on both platforms: the pool's workers spin between jobs, and a spinning worker
shares the execution units of its hyper-threading sibling, so counting siblings as
cores inflates the pool without adding throughput.

The physical count comes from the operating system. On Linux it is the number of
distinct hyper-threading sibling groups in
`/sys/devices/system/cpu/cpu*/topology/thread_siblings_list`, with the "physical id"
plus "core id" pairs in `/proc/cpuinfo` as a fallback for kernels and containers which
do not expose the topology in sysfs. On Windows it is the number of
`RelationProcessorCore` records returned by `GetLogicalProcessorInformationEx` — the
`Ex` function rather than `GetLogicalProcessorInformation`, because the latter only
describes the first processor group and so stops at 64 logical processors. When
neither can be read the logical count stands in for it.

Auto never asks for more than 6 workers, on the client and on the server. Several
servers often run on one host, as cluster nodes or as separate Magnetar instances
started by Quasar or any other automation, and each pool's workers spin between jobs,
so pools sized to the whole machine fight over the same cores. The cap limits that
contention without per-host tuning. A physics-heavy world
that has a host to itself can still ask for more with **Manual**.

The Linux side is where an oversized pool was measured to hurt, because there the game
runs the Windows build of Havok through the native wrappers and the workers wait on
emulated Win32 events and semaphores (ntsync).

How far down the count should go is load dependent, and a heavily jointed scene wants
fewer workers than this. Measured in the "Many Lifters Slowness" test world, a lattice of 602 small grids resting on each other with
1206 landing gears and 116 turrets, headless Linux client on an 8 core / 16 thread
host, simulation speed at idle with the lattice awake:

| Havok workers | Sim speed | Frame time |
| --- | --- | --- |
| game's own sizing (7) | 0.57 | 30 ms |
| 11 (asking for 16) | 0.55 | 30 ms |
| 8 | 0.55 | 30 ms |
| 6 | 0.60 | 28 ms |
| 4 | 0.62 | 27 ms |
| 3 | 0.65 | 26 ms |
| 2 | 0.72 | 23 ms |

The other direction was checked too: 300 independent 21 block grids pasted at once
and falling onto a planet, where a big pool could in principle solve the islands in
parallel, ran at the same simulation speed with 2 workers as with 11 (median frame 2.6
against 4.6 ms, 90th percentile 14 against 16 ms).

Two workers gave the best result on the lattice. Cluster nodes already request two
in Auto mode on both Linux and Windows. On clients and standalone servers, compare
Manual with Auto on a representative world. The lattice measurements cover Linux only.

Until this was reworked the same thing was done by a transpiler on `MyPhysics.LoadData`
which wrote an `int` into a `Nullable<int>` local — invalid IL, which is why it had to be
disabled on .NET Core, where it corrupted memory during world load. So on any current
(.NET) client or server the thread count fix did nothing at all until now.

## Optimized MyClusterTree.ReorderClusters

Replaced an O(N*M) algorithm with one of better time complexity. Improves the load
time of servers with many grids and potentially reduces lag as ships move around.

## Physics cluster padding

Performance Settings on the client and the server's `PhysicsClusterPadding`
option accept 500–10,000 m. Both default to 500 m, the padding the planet
cluster reserve below needs; the game's own value is 10,000 m. A client config
saved by an earlier version with 10,000 m loads as 500 m, other saved values
stay, and 10,000 m set again in the settings after that stays too. A server config stores only changed values, so one
that never set the padding gets 500 m too. The padding applies around
each body during the game's normal cluster placement and reorder. Smaller
values can create more, smaller worlds. Existing worlds use the new size rules the next time their placement changes.

In multiplayer a Performance client asks the server for its setting. A reply
from a Performance server overrides the slider's saved value for that
session. The client refreshes the override every five seconds so a live
server setting change or backend switch takes effect. On disconnect, or
after 15 seconds without a valid reply, the client uses its own setting again.

Smaller is not always faster. A cluster reaches only about the padding past its
bodies, so a fast body leaves its cluster and starts a reorder more often: every
0.5 s at 1 km/s with 500 m, against every 10 s with the game's 10,000 m. Each
reorder touches fewer neighbors, but the net effect has only been measured on a Trade
Lanes departure, where 500 m still reordered the 120-grid crowd on both legs.
Raise it if a test of your own world shows a gain and you don't need the
planet cluster reserve.

A server running Performance answers with its configured padding even when its
plugin is otherwise disabled, so its clients follow the server. A client that
joins builds its first clusters with its own setting while the world loads, and
those keep their layout until their next reorder.

### Reserve space for the next planet collision tile

`ReservePlanetClusterSpace` is experimental. It defaults to on in single player
and games you host, and off on dedicated servers. Only the host controls
the reserve. Restart after changing it. At 500 m padding, a new planet collision
tile can force a physics world to rebuild and wake every resting grid.
If a single world with at least 32 grids already needs that rebuild,
the option leaves room for one more 1,024 m tile in the direction of
travel. A ship approaching from that side can join the world sooner.
The first rebuild and actual merges can still wake the entire world.

The host skips the extension if another world is within 2 m of the
proposed bounds, a static body would change ownership or the result
exceeds the game’s size limit. After a successful extension it batches
terrain edits for the next game update. Sleeping grids in edited collision
cells can wake. A group held by `SleepSupportedGrids` wakes only if a
member’s bounds meet the edited voxels or their collision margin.
Removing the physics world discards any pending edits.

## Cached MyGridConveyorSystem.Reachable

Caches the result of `Reachable` calls, because they are very numerous for grids
with long conveyor networks (capital ships, production bases). There is a separate
cache per logical grid group. The two directions between a pair of blocks are cached
separately, because a sorter lets items through only one way. Grids joined by a connector
in trading mode are in different logical groups; the game searches for those every time.

Cache invalidation conditions:

- block added/removed to/from grid if the block has conveyor ports
- grid split/merge
- grid ownership change
- connector lock/unlock or config change
- a conveyor line starts or stops working, for example when the grid gets or loses power,
  or when a tube or a block on the line is damaged, ground down or removed
- grid added/removed to/from logical group

It eliminates most of the lag when players enter/leave cockpits or cryopods. It
also reduces the conveyor overhead while loading large production grids. It may
have a slight impact on simple grids with short conveyor systems due to the
additional overhead of building and using the cache, however this overhead should
be negligible.

### Cached master assembler lookup

Part of the same option. An assembler in cooperative mode looks for a master on
every production tick with `MyAssembler.GetMasterAssembler`: a breadth-first walk
over the whole conveyor network under the global pathfinding lock, filtered to the
reachable assemblers with a friendly owner, shuffled, then the first one with a
non-empty queue wins. The parallel item transfer computations take the same lock,
so on a production base the main thread mostly waits in this method. In the
"Conveyor Test Heavy" test world (855 cooperative assemblers, about 5000 conveyor
blocks on one merged grid) it was 40% of the main thread's simulation time at
idle.

The walk depends only on the conveyor network and on block ownership, so its
result, the list of reachable assemblers, is cached per assembler for five
seconds. The random choice and the checks on the candidates (not disassembling,
not a slave, non-empty queue) still run on every call. The entries are discarded
at once by every event which invalidates the reachability cache above. Faction
relation changes are only picked up when an entry expires, up to five seconds
later.

Measured on that test world with the plugin's other fixes on, main thread frame
time at idle went from about 2.9 ms to 2.4 ms, and the lock contention seen in the
profiler dropped by two thirds. Cache hit rate 80 to 90%.

## Conveyor searches without locks

Option `FixConveyorSearch`, on by default. `ConveyorSearchPatch.cs`, `PathSearch.cs`
(SE-2594).

Every conveyor search of `MyGridConveyorSystem` walks the conveyor graph breadth first with
a `MyPathFindingSystem<IMyConveyorEndpoint>`. The game keeps one of those per thread, so
the `lock (Pathfinding)` around each search never waits. The waiting happens one level
down: the search marks the endpoints it has visited with a timestamp in each endpoint's
`MyPathfindingData`, and that timestamp is stored per thread in a `Dictionary<Thread, long>`
under a lock on the endpoint. So every visit of every search takes a lock, and searches on
several threads at once wait for each other on every endpoint they share. In the profiles
of SE-2588 all of it shows as `Monitor.Enter` under `MyPathFindingSystem.Enumerator.MoveNext`:

- "Shroom - Heavy conveyor system" (DS, 143 mods): the Nanite Control Facility mod checks
  gas connections with `ComputeCanTransfer` on the main thread and on worker threads at the
  same time; the main thread spent 1.1 to 2.2 ms per tick waiting, plus stalls of 300 ms
  and more every few seconds.
- "Conveyor Test Heavy" (DS): the main thread's `MyAssembler.GetMasterAssembler` waits for
  the conveyor endpoint mapping that the game recomputes on worker threads
  (`GetPushElementsForBlock`).

`PathSearch<V>` is the game's enumerator rewritten with its own visited set, pooled per
thread, so it takes no lock and never touches `MyPathfindingData`. It visits the vertices
in the same order and calls the vertex filter and the traversal predicates on the same
vertices and edges in the same order. The patch replaces every method of
`MyGridConveyorSystem` that searches with the shared enumerator: `ComputeCanTransfer`, both
`Reachable` overloads, `AppendReachableEndpoints`, `FindReachable`,
`FindReachableInverted`, `ConveyorSystemItemAmount`, `GetPullElementsForBlock` and
`GetPushElementsForBlock`. They set the same thread static traversal state (player, item,
inverted conductivity) as the game. `ComputeCanTransfer` stops at the first endpoint found
instead of collecting all of them. The prefixes run after the reachability cache of
`FixConveyor` and leave its cache hits alone. Mods and other plugins reach the same
methods through `IMyInventory.CanTransferItemTo`, `IsConnectedTo` and `TransferItemTo`,
and Unified Storage calls `ComputeCanTransfer`, `Reachable` and `FindReachable` directly.

How it was checked:

- `PathSearchTest` compares `PathSearch` with the game's own `MyPathFindingSystem` on 4000
  random graphs with one-way and broken edges, blocked vertices and edges and output
  filters: the same vertices in the same order and the same predicate calls.
- `Tools/ConveyorSearch/rig.py` and `client_test.py` load a world with the conveyor probe.
  In one tick the probe runs a sample of all the queries above with the option off, then
  on, and compares every result. Dedicated server: Conveyor Test Heavy (10669 endpoints)
  448,200 results and Shroom (143 mods, 9531 endpoints) 298,800 results, no difference.
  Offline client, Conveyor Test Heavy, with `FixConveyor` off and on: 224,100 results
  each, no difference. The same queries took 25 to 40% less time on one thread.
- Item flow: Conveyor Test Heavy on a dedicated server for 11 minutes with the option off,
  on and off again. The inventory totals of every item type, taken every minute, were
  identical in all three runs.

Timing, `Tools/ConveyorSearch/ab.py`: Shroom on a dedicated server, 5 runs with the option
off and 5 on, interleaved, each measured for 3 minutes after 90 s of warm-up, the server
pinned to cores 0-3,12-15. These are provisional: the host ran other tests at the same time
(load up to 42 on 24 threads). The final numbers are for SE-2608.

| | option off | option on |
| --- | --- | --- |
| 10 s windows with a tick over 100 ms (of 18) | 10 to 14 | 0 to 4 |
| longest tick | 332 to 1668 ms | 79 to 122 ms |
| main thread busy time per tick, median of runs | 10.6 ms | 9.4 ms |
| simulation updates per second | 46.8 to 58.3 | 58.6 to 60.0 |

The stalls are gone; the average busy time changes much less, because most ticks did not
wait before either.

## Toolbar block group actions

While the player sits in a cockpit, the game refreshes every item of its toolbar
on every frame. An item which is a block group (`MyToolbarItemTerminalGroup`)
rebuilds the group's block list and collects the terminal actions valid for the
group, which walks every block of the group and every component of every block.
For a group of hundreds of blocks (all refineries of a base, all lifters of a
carrier) that is milliseconds per frame, paid only while the seat is occupied,
which is exactly when the player notices. The result changes only when a block is
added to or removed from the group.

The fix caches the collected actions per toolbar item for one second, keyed by a
fingerprint of the group's block list, so a change to the group is picked up on
the next frame regardless of the cache age. The enabled state, icons and value
text of the item still refresh on every frame from the live blocks. An action
which appears or disappears without the membership changing (a rare kind of
action, enabled by block state) can lag by up to a second. Client only, since a
dedicated server never updates toolbars.

Measured in the "Conveyor Test Heavy" test world in a flight seat whose toolbar
holds four groups of several hundred blocks: main thread frame time while seated
went from about 5 ms to 2.4 ms, the same as standing next to the seat. Cache hit
rate 98%.

## Inventory mass updates

Option `FixInventoryMass`, on by default.
`InventoryMassPatch.cs` (SE-2598).

Every inventory change on a grid (`MyCubeBlock.Inventory_ContentsChanged`) schedules
`MyCubeGrid.UpdateInventoryMass` for the end of the tick. That recomputes the mass properties of
all inventory blocks on the grid in `MyGridShape.UpdateMassFromInventories`: for each block it
reads all its inventories, asks Havok for the mass properties of a box of that mass
(`HkInertiaTensorComputer.ComputeBoxVolumeMassProperties`, a native call) and finally combines
all of them with the grid's own mass. On a production station with thousands of refineries and
assemblers almost every update redoes thousands of boxes that did not change. In the SE-2588
profile of "Conveyor Test Heavy" 90% of the time was in that per-block loop
(`CollectBlockInventories`), the combine itself was negligible.

The patch keeps each block's box and makes a new one only for blocks whose inventory changed
since the last update, whose inventory component was added or removed, or that moved (merge).
Cockpits and cryo chambers are always redone, for the pilot's mass. The boxes go into the same
Havok combine call in the same order as the game's, so the result is the same bit for bit, and
the rest of the method (the 5% update threshold, applying the mass to the rigid body) is the
game's code. On multiplayer clients the synced inventory mass raises the same event, and clients
do run this update: there ships are fixed bodies, which the game's guard lets in.

It applies to Legacy and Interim on every OS, to dedicated servers and to offline, hosted and
multiplayer clients. Measured on Linux with .NET 10 only.

Static grids get the same treatment instead of being skipped. Their mass looks unused, but the
game moves a static grid's center of mass to the center of its inventory, and that is read by
`IMyShipController.CenterOfMass` in scripts, by seeker missiles aiming at the grid, by the grid's
gravity sampling and by a ship sharing an inertia tensor with it through a rotor, hinge or piston.
Skipping them would have saved about 0.1 ms more per tick on the test world below.

How it was checked (Linux, Interim, sirius):

- `Tools/InventoryMass` probe, with the option on: at each step it computes every grid's mass
  properties both ways at the same moment, the patch's from its kept boxes and the game's from
  scratch, and compares all fields bit for bit. Dedicated server, Conveyor Test Heavy with
  "Test Platform 1" (5356 inventory blocks, production running) as a station and converted to a
  ship: 4 grids compared 136 times during the timing runs below and 12 times in each scenario
  run, no difference. Offline client: the same in each scenario run, no difference.
- Scenario, `--scenario`, run with the option off and on and compared with `compare_steps.py`:
  fill and empty containers on the station, convert it to a ship, fill and empty it, a pilot
  entering and leaving a cockpit (client), convert back to a station, convert the cockpit grid
  to a station and fill its cockpit, then share its inertia tensor with the grids its rotors
  connect. Mass, center of mass, inertia, `GetCurrentMass` and the full mass properties of every
  grid after every step are identical, on the server and on the client. The one exception is the
  rigid body inertia of the ship sharing a tensor with the rotating cockpit grid, which differed
  in its last digit in some runs with the option on (and in one of two such runs not at all).
  Every input to it was identical; the game computes shared tensors on worker threads from the
  current rotor positions, so the result depends on timing.

Timing, `Tools/InventoryMass/ab.py`, provisional (sirius, not exclusive, cores 0-7): Conveyor
Test Heavy on a dedicated server, interleaved runs, 150 s each after 30 s of warm-up. `mass` is
the time in `UpdateInventoryMass` per tick, summed over the threads running it.

| Conveyor Test Heavy | option off, min / median | option on, min / median |
| --- | --- | --- |
| `mass` ms/tick, the platform as a station (5 runs each) | 0.311 / 0.548 | 0.062 / 0.089 |
| main thread busy ms/tick, station | 1.151 / 1.669 | 0.975 / 1.202 |
| `mass` ms/tick, the platform as a ship (3 runs each) | 0.310 / 0.337 | 0.060 / 0.060 |
| main thread busy ms/tick, ship | 1.929 / 1.982 | 1.705 / 1.707 |

In the game one update of the platform takes 2 to 3 ms and runs every 6 ticks or so; the kept
boxes cut it to about 0.4 ms. What is left is the walk over all inventory blocks and the
Havok combine, which still grow with the block count.

## Deleting large grids

Option `FixGridDelete`, on by default. `GridDeletePatch.cs` (SE-3385).

The game deletes a grid in one frame (`MyEntities.DeleteRememberedEntities`). The blocks of a grid
have handlers in events they share, and each block removes its own: `Delegate.Remove` searches the
event's list and copies it. With a list that has an entry for each block, the time and the garbage
grow with the square of the block count. Three lists are that long:

| Event | Entries | Where |
| --- | --- | --- |
| `ComponentAdded` and `ComponentRemoved` of the grid's component container | one for each block with an entity (`MyHierarchyComponentBase`) | client and server |
| `IsPoweredChanged` of the grid's conveyor system | one for each conveyor endpoint | client and server |
| `MyClientCollection.ClientRemoved` | one for each terminal block of the world, one more for each text panel | server and hosting client |

The third one makes every deleted terminal block cost more the more blocks the whole world has, even
on a small grid.

The patch takes the block handlers out of the first two lists together, right before the game
unregisters the blocks of a grid that is deleted or merged into another one
(`MyCubeGrid.UnregisterBlocksBeforeClose`). Each block then finds a list of a few entries. The
handlers of `ClientRemoved` that belong to terminal blocks go into a dictionary behind a single entry
of the event. They are still called when a client leaves, but in no particular order. Each of them
only closes a text window its client had open.

The deletion still happens in one call, so the ids of the grid and its blocks are free when it
returns, as before.

Time and memory allocated to delete one station (Linux dedicated server, median of three runs):

| Blocks | Without the fix | With it |
| ---: | ---: | ---: |
| 4,800 | 139 ms, 77 MB | 69 ms, 9 MB |
| 9,600 | 400 ms, 464 MB | 240 ms, 21 MB |
| 19,200 | 1,312 ms, 2,213 MB | 566 ms, 45 MB |
| 30,400 | 2,687 ms, 5,560 MB | 1,110 ms, 76 MB |

`Tools/GridDelete/rig.py` measures this. It also checks that nothing of the grid is left, that a grid
can come back with the same ids in the same tick, that merged grids keep their handlers, and that a
client that leaves still closes its windows.

## Deleting projections

Option `FixProjectionDelete`, on by default on the server and off on the client.
`ProjectionDeletePatch.cs` (SE-3385). On a client a waiting projection, or the preview of a pasted
blueprint, stays visible until its turn.

The projections of a deleted base are all deleted in the frame after it. A projection is a grid with
all of its blocks, so a base with a dozen large blueprints stops the game for seconds.

The patch deletes one large projection per frame (small ones together, up to 2,000 blocks). The
others stay in the game's list of entities to delete for the next frame. Until then they are marked
for close, so they are neither updated nor saved.

Only projections wait. Another grid can come back with the same ids at any time, as on a cluster or
from a hangar, so its ids have to be free right after the deletion. When an entity made on another
thread is added in the same frame, the game empties the whole list first, and all projections go at
once as before.

Deleting 12 projections of 12,800 blocks (Linux dedicated server, `Tools/GridDelete/rig.py
--projections 12 --sizes 12800`): the longest deletion in one frame took 3,564 ms without the fix and
429 ms with it, 3.4 s in all over 12 frames.

## Eliminated excessive logging

`MyDefinitionManager.GetBlueprintDefinition` looked its dictionary up twice, and the
miss branch logged a "No blueprint with Id" message. For example it caused 11000 of
those messages logged every minute while players were running Isy's Inventory Manager
PB script. In addition to the extra CPU load it risked running out of disk space if
left unchecked. The transpiler rewrites the body to a single `GetValueOrDefault` call,
which removes both the second lookup and the logging. It runs with the memory
allocation fixes (`FixMemory`); there is no separate option for it.

## Disabled functional blocks in projected grids

Projected functional blocks are updated, which is a waste of time. Also due to bugs
some of them can even function, for example projected welders can weld in creative
mode if they are enabled in the blueprint.

To fix this, functional blocks are disabled on preview grids with no physics, which
are the projected grids. It happens only once when the functional block is added to
the scene in order to avoid a constant CPU overhead. Hidden physics-less grids
spawned by mods, like the camera grid of Scope Framework, are not preview grids, so
their blocks are left alone.

This fix has the visual side-effect of all functional blocks showing up as disabled
in the projection, so the players don't know in advance whether they will be enabled
once welded. The fix does not affect the welded state, only the visual feedback.
This applies only if the plugin is installed on the client side.

## Faster image loading with a newer ImageSharp

The game decodes PNG images with SixLabors.ImageSharp 1.0.0-beta0006 from 2019.
Every planet height map and material map (six 2048x2048 faces per planet, 16 bit
gray and RGBA), the terrain blend textures and every non-DDS mod texture go through
it, all via `MyImage.Load` in `VRage.Render`. The plugin ships ImageSharp 2.1.13
next to itself and decodes those images with it instead.

The newer library cannot simply be referenced: the game's copy is loaded early by
dotnet-compat and linux-compat, and on .NET (Core) a process holds one assembly per
simple name. The plugin therefore rewrites its copy with Cecil to a different
assembly name (`SixLabors.ImageSharp.Performance`, cached under the plugin's cache
folder per library version) and drives it through a small reflection layer, so the
plugin's own code never references either ImageSharp at compile time. A prefix on
the one `MyImage.Load` overload that the other two funnel into does the decoding;
if the library is missing or a decode throws, the game's own decoder runs.

The decoded pixels are byte-identical to the game's decoder: the pixel format
selection mirrors `MyImage.Load`, and every planet map shipped with the game was
checked by hashing the decoded arrays from the game's decoder, from this fix and
from an independent PNG reader. Height maps feed voxel generation, so anything less
would change terrain and desync a patched client from an unpatched server.

Measured on the Earth planet test world (79 planet map files, decoded on several
threads during world load), the planet map phase went from about 1.2 s to about
0.95 s and the per-file decode time dropped by roughly a third. The gain is modest
because the game's decoder, once dotnet-compat has fixed its stream handling for
.NET, is already reasonable at this; the fix mostly removes the remaining decoder
overhead and brings a maintained PNG decoder into the game.


## Asteroid voxel preloading on game start

**Needs restart.** `MySandboxGame.PerformPreloading` runs while the game starts, before
any world is loaded. Besides the vanilla sounds it walks every `VoxelMapStorage`
definition which can take part in procedural asteroid generation and calls
`MyStorageBase.LoadFromFile` on each, purely to warm the LRU cache inside
`MyStorageBase`. That happens whether or not the session will ever contain an
asteroid, and it is paid by the dedicated server as well as by the client.

The fix skips those loads. It is a lazy versus eager change and nothing else:
`LoadFromFile` *is* the cache lookup (a 512 entry LRU cache keyed by the file path
plus the material modifiers), so a caller which needs one of these storages later
loads it then and gets the same shared object the preload would have put there. The
only cost is that the load happens on first use instead of at startup, and the game
already has a weaker form of the same idea — the preload calls `ResetDataCache()` on
what it has just loaded when the platform reports `IsMemoryLimited`.

Two patches implement it. A prefix and a finalizer on `PerformPreloading` mark the
window in which the preload runs, and a prefix on `LoadFromFile` drops the loads
asked for inside that window, returning `null` — a value the preload already handles,
since `LoadFromFile` returns `null` for a definition whose file is missing. Only the
preload's own call shape is dropped (`cache: true, logInfo: false`, which no other
caller in the game uses), so a voxel load which happens to run on another thread
while the window is open is left alone. Everything a session actually needs still
loads normally.

Both patches must be in place before the game starts preloading, which happens
before `IPlugin.Init` on the client, so they are applied from the plugin's
`Preloader` through a hook on `MyInitializer.InvokeBeforeRun` — the same early
bootstrap the dedicated server already used. The number of skipped loads is logged
at the DEBUG log level when the window closes.

Measured on a headless Linux client (isolated Pulsar instance, this plugin and the
Remote API loaded), 99 storages skipped, RSS 30 seconds after reaching the main menu
and 60 seconds after a Star System world with procedural asteroids became active:

| | fix off | fix on |
| --- | --- | --- |
| Main menu | 3046 MiB | 2020 MiB |
| In the world | 6545 MiB | 5517 MiB |

About a gigabyte either way — the game never reclaims the preloaded storages, so the
saving survives into the session. Both runs loaded the world with no exceptions at
simulation speed 1.0, and both logged exactly one vanilla asteroid shape loaded from
`Content/VoxelMaps` while playing — with the fix on, that is the lazy path doing its
job.

The fix is ported from the `--bare-bones` mode of the Remote API plugin, where it was
first measured.


## Sending an edited planet to a client

**Needs restart.** A planet's voxel storage goes to every client that gets the planet in view
and doesn't have it yet. The game keeps the compressed storage cached until somebody edits the
voxels. After an edit, the next client that needs the planet makes `MyVoxelReplicable.Serialize`
call `MyStorageBase.Save`, which compresses the whole octree on the game thread. Every player on
the server feels that as a freeze. On planets with a lot of mining it takes more than a second,
and each drill stroke makes the cached copy invalid again.

`VoxelStreamPatch` takes only the uncompressed copy on the game thread. The game already writes
the packet in a parallel job, and the patch compresses the copy there. The client gets the same
voxels as before. Back on the game thread, the compressed copy goes into the storage's cache for
the next client, unless the voxels were edited in the meantime.

Taking the uncompressed copy still costs the game thread about a sixth of the time. Measured with
two heavily mined planets on a dedicated server (Linux, Ryzen AI 9 HX PRO 370):

| Planet | Uncompressed | Game thread, fix off | Game thread, fix on |
| --- | --- | --- | --- |
| EarthLike | 60 MB | 1,112-1,208 ms | 157-204 ms |
| Moon | 69 MB | 1,332-1,368 ms | 182-213 ms |

The option is `FixVoxelStream`: on by default in the client plugin, where it matters in multiplayer
games the player hosts, and off by default on dedicated servers. `Tools/VoxelStream` measures the effect.


## XML deserialization

The game reads worlds, blueprints, the world checkpoint and all definition files
(including those of mods) with the pregenerated XML serializers in the
`*.XmlSerializers` assemblies. Polymorphic elements, which means every cube block,
inventory, entity component and definition, are read one by one: `MyXmlSerializerBase`
calls `XmlSerializer.Deserialize` for each of them. Every such call creates a new
generated reader, and the runtime's `XmlSerializationReader.Init` calls the reader's
`InitIDs`, which adds every element and attribute name the whole assembly knows to the
XML reader's name table. That is 4941 names for VRage.Game and 2065 for
SpaceEngineers.ObjectBuilders, repeated for every block.

`InitIDs` only stores the strings `NameTable.Add` returns, and for the same name table
those are always the same atomized strings. All nested readers of one document share the
document's name table, so the fix runs `InitIDs` once per name table and generated reader
class, captures the result, and copies it into every later reader instead. The patch is a
transpiler on the runtime's `XmlSerializationReader.Init`, which reroutes its `InitIDs`
call; patching the generated `InitIDs` methods themselves would work too, but Harmony
takes about two seconds of every game start to rewrite their huge bodies. The captured
values are held in a `ConditionalWeakTable` keyed by the name table, so they go away with
the document.

The long `if (type == typeof(...)) else if ...` chains in the same generated code are not
a problem: they only handle values declared as `object`, which world files do not use.
They never ran while loading or saving the test worlds below.

Measured on a headless Linux client, same build with the fix off and on. Worlds loaded
from XML only (without their `.sbsB5`, which is how the game loads a world the first time
if it has none), the game's own `Loading duration`, first and second load in a session:

| World | fix off | fix on |
| --- | --- | --- |
| Conveyor Test Heavy (26 MB, 20810 blocks) | 12.2 s / 9.3 s | 5.9 s / 3.0 s |
| Many Lifters Slowness (52 MB, 699 grids) | 12.0 s / 11.6 s | 3.8 s / 3.4 s |

The CPU time of the XML parsing itself went from 11.3 s to 0.9 s and from 11.5 s to 0.7 s.
Normal loads, where the sector comes from the `.sbsB5` and only the checkpoint and the
definitions are XML, gain less: the median of four loads went from 5.6 s to 5.2 s and from
4.3 s to 4.1 s. The `.sbsB5` the game writes straight from the parsed XML sector was
byte-identical with the fix off and on for both worlds.

## Mesh lookups in the renderer

**Client only, needs restart.** The renderer finds the parts of its meshes through four
dictionaries in `MyMeshes`: `VoxelPartIndex`, `LodMeshIndex`, `PartIndex` and
`SectionIndex`. Their keys take the hash of the mesh from `MeshId.GetHashCode`, which
hashes its shared comparer object instead of the mesh. The hash is the same for every mesh,
so each lookup walks a chain as long as the number of meshes. `MyLodMesh` also casts the
hash shifted left by 16 bits to `ushort`, which is always zero.

It shows most at the end of loading a planet with extreme voxel quality, when the renderer
adds about 18,000 terrain cells in a few frames.

`FixMeshLookups` corrects `MeshId.GetHashCode` and the hashes of the three key comparers.
Equality is unchanged. It is a prepatch: the Preloader changes the IL before the game loads
`VRage.Render11`. A Harmony patch is not safe here, because .NET 10 can inline the original
hash into dictionary code compiled before the patch. The dictionary then mixes both hashes
and loses entries, which a test reproduced. If the game's code differs from the expected,
nothing is changed. The log says which at startup (`Mesh lookups: ...`).

Measured on Windows (SE 1.211.019, Ryzen 7 7800X3D, RTX 5080) with the same build and only this
option changed. An Earth Planet world without mods, extreme voxel quality. The wait is the time
from the end of the world load to the end of the loading screen, the pause is the longest one of
the game thread in that time:

| | fix off | fix on |
| --- | --- | --- |
| .NET Framework, wait (three loads each) | 64.6-66.7 s | 54.4-55.5 s |
| .NET Framework, pause (one load off, two on) | 10.0 s | 1.3-1.4 s |
| .NET 10, wait (one load each) | 34.2 s | 24.4 s |
| .NET 10, pause (one load each) | 11.5 s | 1.2 s |

The rest of the wait is mostly the meshing of the terrain, which this fix does not change.

The same lookups run whenever terrain is streamed in. Pauses over 0.5 s of the game thread while
the spectator camera flies 24 km over the planet at 600 m/s, one flight each:

| | fix off | fix on |
| --- | --- | --- |
| .NET Framework | 10 pauses, 13.1 s | 3 pauses, 2.4 s |
| .NET 10 | 9 pauses, 8.4 s | none |

## Ore detector query within the range

Option `FixOreDetector`, on by default. `MyOreDepositGroupPatch.cs`, `OreQuery.cs`,
`OreQueryCells.cs` (SE-1607).

An ore detector on the grid the local player controls queries the voxels around it every
100 frames, on worker threads. `MyOreDepositGroup.UpdateDeposits` takes the bounding box of
the detection sphere in 32 m cells and starts four `MyDepositQuery` jobs on its X and Y
halves. Each half is `low..low+n` and `low+n..low+2n` with `n = (high - low) / 2`, so the
middle column is read twice, and when `high - low` is odd the last column is never read.
`MyDepositQuery.DoWork` reads every cell of its quarter, corners included: one LOD2 content
read per cell, plus a LOD2 material read with `PreciseOrePositions` for every cell with
rock. The corners hold about half the cells of the box, and they put ore markers on the HUD
up to 1.7 times the range away.

The patch replaces `UpdateDeposits` with the same logic that splits the box into
`low..middle-1` and `middle..high`, and transpiles `DoWork` to call
`OreQuery.ProcessCellInSphere` instead of `ProcessCell`. That skips every cell with no point
within the range (an exact box to sphere distance), so every deposit within the range is
still found. The box is placed with the voxel map's rotation. Vanilla places it along the
world axes from `PositionLeftBottomCorner`, which reads the wrong part of a rotated voxel
map. The procedural asteroids are all rotated (`MyProceduralAsteroidCellGenerator`
gives each a random rotation), so off their center the vanilla detector misses ore within
its range and finds ore outside it. Planets have no rotation, so for them the box is the
same as before.

Measured with `Tools/OreDetector/client_test.py` on an offline headless Linux client,
"Automatic Ore Pickup Test" world, six Earth surface spots and the largest asteroid, fresh
detector components with the option off and on. The cell counts are exact. The times are
provisional: they come from a desktop that ran other tests at the same time, three runs
each. The final ones (an exclusive host, pinned to the performance cores, the minimum of at
least 5 interleaved runs) are for SE-2608.

| | cells read | job CPU per query (provisional) |
| --- | --- | --- |
| Earth, 50 m | 64-144 -> 44-53 | 3-7 ms -> 2-3 ms |
| Earth, 150 m | 1100-1584 -> 655-674 | 29-60 ms -> 19-29 ms |
| Earth, 250 m | 4352-5508 -> 2612-2637 | 102-188 ms -> 65-100 ms |
| asteroid, 250 m | 5524 -> 2627 | 197 ms -> 100 ms |

Every deposit cell within the range that vanilla found was found again, with the same
ores, at every spot and range. At one spot the patch found three more, in the column
vanilla never reads. The farthest marker at 250 m went from up to 370 m to at most 284 m.
At a point 117 m off the center of a procedural asteroid, at 150 m, vanilla found 34 of the
44 deposit cells within the range (and 3 outside it), the patch all 44.

## Ore detector data for mods

`OreModData.cs` (SE-2666), active with `FixOreDetector`.

The [Ore Detector GPS to Script](https://tasks.cometworks.se/tasks/SE-2666) mod lists the ores an
ore detector found as GPS lines in its custom info, for scripts. It reads the voxels of each
detector's range itself, on a worker thread, every 10 seconds. The game also scans for ore
detectors (the HUD deposit query), but only for the grid a local player controls or reaches
through antennas: in an offline or hosted game while the host sits in that grid, never on a
dedicated server. While that scan runs for the detector, this plugin gives the mod its deposits,
so the voxels are read once instead of twice. Otherwise the mod scans by itself, as without the
plugin, so a dedicated server behaves the same with or without it.

It needs `FixOreDetector`, because the vanilla scan reads a misplaced box on rotated asteroids,
and only the range fix reads the same cells as the mod.

The mod and the plugin meet through the mod API's message handlers, which are process-wide, with
delegates of whitelisted types only. The mod sends a setter on id `266616070001`, the plugin
answers with its query function, and also sends it on `266616070002` when it registers, in case
the mod asked first. The function takes the detector's entity id, a callback per ore and a done
callback, called on the main thread before it returns, and returns false when it can't serve the
query (`FixOreDetector` is off, the detector isn't working, or the game doesn't scan for it). The
mod scans by itself then.

## Precompiling game methods

The runtime compiles a method the first time it is called. Most game methods are first
called while the world loads, but some wait until something happens for the first time in
the session: the first spawned prefab, the first autosave, the first fight, the first NPC.
They are compiled on the game thread right then, often hundreds in one tick. On large worlds
that was 45-83 ms of JIT in a single update (see `Tools/JitProfile` and the SE-2584
measurements).

`PrecompileMethods` compiles them on a worker thread while the world loads instead. It has
two parts.

**The method list (.NET only, Interim client and Magnetar).** While the world runs, an
in-process `EventListener` on the runtime's JIT events (`JitRecorder`) collects every method
compiled for the first time: tier 0, minimally optimized, or fully optimized for the methods
the runtime does not tier. Tier-1, instrumented and OSR compiles are later versions of
methods which already ran, so they are left out, and so are dynamic and generic methods,
which can't be found again by metadata token. Recording starts on the first update after
the world loaded, so the methods of the first frames are included. The list is saved every
minute, because the dedicated server and the Linux client usually exit without unloading the
session.

The next time a world loads, a worker thread calls `RuntimeHelpers.PrepareMethod` on every
listed method when `MySession.OnLoading` fires, after the definitions and mod scripts are
loaded and before the entities. Methods of assemblies loaded later get a second pass once the
world is ready. `PrepareMethod` produces the same tier 0 code the first call would, without
running the method or its static constructor, and those methods then tier up as usual.

The list is `PrecompiledMethods/<client|server>-<hash>.methods` in the compilation cache
folder (`CompilationCacheRoot`). The hash covers the game build, this plugin's version and
the runtime, and each entry names its method by the MVID of its assembly and its metadata
token. A game update, a plugin update or a rebuilt mod assembly therefore never compiles the
wrong method: its entries simply stop resolving, and entries of a rebuilt assembly are
dropped when the list is saved. A list nothing wrote for 30 days is deleted. Several servers
sharing the cache folder merge their lists.

**Serializer warmup (both runtimes).** The list can't reach the protobuf serializers, which
protobuf-net emits as dynamic methods on first use, and the first spawn of a block type needs
its pregenerated XML reader. So the same worker thread does an XML and a protobuf round trip
of an empty object builder of every block type defined in the world (vanilla and mods), plus
the grid, the character and the root objects of a save (`MyObjectBuilder_Sector`,
`MyObjectBuilder_Checkpoint`, `MyObjectBuilder_SessionSettings`). The calls go to the
serializers directly, so the types whose empty object builder fails to serialize don't fill
the log.

On .NET Framework (Legacy) only the warmup runs: the runtime events go to ETW there, and an
`EventListener` never sees them. The worker took 0.5-1.1 s on 8 cores, during the load, for
2,600-14,000 listed methods plus 106 object builder types.

What stays on the game thread: generic instantiations, OSR compiles of long loops (5-12 ms
each, which no ahead-of-time call can move), methods new to this session, and whatever the
first frames call before the worker gets to it.

### Measurements

Linux, .NET 10, Magnetar DS and the headless Pulsar Interim client (no rendering), measured
with `Tools/JitProfile` on 8-core VMs that were not exclusive, so the tick times are
provisional; the JIT counts and times are not affected. 600 s of play per run. The DS ran
FunctionalScenario (12 mods, 537k blocks, 145 PBs), with nobody connected. The client ran
Annacska (vanilla, 74k blocks) and teleported to the next of its largest grids every 30 s.
"Off" is the same plugin build with `PrecompileMethods` false. The "on" runs replay the list
recorded by the runs before them (the first session after an update only records).

| | DS off (3 runs) | DS on (4 runs) | client off (3 runs) | client on (4 runs) |
|---|---:|---:|---:|---:|
| game-thread JIT during play | 287-323 ms | 114-154 ms | 391-444 ms | 175-247 ms |
| methods compiled on the game thread | 2,356-2,388 | 847-917 | 4,539-4,979 | 1,787-2,231 |
| ticks with game-thread JIT | 69-73 | 43-44 | 200-201 | 114-142 |
| JIT inside over-budget ticks | 208-247 ms | 56-99 ms | 136-155 ms | 41-82 ms |
| world ready after start | 36-39 s | 34-41 s | | |
| process JIT during load | 15.6-21.3 s | 13.9-18.1 s | 10.8-11.1 s | 11.0-12.9 s |

The off run with a 21.3 s load JIT was the first one in its folder, which also downloaded
the world's mods; the client's load time includes a second, XML load of the world and varies
too much to compare. The client's process JIT during load is up to 1.8 s higher with the
feature on: that is the worker's own compiling, on another core. The protobuf warmup of the save's root objects took a 22 ms compile off
the client's first autosave.


## Precompiling arriving grids

When a grid arrives, its block types may bring code that hasn't run yet in the session: a
block class the world doesn't use, its components, mod game logic. A grid streamed to a
client, pasted, spawned from a prefab or blueprint, projected or moved in from another server
is created by `MyCubeGrid.Init`, which for all of these runs off the game thread (on the
entity creation thread or a parallel task). The game thread then adds the grid to the scene,
and the first `OnAddedToScene`, update and terminal calls of each new class are compiled there.

`PrecompileArrivingGrids` (`GridPrecompiler`) hooks `MyCubeGrid.Init`. For each block
definition not seen in an earlier arrival of the session it takes the block class
(`MyCubeBlockFactory`), the components of the block's entity container definition and the game
logic classes attached to it (`MyScriptManager` entity scripts, so mod game logic too). A
worker compiles their methods while `Init` runs, with those of their base classes (down to
`MyCubeBlock`, `MyEntity` and `MyGameLogicComponent`), their nested classes (lambdas) and the
classes of their fields, one level deep. It goes level by level, so the block classes come
before what they reference, on a quarter of the cores (at most four threads), because a small
grid goes live about a quarter of a second after it starts to arrive. Everything is derived
from the object builder on the receiving side, so it needs no protocol change, and a server
transfer (such as a cluster handover) is covered like any other arrival. Both runtimes.

`RuntimeHelpers.PrepareMethod` has a catch on .NET: it silently compiles nothing for a method
that has no stable entry point yet, which includes every interface method implemented by a
final (non-overriding) method of a class, such as `IMyParallelUpdateable.UpdateFlags` or
`IMyControllableEntity.ControlContext`. That was 122 of the 200 methods of
`MyFlightMovementBlock`. Asking for the method's function pointer first creates the entry
point; `TypePrecompiler.Prepare` does that, and the method list of `PrecompileMethods` goes
through it too.

What stays on the game thread: generic instantiations, network and protobuf serializers, PB
scripts, grid systems and session components the walk doesn't reach, OSR compiles, and
whatever a grid calls before the worker gets to it.

### Measurements

Linux, .NET 10, `Tools/JitProfile` with `--spawn 8` on 8-core VMs that were not exclusive, so
tick times are provisional; the JIT counts and times are not affected. The probe spawns 8
prefabs that bring block types the world doesn't have, 20 s apart, alternating
`MyPrefabManager.SpawnPrefab` and `MyEntities.CreateFromObjectBuilderParallel`, and
`arrivals.py` sums the game thread's JIT in the 10 s after each. DS: FunctionalScenario (12
mods), nobody connected. Client: Annacska (vanilla), offline, no rendering. Three interleaved
off/on pairs each, `PrecompileMethods` on with an empty method list in both arms (first
arrivals of the session).

| | DS off | DS on | client off | client on |
|---|---:|---:|---:|---:|
| game-thread JIT after the 8 arrivals | 122-125 ms | 94-104 ms | 100-113 ms | 59-64 ms |
| methods compiled on the game thread | 1,617-1,643 | 1,017-1,033 | 1,197-1,212 | 602-607 |
| longest update | 74-81 ms | 75-87 ms | 189-195 ms | 180-220 ms |
| worker, per session | | 0.57-0.59 s, 23.8k methods | | 0.57-0.60 s, 24.1k methods |

The longest updates are the work of adding large grids to the scene, not the JIT, and don't
change. The first arrival, while the worker is busiest, can still show as much JIT as without
the feature; the later ones show most of the gain.

Client streaming (`rig.py stream`, on a shared host with a load of about 10): a vanilla DS on
Annacska with Direct Transport, and a headless client with Performance that joins it. The
server spawns the same 8 prefabs 1.5 km above the client's player and they stream to the
client. `arrivals.py` counts the client's game thread in the 15 s after each server spawn.
Three interleaved off/on pairs, the option set on the client only.

| client, streamed | off | on |
|---|---:|---:|
| methods compiled on the game thread | 5,636-5,852 | 4,603-4,616 |
| game-thread JIT | 347-470 ms (median 391) | 274-403 ms (median 312) |
| longest update | 30-41 ms | 20-52 ms |

Every pair has 21% fewer compilations on the game thread. The JIT time fell in two pairs; in
the third, the "on" run was slower per method all through on the busy host. Streaming gains
less than local spawns because about 2,550 of the methods still compiled are the serializer
accessors of the object builder classes (`MyObjectBuilder_*+…<>Accessor`). They compile while
the streamed grid is deserialized, before `MyCubeGrid.Init`, so this hook doesn't reach them;
the `PrecompileMethods` recorder lists them for the next session.

## Building grids in the background

A grid created with `MyEntities.CreateFromObjectBuilderParallel` (a pasted blueprint, a grid
placed with the cube builder, a prefab or encounter spawned by the game, a mod or a script) is
built by `MyCubeGrid.Init` on a parallel task, then added to the scene on the game thread. But
before every parallel entity update the game waits until all such inits are done
(`MyEntities.DrainOutstandingEntityInitWork`, Keen's fix for SE-31669: no init code may run
while a parallel update reads the entities). A large grid's init takes hundreds of
milliseconds, nearly all of it the physics shape (`RebuildGrid`, a `HkConvexVerticesShape` per
non-cube block) and `AddBlock`, and the game thread spends that time in the wait. The add to the
scene itself takes 10-25 ms for a 10k-block station.

`BackgroundGridInit` keeps Keen's rule and drops the wait. Grid inits from that path go to one
thread of their own (`Grid builder`), one at a time, since mods keep static state in block inits
that assumes one builder. Before a parallel update the game thread closes a gate (`InitGate`),
and the builder stops at its next safe point: before the next block is added to the grid,
before the next block's physics shapes are collected, before the next cube's edges are
updated. Each is between two blocks, where the builder holds no lock. The game thread waits
only until the builder got there, runs the update and opens the gate. So no init code runs
during a parallel update, as before, but the init goes on between the updates of the next
frames instead of stopping one frame. Other entities (floating objects, missiles, meteors)
keep the vanilla path and its short wait. Clients have no such wait for streamed grids (they
are built on the entity creation thread), so on a client the option helps local pastes and
spawns only.

The option applies at startup: taking the patches off at runtime could leave the builder in an
init with no gate closing around the next parallel update. On by default on clients, off by
default on servers; a server admin turns it on with `<BackgroundGridInit>true</BackgroundGridInit>`
in `Performance.cfg` or in the plugin's settings, then restarts.

### Measurements

Server, Linux (sirius, shared with other sessions at a load of 8-12, so not a clean bench),
Magnetar on the Annacska world, `Tools/JitProfile` with `--clone 3 --clone-repeat 3 --phases
--no-trace`: the probe adds copies of the world's three largest grids again, one every 15 s,
through `CreateFromObjectBuilderParallel`, and closes each before the next. Two runs per arm,
the median of the repeats without the first add of each grid.

| longest frame of the add | off | on |
|---|---:|---:|
| Pirate Base Large mk.2, 10,438 blocks | 443-510 ms | 40-46 ms |
| EarthEasyStation, 3,617 blocks | 137-141 ms | 29-50 ms |
| Drifting Pursuant mk.1, 1,283 blocks | 72-74 ms | 22-47 ms |

The frames away from the adds (median 1.6-1.8 ms off, 1.8-2.1 ms on) move with the host's load
between the runs, not with the option. What remains of an add on the game thread is the add to
the scene (`OnAddedToScene` of the blocks, render objects, physics) and the waits at the gate,
16-21 ms in total over the frames of a 10k-block build.

## Debug logging

The game's log has no level filter, so the plugin writes its debug lines only when the
`SE_PERFORMANCE_DEBUG_LOG` environment variable is set (to any value) when the game or the
server starts, or in a build with the `DEBUG` symbol. They include one line for every game
method each patch phase patched, which test runs use as proof. Without the variable the log
gets only the total per phase, like `Applied 104 patches (uncategorized patches)`.
