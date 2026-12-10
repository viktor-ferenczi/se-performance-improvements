# Tools

Measurement tools for running programmable block (PB) scripts on a worker thread (SE-626).
They are not part of the plugin build. Linux only so far.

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
- `PB_PROBE_STEPS="600:FixScriptProxies=false;900:recompile;1500:sighup"`: at those frames after
  the world is ready, sets a Performance option in the running server (as Quasar does),
  recompiles every PB, or sends SIGHUP (Magnetar saves the world and reloads its config).

The sampled split is approximate. .NET stops a thread for a sample at a GC poll, so time in leaf
frames without one is charged to the frame they return into. The stopwatch numbers from the
probe are exact.

## ConnectedShips

Ships joined by locked connectors (SE-798) on an isolated Magnetar server. `rig.py` holds the
server and client setup, in a claimed test slot (`testing/parallel-test-work` in the workspace),
with paths overridable by the `CS_*` variables it lists. `probe` is a source-only plugin driven
through files: it spawns and docks ships, gives input and reports what each ship is doing.

- `test_connected.py`: the rule, settings kept, undocking, a static grid, gravity on a moon, crash,
  clean restart, the option. Prints PASS or FAIL per check.
- `mp_check.py`: a real headless client over DirectTransport flying the ships, run under the
  se-remote project (`uv run --project <remote>/skills/se-remote python mp_check.py`). The client
  also needs Bugfixes (`CS_BUGFIXES`).
- `fight.py <option 0|1> [--no-bench-lock]`: how fast a group gets and how much force is lost.
- `settle_trace.py <option 0|1> <seconds> [--no-bench-lock]`: speed of a stopping group every 5 s.
- `docked_bench.py`: physics cost of ships docked to a static grid, fixed against forced dynamic
  (SE-797), without Performance. Alone on the machine.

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
