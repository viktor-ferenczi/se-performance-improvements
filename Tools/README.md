# Tools

Measurement tools for the plugin's features, such as running programmable block (PB) scripts on
a worker thread (SE-626) and the JIT work (SE-2584). They are not part of the plugin build. Linux
only so far.

## PbScan

Compiles PB scripts the way the game does (same wrapper class, implicit usings, references and
C# 6) and lists the game API members each one uses, from the Roslyn semantic model.

```bash
dotnet build -c Release Tools/PbScan
dotnet Tools/PbScan/bin/Release/net10.0/PbScan.dll <Bin64> <corpus> scan.json
python3 Tools/PbScan/aggregate.py scan.json members.tsv [details.json]
```

`<corpus>` holds one folder per script with its `.cs` files, for example Workshop downloads.
`details.json` is the Steam `GetPublishedFileDetails` answer for the same ids, used for names.
Scripts that no longer compile (removed API) are listed and left out of the counts.

## PbProfile

Times every PB run on an isolated Magnetar server.

- `build_world.py` puts Workshop blueprints whose PBs carry a program into a copy of a base world,
  1.5 km apart, with fresh entity ids, one owner, physics on and full batteries.
- `probe-plugin` is a source-only plugin. It times each `ExecuteCode` call (the whole run) and
  `RunSandboxedProgramActionCore` (the script alone), and writes per-run, per-frame and per-PB
  tables once the measured window ends.
- `rig.py` starts the server in a claimed test slot (`testing/parallel-test-work` in the
  workspace), optionally with this repo's Performance plugin and config options, and optionally
  takes a `dotnet-trace` sample profile in the measured window.
- `analyze.py` turns one run's tables into a Markdown summary: per-frame and per-run
  distributions, the share spent before the script starts, an estimate for N workers, the PBs
  that cost most and, with a trace, script code against game API time.

```bash
python3 Tools/PbProfile/build_world.py <base world zip> <blueprint folders...> --out worlds/PbProfile
PB_SLOT=<slot> python3 Tools/PbProfile/rig.py worlds/PbProfile --bench [--performance --option FixTerminal=true] [--trace 60]
python3 Tools/PbProfile/analyze.py ~/.se-test/<task>-ds0/probe --corpus <corpus> --titles details.json
```

Two probe settings test the script proxies (SE-1588), passed to `rig.py` in the environment:

- `PB_PROBE_LATE_ROOTS=1`: once the world is ready, takes off Performance's ScriptRoots patches,
  recompiles every PB and patches again, so every script exists before the patches, as when the
  plugin can only patch from `Init` after the world loaded.
- `PB_PROBE_STEPS="600:FixScriptProxies=false;900:recompile;1200:reload;1500:sighup"`: at those
  frames after the world is ready, sets a Performance option in the running server (as Quasar
  does), recompiles every PB, closes every grid with a PB and adds it again with new entity ids
  (as a paste does, SE-2665), or sends SIGHUP (Magnetar saves the world and reloads its config).

`quota_test.py` (the per-player PB quota, SE-1370) and `grace_test.py` (the run limit of a loaded
script's first runs, SE-2665) run `rig.py` case by case on the PB scheduler test world and print
PASS and FAIL lines; their docstrings list the cases.

The sampled split is approximate. .NET stops a thread for a sample at a GC poll, so time in leaf
frames without one is charged to the frame they return into. The stopwatch numbers from the
probe are exact.

## ConnectedShips

Ships joined by locked connectors (SE-798) on an isolated Magnetar server. `rig.py` holds the
server and client setup, in a claimed test slot (`testing/parallel-test-work` in the workspace),
with paths overridable by the `CS_*` variables it lists. `probe` is a source-only plugin driven
through files: it spawns and docks ships, gives input and reports what each ship is doing.

`rig.start()` runs the server through `run-test.sh se1 <GiB>` or, for benchmarks,
`run-bench.sh se1 <GiB>`. The default is 5 GiB. World reorder checks request 10 GiB.

- `test_connected.py`: the rule, settings kept, undocking, a static grid, gravity on a moon, crash,
  clean restart, the option. Prints PASS or FAIL per check.
- `mp_check.py`: a real headless client over DirectTransport flying the ships, run under the
  se-remote project (`uv run --project <remote>/skills/se-remote python mp_check.py`). The client
  also needs Bugfixes (`CS_BUGFIXES`).
- `test_terrain_flight.py <save folder>` runs the control and the terrain reserve
  on separate servers. It needs Python 3.11+, DirectTransport and the private
  filtered 97-grid Moon save from [SE-2778](https://tasks.cometworks.se/tasks/SE-2778).
  It verifies the sector hash before copying. The probe removes support under a
  sleeping cube during a flight and checks both collision tiles, the fall and
  distant sleepers. Without the save, run `dotnet test Tests --filter FullyQualifiedName~Planet`
  from the repository root for the eligibility, geometry and edit batching tests.
- `fight.py <option 0|1> [--no-bench-lock]`: how fast a group gets and how much force is lost.
- `settle_trace.py <option 0|1> <seconds> [--no-bench-lock]`: speed of a stopping group every 5 s.
- `docked_bench.py`: physics cost of ships docked to a static grid, fixed against forced dynamic
  (SE-797), without Performance. Alone on the machine.

### World reorders

The Dock Probe can trace a reorder and try keeping worlds with identical bounds and object IDs.
This experiment runs only in the probe. It skips plans with static entries and invalidates all
existing worlds on a voxel edit. It never sets a body to sleep. In an early version without the
voxel check, a cube kept sleeping in midair after its support was cut away.

Run from `Tools/ConnectedShips` with a unique `CS_TASK` and the usual `rig.py` paths.

```sh
python3 world_wakes.py
python3 world_wakes.py --terrain
python3 world_wakes.py --world /path/to/save
python3 world_wakes.py --world /path/to/save --approach 23254.5 125744.5 -114127.5
python3 world_wakes.py --compare replay-baseline.txt replay-retained.txt
python3 -m unittest test_world_wakes
```

Each live check starts two fresh local servers in turn. The first uses stock reorders. The
second runs the experiment during the trace. Both use 500 m padding. The default case checks
the rotor and connector links, simulated cockpit input, thrust and a collision after reorders.
The terrain case cuts the ground under a resting cube and requests a reorder 30 ticks later.
It checks the response to that reorder. A pass does not imply the cut alone woke the cube.

`--world` takes the exclusive benchmark lock. Supply a trusted standalone XML save with
scripts disabled, no Workshop mods, both checkpoint files and the sector file. The rig copies
it without binary caches into its disposable save directory. It requests five reorders of
the busiest world, 300 ticks apart. With `--approach` it instead spawns a ship at the given
world coordinates at tick 300 and sends it along negative X at 95 m/s. Pick a clear approach
to your world. The example uses a Moon shipyard copy.

The paths printed by the rig point to the traces. A `finish world=-1` line means the
probe could no longer find that world in the cluster tree when the batch finished.
Each frame ends with the step duration, grid contact callback count and active grid
counts by island, largest first. For temporary
objects from `EnsureClusterSpace`, `candidates` lists grids whose swept bounds match the
request. Scripted replays require matching requests. They fail unless fewer reorders wake
ten or more extra dynamic grids and both p95 and p99 step time fall. A real merge can
still wake the entire world. The probe leaves such merges to the game.

Approach traces are diagnostic only, including when read with `--compare`. The two runs
must start at the same point and have the same frame count and sample ticks. The report
shows the largest absolute difference in sampled X coordinates. Those samples cannot prove
the paths were equivalent, so a successful diagnostic prints no performance verdict.

Add `--detail` for a separate diagnostic run. Each `island` row lists dynamic grid IDs
before the reorder, how many were awake and how many received a contact callback on the
previous step. `nearest` is the minimum distance in meters from any member's bounds to a
planet content edit recorded since the previous traced reorder. The first traced reorder
includes edits from server startup and world loading. Untraced reorders leave that queue
intact. The probe pads the edited ranges like voxel physics and rounds out to whole 16 m
cells. Infinity means there was no recorded planet content edit in that interval.
`woken` and `contactedAfter` identify previously sleeping grids that woke in the reorder or
received a callback on the next step. Overlap alone cannot prove a contact. Absence of a
callback cannot prove it is safe to sleep. Recording callback IDs adds time inside the step.

## SolarPanel

Measurement probe for the solar panel output fix (`FixSolarPanel`). `probe-plugin` is a
source-only plugin, registered as a Magnetar or Pulsar dev folder (in Quasar: Configs, Developer,
Add dev folder, pick `SolarProbe.xml`, then tick it in the profile). Every 10 seconds it logs one
`SolarProbe:` line into the game log: whether the fix is applied at that moment (`on`, `off`, or
which of the two solar components has it), how many solar outputs were computed, how many of
those changed the output, and how many distribution recomputes there were and how long they
took. Toggle the fix live and compare the lines.

- `build_world.py <Empty World> --out <world>`: the game's Empty World with one static grid of
  1200 large solar panels facing the same way, turned so the sun starts 60 degrees from their
  normal and moves fast across them.
- `rig.py <world> [--option FixSolarPanel=false] [--seconds 600]`: an isolated Magnetar server
  in a claimed test slot (`SOLAR_SLOT`, see `testing/parallel-test-work` in the workspace) with
  Performance from this checkout and the probe; prints the probe lines and their means.
- `client_test.py <world> [--seconds 120]`: the same world offline on a headless Pulsar client
  with the client plugin, loaded through the Remote plugin. Needs httpx; `BIN64` names the game's
  `Bin64` on hosts where Pulsar can't find it.

## JitProfile

How much game-thread time the JIT costs once a world is loaded, and which methods cause it
(SE-2584), on a Magnetar server or an offline headless Pulsar client, .NET 10.

- `probe-plugin` is a source-only plugin (Id `jit-probe`). Around every `MySession.Update` after
  the world is ready it reads `JitInfo` for the game thread and the process and the GC pause
  total, writes one line per tick to `ticks.tsv`, a summary every 600 ticks to `probe.log`, and a
  `JitProbe` EventSource tick event that puts trace events into ticks. On .NET Framework the
  `JitInfo` columns are -1 and an ETW trace has to supply the JIT time.
- `rig.py server|client <world>` starts the server or client in a claimed test slot
  (`testing/parallel-test-work` in the workspace), with the probe and optionally Performance
  (`--performance`, `--option NAME=VALUE`), and records a `dotnet-trace` from process start until
  `--seconds` after the world is ready: JIT, loader, GC suspension, contention, exception and
  tiering events, and the runtime's multicore JIT (ProfileOptimization) events. The client
  renders headless at minimal quality (`--no-render` to skip), spawns its player through the
  respawn screen and, with `--tour S`, teleports it to the largest grids one after another. It
  has no Steam login, so it takes the world's mods from the Workshop folder or from a server run
  of the same world in the same slot. `--env NAME=VALUE` sets runtime knobs such as
  `DOTNET_TieredPGO=0`, `--write-profile` saves the multicore JIT profile at world ready (no exit
  path saves it on Linux) and `--keep-profile` lets the next run play it back.
- Grid arrivals (SE-2586): `rig.py --spawn N` makes the probe spawn N prefabs far out in space,
  one every `--spawn-every` seconds (20) from `--spawn-start` seconds (60) after the world is
  ready. It picks them greedily by the block types they bring that the world doesn't have yet,
  and alternates `MyPrefabManager.SpawnPrefab` with `MyEntities.CreateFromObjectBuilderParallel`.
  `arrivals.tsv` lists the arrivals; `arrivals.py LABEL=<probe dir> ...` sums the game thread's
  JIT and the longest update in the 10 s after each. Every run deletes the method list
  `PrecompileMethods` recorded before (`--keep-method-list` keeps it), so the runs compare
  first arrivals. `rig.py stream <world> --spawn N` measures streaming instead: a vanilla DS
  with Direct Transport and a headless client that joins it. The server's probe spawns the
  prefabs 1.5 km above the client's player, so they reach the client by replication, and
  `arrivals.py LABEL=<client probe>,<server probe>` lines them up with the client's ticks.
- `analyze.cs` (`dotnet run analyze.cs -- <trace> <out dir>`, also takes an ETW `.etl`) writes
  `report.md`: ticks over budget and the JIT share of them, JIT by phase, thread and tier
  (tier 0, OSR, instrumented, tier 1), JIT per minute of play, the ticks and methods with the
  most game-thread JIT, multicore JIT activity and runtime suspensions. `methods.tsv` lists every
  compiled method, `precompile.tsv` the game thread's first compiles after load (what SE-2585
  would compile at load), `ticks.tsv` every tick.

```bash
JIT_SLOT=<slot> python3 Tools/JitProfile/rig.py server <world dir> --seconds 900
JIT_SLOT=<slot> uv run --no-project --with httpx python3 Tools/JitProfile/rig.py client <world dir> --seconds 900 --tour 30
```

Run it with and without a change (`--performance --option ...`) and compare the reports. The
`JitInfo` totals and the trace's JIT events on the game thread agree within a few percent; the
trace adds the event overhead to the tick times, so use `--no-trace` for tick times alone. For
timing runs use `--bench` (the machine to itself) and `--cpus` to pin the game to the performance
cores, for example `--cpus 0-11` on a CPU whose cores 12 and up are efficiency cores.

### Grid adds (SE-2835)

The same rig measures what adding a large grid costs the game thread. `--clone N` makes the
probe add copies of the world's N largest mechanical groups again, each `--clone-repeat` times,
round robin, with new entity ids, and close each copy before the next add, so every add meets
the same world. `--phases` times the steps of an add per tick with Harmony probes (the
main-thread add: `OnEntityInitialized`, `OnAddedToScene` of the grid, its blocks and components,
physics, render objects; the next ticks' `UpdateOnceBeforeFrame` and physics step; the init on
other threads: `MyCubeGrid.Init`, `AddBlock`, `RebuildGrid`) into `phases.tsv`. `gridadd.py`
prints for each add the longest frame, the time over 16.7 ms and the time per phase, then the
medians per grid without its first add. `--sample` adds the CPU sampler to the trace, and
`hitches.cs` lists what the game thread did in the long ticks (`--root CallInitEntity` for the
init on other threads instead). In `stream` mode the server adds the copies above the client's
player and `gridadd.py <client probe> --server <server probe>` measures the client.

```bash
JIT_SLOT=<slot> python3 Tools/JitProfile/rig.py server <world dir> --seconds 200 --no-trace --phases --clone 3 --spawn-start 30 --spawn-every 15 [--performance --option BackgroundGridInit=true]
python3 Tools/JitProfile/gridadd.py ~/.se-test/<task>-ds0/probe [--phases]
dotnet run Tools/JitProfile/hitches.cs -- ~/.se-test/<task>-ds0/probe/trace.nettrace --over 25
```

## Allocations

Garbage per simulation tick (SE-2589), on an isolated Magnetar server (`rig.py`) or an offline
headless Pulsar client (`client_test.py`), both .NET 10 (Interim). `probe-plugin` is a
source-only plugin. Once the world is ready it skips `--warmup` ticks, measures `--ticks` ticks
and writes `result.tsv` and per-600-tick `periods.tsv`: bytes allocated by the process and by
the game thread alone, GCs per generation and GC pause time. The rigs print them per tick.
`--trace N` then records a `dotnet-trace` gc-verbose profile for N seconds, and `AllocReport`
ranks its allocation sites, split into the game thread and the rest with `--tid` (the probe logs
the game thread's id).

```bash
ALLOC_SLOT=<slot> python3 Tools/Allocations/rig.py <world> --label after [--vanilla] [--trace 30]
PERFORMANCE=<other checkout> ALLOC_SLOT=<slot> python3 Tools/Allocations/rig.py <world> --label before
ALLOC_SLOT=<slot> uv run --no-project --with httpx python3 Tools/Allocations/client_test.py <world> --label after
dotnet run -c Release --project Tools/Allocations/AllocReport -- <results>/trace.nettrace --tid <id> [--stacks MyObjectBuilder_Ore]
```

The probe also writes `state.tsv`, behavior counters to compare a fix with the code it
replaces: landing gear lock modes and searches, the mass, volume and items of all block
inventories and of the refinery outputs, thruster flame damage, the HUD's location markers and
a hash of every localized text. `ab.py` (SE-2592) runs the before/after A/B: each world with
the `--before` checkout and with this one, interleaved, `--repeats` times, optionally pinned
with `--cpus`, then prints min and median of each figure and which counters differ.

```bash
ALLOC_SLOT=<slot> python3 Tools/Allocations/ab.py --before <other checkout> --worlds <world>... [--side ds client] [--repeats 5] [--cpus 0-3,12-15]
```

Allocation counts can share the machine with other tests; GC pause times are only comparable
between runs on an otherwise idle machine (`--bench` on the server rig).

## SleepLocks

Measures the forced sleep checks that `ForcedSleepPatch` makes from parallel updates (SE-2601).
`probe-plugin` is a source-only plugin (`SleepProbe.xml`) that writes into `SLEEP_PROBE_DIR`:
`ticks.log` (tick rate, tick time and the main thread's busy time per tick, every 10 s) and,
with `SLEEP_PROBE_COUNT=1`, `calls.log`: the calls per tick of every game method whose
Performance prefix asks `ForcedSleepService`, how many ran on the main thread and from how many
threads. Counting adds prefixes, so leave it off in timing runs.

- `rig.py <world> --tag NAME [--perf DIR] [--count] [--option NAME=VALUE] [--seconds 600]
  [--cpus LIST] [--bench]`: an isolated Magnetar server in a claimed test slot (`SLEEP_SLOT`)
  with the probe and the Performance checkout `--perf` (default: this one). Results go to
  `~/.se-test/<task>-ds0/runs/NAME`.
- `ab.py <world> --name NAME --before DIR [--after DIR] [--runs 5] [--seconds 180] [--cpus LIST]
  [--bench]`: interleaved timing runs of two checkouts, such as a worktree of `main` and this
  branch; prints each run's main thread busy time per tick and the minimum and median per side.

## DsSkips

Rig for the safe zone loop fix (`FixSafeZoneLoop`) and the dedicated server sound emitter skip
(`FixDsSoundEmitters`), SE-2600. `probe-plugin` (Id `dsskips-probe`) times
`MySafeZone.UpdateBeforeSimulation` and `MyEntity3DSoundEmitter.Update` per tick, logs what each
safe zone contains, counts what the zone loops did, and with `DSSKIPS_PROBE_CHECK` compares the
entities each zone acts on, computed the vanilla way and from the fix's cache. With
`DSSKIPS_PROBE_STIR` it converts contained grids between static and dynamic, toggles zones and
blacklists a contained grid, so the cache has changes to follow.

- `rig.py <world> --tag NAME [--check 30 --checks 300] [--stir 120] [--option ...]`: an isolated
  Magnetar server in a claimed slot (`DSSKIPS_SLOT`) with Performance from this checkout and the
  probe. Prints mismatches (there must be none) and the log sizes.
- `client_test.py <world> --tag NAME [...]`: the same offline on a headless Pulsar client.
- `ab.py <world> --name NAME [--runs 5] [--cpus ...] [--bench]`: interleaved off/on runs; per
  run the zone loop, emitter and main thread time per tick, then min and median per side.

## InventoryMass

Inventory mass updates (`FixInventoryMass`, SE-2598) on an isolated Magnetar server or an offline
headless client, in a claimed test slot (`testing/parallel-test-work` in the workspace).

- `probe-plugin` is a source-only plugin. It logs every 10 s the time spent in
  `MyCubeGrid.UpdateInventoryMass` per tick and the main thread's busy time. With the option on
  it compares, every `--every` ticks, the patch's mass properties of each ship with the game's
  own computation from scratch, bit for bit. `--scenario` runs a fixed sequence instead: fill and
  empty inventories, convert the largest static grid to a ship and back, a static grid joining a
  shared inertia tensor, a pilot entering and leaving a cockpit (client only), and records the
  mass state of every grid after each step.
- `rig.py` (server) and `client_test.py` (offline client) start the game with this checkout's
  plugin and the probe; `compare_steps.py` compares the scenario of an option-off run with an
  option-on run; `ab.py` runs interleaved off/on timing runs and prints min and median.

```bash
MASS_SLOT=<slot> python3 Tools/InventoryMass/rig.py <world> --tag off --option FixInventoryMass=false --scenario
MASS_SLOT=<slot> python3 Tools/InventoryMass/rig.py <world> --tag on --option FixInventoryMass=true --scenario
python3 Tools/InventoryMass/compare_steps.py ~/.se-test/<task>-ds0/runs/off ~/.se-test/<task>-ds0/runs/on
MASS_SLOT=<slot> python3 Tools/InventoryMass/ab.py <world> --name ab --runs 5 --cpus 0-3,12-15 [--convert] [--bench]

## OreDetector

Checks the ore detector query within the range (SE-1607) in game, with `probe-plugin`
(source-only plugin, Id `ore-probe`) and a world with Earth and procedural asteroids, such as a
Star System start.

`client_test.py` loads the world offline on a headless Pulsar client. At six Earth spots and an
asteroid it runs fresh ore detector queries with `FixOreDetector` off and on, at 50, 150 and
250 m, and compares the deposit cells, the cells read and the job time (`compare.tsv`). It also
compares the two on a rotated asteroid. It prints PASS or FAIL lines and exits 1 on a failure, then the minimum and median job CPU per
query of each spot and range. For timing, `--reps N` repeats each query N times with vanilla
and patched interleaved, `--timing-only` skips the other checks, `--bench` takes the machine
through `run-bench.sh`, and `--taskset CPUS` pins the client.

```bash
ORE_SLOT=<slot> uv run --no-project --with httpx python3 Tools/OreDetector/client_test.py <world>
ORE_SLOT=<slot> uv run --no-project --with httpx python3 Tools/OreDetector/client_test.py <world> \
    --reps 5 --timing-only --bench --taskset 0-11
```

## LandingGear

Regression and timing rig for skipping idle landing gear lock searches (`FixLandingGear`,
SE-2596). `probe-plugin` (Id `gear-probe`) is a source-only plugin for Magnetar and Pulsar. It
writes into `GEAR_PROBE_DIR`:

- `modes.tsv`: every LockMode change of every landing gear and magnetic plate, by frame.
- `stats.tsv` and a `SUMMARY` line: searches, searches the fix skipped, shadow checks and
  violations, and per frame the time of `MySession.Update`, of the queued Havok queries
  (`MyPhysics.ExecuteParallelRayCasts`) and of `FindBodyParallel` itself.
- With `GEAR_PROBE_VERIFY=1` (default) every skipped search is repeated as a synchronous Havok
  box query with the game's own `CanAttachTo`, at the start of the next physics step, which is
  when the game runs the queued query. A lock target found there is logged as a `VIOLATION`. The
  searches the fix kept are checked the same way, as a control.
- With `GEAR_PROBE_SCENARIO=1` it unlocks and pushes ships, pushes free ships toward their
  neighbors and flips auto-lock every 5 s. It also copies 10 ships with gears to empty space,
  lets them fall asleep, then puts a static armor cube across each one's lock box (auto-lock on
  for every second ship), and later unlocks the gears and removes the cubes. Those entity ids are
  fixed, so two runs compare.

Scripts, in a claimed test slot (`GEAR_SLOT`, see `testing/parallel-test-work` in the workspace):

- `rig.py <world> --fix on|off [--scenario] [--no-verify] [--cpus LIST] [--trace S]`: an isolated
  Magnetar server with Performance from this checkout and the probe. `MAGNETAR` names the
  Magnetar install.
- `client.py <world> --fix on|off [--scenario] [--no-verify] [--cpus LIST]`: the same on an
  offline headless Pulsar client, loading the world through the Remote plugin.
  `GEAR_PULSAR_TEMPLATE` is the Pulsar folder the client folder is first made from.
- `compare.py <run A> <run B> [--slack FRAMES]`: compares the LockMode traces of two runs.
- `ab.py <world> [--reps 5] [--cpus LIST]`: interleaved off and on runs without the shadow check,
  min and median of the per-frame times. Final numbers follow the timing protocol: an exclusive
  host pinned to its performance cores, at least 5 repeats, the minimum reported.

## ThrusterDamage

Regression and timing rig for skipping empty thruster flame damage checks (`FixThrusterDamage`,
SE-2603). `probe-plugin` is a source-only plugin (`FlameProbe.xml`) that times the session
update, `ThrustDamageAsync` and `ThrustDamageShapeCast`, and checks every flame cast the fix
skips (fix on) or would skip (fix off) against the game's own Havok query: a skipped cast that
would have damaged something is a violation. With `--scenario` it puts 18 static test rigs far
from the world's ships, each with an ion thruster firing or idling at a target: a block of its own
grid, an armor cube, a cargo container or a character, at several distances.
It writes `damage.tsv` (every thruster damage dealt), `hits.tsv` (what the flames' queries found)
and `targets.tsv` (the targets' health every 10 seconds).

- `rig.py <world> --fix on|off [--scenario] [--replicate] [--disable] [--no-verify]`: an isolated
  Magnetar server in a claimed test slot (`FLAME_SLOT`). `--replicate` marks every grid as seen
  by a player: a server runs the flame checks every 100 frames only for grids near a connected
  player, and every 3600 frames or never for the rest. `--disable` skips the damage path, the
  most any fix could save.
- `client.py <world> --fix on|off [...]`: the same on a headless offline Pulsar client, loaded
  through the Remote plugin.
- `compare.py <run A> <run B>`: target health, damage dealt and query hits of two scenario runs.
- `ab.py <world> [--compare fix|disable] [--client] [--replicate] [--reps 5] [--cpus LIST]`:
  interleaved timing runs, min and median per side.

## IGC relay checks

`Igc/bench.py` starts a dedicated server on Linux x64 with 16 powered antenna grids in four
factions, each with a programmable block sending and listening for broadcasts. It needs this
checkout, Direct Transport under `$SE_WORKSPACE/se1/direct-transport` and the same server
paths as PatchCheck. Set `PATCH_SLOT` to a claimed slot.

```bash
python3 Tools/Igc/bench.py count
python3 Tools/Igc/bench.py off
python3 Tools/Igc/bench.py on
IGC_EARLY=1 python3 Tools/Igc/bench.py off
IGC_EARLY=1 python3 Tools/Igc/bench.py on
IGC_WORKERS=1 python3 Tools/Igc/bench.py on
```

With `IGC_EARLY=1`, the probe creates the main definition manager before Performance
applies its patches. It verifies that the same manager survives startup and checks both
dictionary comparers against the selected setting.

The counter run counts calls to each dictionary's hash function during IGC updates. For CPU
measurements use the off and on runs. The frame 500 line covers 300 updates, after warmup.
Divide `cpuNs` by `deliveries` for game-thread CPU nanoseconds per delivered message.
All 16 senders broadcast every frame. This synthetic load measures only the IGC update
on the game thread. The cost of culture-aware hashing can differ between Linux and
Windows, and the result does not predict total frame time on a live server.

The probe checks each sender and receiver pair before and after a faction rename, an ownership
transfer and a change to hostile relations. With `IGC_WORKERS=1` it then runs 16 PB scripts
on a four-thread scheduler and checks their reachability results and worker activity.

## IGC broadcasts between many drones

`IgcRelay` measures and checks `FixIgcBroadcasts` (SE-3473) with Performance from this checkout. Its
probe plugin spawns antenna grids with a programmable block each, all broadcasting on one tag in
every frame.

```bash
PATCH_SLOT=<slot> python3 Tools/IgcRelay/bench.py check [--settings default|live] [--fix on|off|late|unguarded]
PATCH_SLOT=<slot> python3 Tools/IgcRelay/bench.py cost [--settings default|live]
PATCH_SLOT=<slot> python3 Tools/IgcRelay/bench.py profile
```

`check` compares every answer of `MyAntennaSystem.CheckConnection` with a relay walk of its own, in
10,000 frames in which antennas, radii, owners, sharing, faction relations, places, docked grids,
laser links and proxy antennas change, and message callbacks switch antennas. It fails on a wrong
answer, and when the answers don't change or the walks are not shared. `--fix late` turns the
fix on in the running game. With `--fix unguarded` the callbacks get shared answers too, and the
check passes only if it finds those wrong. `cost` prints the CPU time of the delivery per frame for
10, 20 and 40 drones with the fix off and on in turns. `--settings live` adds the faction tag cache
and the script options that patch the same methods.

`Cluster/ghosts.py check|cost` does both on two nodes of a Quasar cluster, where drones connect
through grids of the other node. Run it from the `Test` folder of a cluster checkout, in its virtual
environment.

## Antenna

Regression and timing rig for the antenna refresh fix (`FixAntennaRefresh`, SE-2597).
`probe-plugin` is a source-only plugin. After every `MyRadioAntenna.UpdateAfterSimulation10` it
computes the antenna's broadcaster and receiver sets the way the game does and compares them
with the sets the antenna has, and checks that the found/lost bookkeeping left nothing behind.
Every 10 seconds it logs one `AntennaProbe:` line: whether the fix is applied, the number of
antenna updates and checks, the mismatches, the fix's refreshes and skips, the time spent in
antenna updates and in `MySession.Update` per tick, and what the stirring did.
`ANTENNA_PROBE_STIR=N` stirs the world: about every 2 s N grids with antennas move (ships get a new
velocity, static grids jump up to 300 m) and N antennas get a new radius, broadcasting or power
state, and about every 30 s one grid with an antenna is deleted. `ANTENNA_PROBE_CHECK=0` turns the comparison off for timing runs.

- `rig.py check <world> [--fix on|off] [--stir N] [--seconds 300]`: an isolated Magnetar server
  in a claimed test slot (`ANTENNA_SLOT`) with Performance from this checkout and the probe;
  prints the probe lines and PASS when no update differed.
- `rig.py ab <world> [--reps 5] [--seconds 120] [--cpus LIST] [--bench]`: alternates the fix off
  and on, without the comparison, and prints the minimum and median of the antenna update time
  and of `MySession.Update` per tick. `--cpus` pins the server with `taskset`.
- `client_test.py <world> [--fix on|off] [--stir N] [--seconds 300]`: the check on a headless
  offline Pulsar client with the client plugin, loaded through the Remote plugin. Needs httpx.

## ConveyorSearch

Checks `FixConveyorSearch` (SE-2594): the conveyor search results must not change, and the main
thread should wait less. `probe-plugin` is a source-only plugin (`ConveyorProbe.xml`) that writes
into `CONVEYOR_PROBE_DIR`: `ticks.log` (tick rate, tick time and the main thread's busy time per
tick in `MySession.Update`, every 10 s), `totals.tsv` (every item type's total over all
inventories, every minute) and, with `CONVEYOR_PROBE_PASSES=N`, `compare.log`: N passes that run
a sample of every patched query with the option off and on in the same tick and count the
results that differ.

- `rig.py <world> --tag NAME [--passes 3] [--option FixConveyorSearch=false] [--seconds 600]
  [--cpus LIST] [--bench]`: an isolated Magnetar server in a claimed test slot
  (`CONVEYOR_SLOT`) with Performance from this checkout and the probe. Results go to
  `~/.se-test/<task>-ds0/runs/NAME`.
- `rig.py <world> --tag NAME --power --seconds 60 --option FixConveyor=true`: regression check of
  the reachability cache of `FixConveyor` (SE-3378). The probe switches a battery off and on and
  compares `Reachable` with a search over the network; exits 1 when they differ. A small world
  is enough.
- `rig.py <world> --tag NAME --breaks --seconds 60 --option FixConveyor=true`: the same for
  connections that end (SE-3430): tubes, junctions and sorters damaged, ground down or removed, a
  grid split, pistons, rotors and connectors disconnected, blocks switched off. The last cases
  place and weld a block between two lines instead. Then pairs of containers are asked in both
  directions and both orders, through a sorter and across connectors (SE-3432). Takes about 5 min.
- `client_test.py <world> --tag NAME [...]`: the same offline on a headless `--no-render` Pulsar
  client with the client plugin, loaded through the Remote plugin. Needs httpx;
  `PULSAR_TEMPLATE` names the Pulsar folder to copy and `BIN64` the game's `Bin64` where Pulsar
  can't find it.
- `ab.py <world> --name NAME [--runs 5] [--cpus LIST] [--bench]`: interleaved timing runs with
  the option off and on; prints each run's main thread busy time per tick and the minimum and
  median per side.
- `flow.py <run dir>...`: the item totals of several runs at the last common minute.

## PendingStateSync

Times `FixPendingStateSync` (SE-2602) on a Magnetar Interim server (Linux) with headless
`--bare-bones` clients joining over DirectTransport, in a claimed test slot
(`testing/parallel-test-work` in the workspace). `rig.env` and `rig.py` hold the paths and ports;
override them in the environment. `probe-plugin` is a source-only plugin that logs every 10 s
the tick times and the replication server's work per tick: `FilterStateSync` and `SendUpdate`
ms, state syncs sent and requeued, objects created, and each client's dirty queue and objects
still loading. With `PROBE_CHECK=1` it also counts the state groups of loaded objects that are
dirty but in no queue, whose changes would never reach the client (lost, and stuck when lost
10 s earlier too), and how many of those the option still holds back (held).
`PROBE_CHECK_EVERY=N` adds a check every N ticks and logs the worst one of each 10 s line
(`lost_max`, `held_max`): entries held back for a short time slip between the 10 s checks.
Checking every tick slows the server to about 20 updates per second with 6 clients at the base,
so it is for functional runs only.

```bash
export SSS_SLOT=<slot> MAGNETAR=<Magnetar install>
Tools/PendingStateSync/clients.sh setup 6
PSS=1 Tools/PendingStateSync/ds.sh start <Conveyor Test Heavy world> && Tools/PendingStateSync/ds.sh wait
Tools/PendingStateSync/clients.sh start 6
python3 Tools/PendingStateSync/drive.py 6 240 <world>     # fly and teleport around the grids
python3 Tools/PendingStateSync/repstats.py ~/.se-test/<task>-ds0/tick.log
python3 Tools/PendingStateSync/ab.py <world> --runs 5 --cpus 0-7   # option off and on, interleaved
```

`ab.py` restarts the server and the clients for every run and has all clients arrive at the base at once a few
times per run, from 20 km away. It prints the `SendUpdate` and `FilterStateSync` ms per tick from
each arrival until the clients have every object, and how long that took, with min and median
per option. The clients are game processes too, so `run-bench.sh` can't guard a timing run:
use a host with nothing else running.

The functional check: every arrival of 6 clients at once has thousands of objects confirmed in
a few seconds, so lost state groups show up there if anywhere. It runs the option on only,
5 runs of 3 arrivals, and prints `lost` and `held` per arrival, which must be 0:

```bash
PROBE_CHECK=1 PROBE_CHECK_EVERY=1 python3 Tools/PendingStateSync/ab.py <world> --options on --runs 5 --cycles 3
```

## PatchCheck

Checks that Performance applies all its patches next to other plugins (SE-2649). `rig.py`
starts Performance from this checkout (or `--performance <dir>`) on an isolated, headless client
or Magnetar server in a claimed test slot (`PATCH_SLOT`), once alone and once with the `--with`
plugins, reads the patch counts Performance logs after each patch phase, and passes when both
runs applied every phase, found no conflicting code change and applied the same number of
patches.

```bash
PATCH_SLOT=<slot> python3 Tools/PatchCheck/rig.py client --with ~/ws/se/se1/plugins/bugfixes:BugfixesClient.xml:bugfixes
PATCH_SLOT=<slot> python3 Tools/PatchCheck/rig.py server --with ~/ws/se/se1/plugins/bugfixes:BugfixesServer.xml:bugfixes
```

## VoxelStream

Times what sending a planet to a client costs the game thread (`FixVoxelStream`, SE-3273). The probe
plugin calls the game's own `MyVoxelReplicable.Serialize` on every planet of the world: with
nothing cached, cached, after an edit, and with an edit while the packet is being made. It checks
that the packet holds the voxels as they were at the call and that the storage's cache is
current, then writes a PASS or FAIL line per step to `voxel_stream.log`. Load it as a dev folder
plugin next to Performance on a server with an edited planet, with the option turned on (servers
have it off by default).
