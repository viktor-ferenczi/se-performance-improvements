"""Antenna refresh rig (FixAntennaRefresh, SE-2597): loads a world on an isolated Magnetar server
(Linux) with the Performance plugin from this checkout and the antenna probe, and reads the
probe's 10 second lines.

Check run: every antenna's broadcaster and receiver sets are compared with a fresh computation
after each update. PASS when nothing differed.

    ANTENNA_SLOT=33 python3 rig.py check <world dir> [--fix on|off] [--stir N] [--seconds 300]

Timing run: alternates the fix off and on, N runs each, without the comparison, and prints the
minimum and median of the antenna update time and of MySession.Update per tick.

    ANTENNA_SLOT=33 python3 rig.py ab <world dir> [--reps 5] [--seconds 120] [--cpus 0-3,12-15] [--bench]

--stir N    about every 2 s move N grids with antennas (ships get a new velocity, static
            grids jump up to 300 m) and change the radius, broadcasting or power of N
            antennas; about every 30 s delete one grid with an antenna
--cpus      pins the server with taskset (timing protocol: the performance cores of an
            exclusive host)
--bench     runs under run-bench.sh (alone on the machine) instead of run-test.sh

Slot rules: testing/parallel-test-work/README.md in the workspace. The Magnetar install and the
Dedicated Server are the user's (MAGNETAR, DS64 override them; DS_CFG names the
SpaceEngineers-Dedicated.cfg to start from); nothing in them is written.
"""

import argparse
import os
import re
import shutil
import signal
import statistics
import subprocess
import sys
import time
import xml.etree.ElementTree as ET
from pathlib import Path

HOME = Path.home()
HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
WORKSPACE = Path(os.environ.get("SE_WORKSPACE", HOME / "ws/se"))
PARALLEL = WORKSPACE / "testing/parallel-test-work"
DIRECT_TRANSPORT = WORKSPACE / "se1/direct-transport"
MAGNETAR = Path(os.environ.get("MAGNETAR", HOME / ".config/Magnetar"))
DS64 = Path(
    os.environ.get(
        "DS64",
        HOME
        / ".steam/steam/steamapps/common/SpaceEngineersDedicatedServer/DedicatedServer64",
    )
)
PERFORMANCE_SERVER_ID = "454B0F55-C727-4DAB-B1A9-5AE6050A0932"

SLOT = int(os.environ["ANTENNA_SLOT"])
TASK = (HOME / f".se-test/slots/{SLOT}/owner").read_text().strip()
ROOT = HOME / f".se-test/{TASK}-ds0"
CONFIG = ROOT / "magnetar"
DATA = ROOT / "data"
LOG = ROOT / "server.log"
FIELDS = (
    "fix antennas updates checked setMismatch eventMismatch refreshes skips"
    " antennaUs sessionMs moved changed closed receiving broadcasting inRange radii why"
).split()
LINE = re.compile(r"AntennaProbe: " + " ".join(rf"{f}=(\S+)" for f in FIELDS))


def register_source(sources: Path, name: str, folder: Path, file: str) -> None:
    tree = ET.parse(sources)
    local = tree.getroot().find("LocalPluginSources")
    if local is None:
        local = ET.SubElement(tree.getroot(), "LocalPluginSources")
    # Another entry with the same manifest would load that folder's copy instead
    for plugin in local.findall("LocalPlugin"):
        if plugin.findtext("Name") == name or plugin.findtext("File") == file:
            local.remove(plugin)
    plugin = ET.SubElement(local, "LocalPlugin")
    for tag, value in (
        ("Name", name),
        ("Folder", str(folder)),
        ("File", file),
        ("Enabled", "true"),
    ):
        ET.SubElement(plugin, tag).text = value
    tree.write(sources, encoding="utf-8", xml_declaration=True)


def write_profile(ids: list[str]) -> None:
    folders = "".join(
        f"<LocalFolderConfig><Id>{i}</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"
        for i in ids
    )
    (CONFIG / "Profiles").mkdir(exist_ok=True)
    (CONFIG / "Profiles/Current.xml").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<Profile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        'xmlns:xsd="http://www.w3.org/2001/XMLSchema">'
        f"<Name>Current</Name><GitHub /><DevFolder>{folders}</DevFolder>"
        "<Local /><Mods /></Profile>\n",
        encoding="utf-8",
    )


def server_pids() -> list[int]:
    """Processes of this rig's server: every process whose command line names its config folder"""
    pids = []
    for proc in Path("/proc").iterdir():
        try:
            if (
                proc.name.isdigit()
                and str(CONFIG).encode() in (proc / "cmdline").read_bytes()
            ):
                pids.append(int(proc.name))
        except OSError:
            pass
    return pids


def stop(group: int | None) -> None:
    if group is not None:
        try:
            os.killpg(group, signal.SIGTERM)
        except ProcessLookupError:
            pass
    deadline = time.monotonic() + 60
    while server_pids() and time.monotonic() < deadline:
        time.sleep(1)
    for pid in server_pids():
        os.kill(pid, signal.SIGKILL)


def configure(world: Path, fix: bool) -> None:
    CONFIG.mkdir(parents=True, exist_ok=True)
    if not (CONFIG / "Sources").exists():
        shutil.copytree(MAGNETAR / "Magnetar/Sources", CONFIG / "Sources")
        shutil.copy(MAGNETAR / "Magnetar/config.xml", CONFIG / "config.xml")
    sources = CONFIG / "Sources/sources.xml"
    register_source(
        sources, "direct-transport", DIRECT_TRANSPORT, "DirectTransportServer.xml"
    )
    register_source(sources, "antenna-probe", HERE / "probe-plugin", "AntennaProbe.xml")
    register_source(sources, PERFORMANCE_SERVER_ID, REPO, "PerformanceServer.xml")
    write_profile(["direct-transport", "antenna-probe", PERFORMANCE_SERVER_ID])

    target = DATA / "Saves" / world.name
    shutil.rmtree(target, ignore_errors=True)
    shutil.copytree(world, target)
    template = Path(
        os.environ.get(
            "DS_CFG",
            HOME / ".config/SpaceEngineersDedicated/SpaceEngineers-Dedicated.cfg",
        )
    )
    text = template.read_text(encoding="utf-8")
    for tag, value in {
        "IP": "127.0.0.1",
        "ServerPort": 28000 + 10 * SLOT,
        "SteamPort": 29000 + 10 * SLOT,
        "ServerName": "Antenna rig",
        "WorldName": world.name,
        "PauseGameWhenEmpty": "false",
        "AutoRestartEnabled": "false",
        "IgnoreLastSession": "true",
        "RemoteApiEnabled": "false",
        "LoadWorld": target,
        # The DS applies its own session settings over the world's
        "ExperimentalMode": "true",
        "NetworkType": "steam",
    }.items():
        text, count = re.subn(
            rf"<{tag}>.*?</{tag}>|<{tag} />",
            lambda _: f"<{tag}>{value}</{tag}>",
            text,
            flags=re.S,
        )
        assert count == 1, tag
    (DATA / "SpaceEngineers-Dedicated.cfg").write_text(text, encoding="utf-8")
    for old in DATA.glob("*.log"):
        old.unlink()

    # The server plugin reads <UserDataPath>/Performance.cfg; options it lacks keep their defaults
    (DATA / "Performance.cfg").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<PerformanceConfig>\n'
        f"  <FixAntennaRefresh>{str(fix).lower()}</FixAntennaRefresh>\n"
        "</PerformanceConfig>\n"
    )


def probe_lines() -> list[dict]:
    # The lines go to the DS log and to the console, whichever has them
    found = [
        LINE.findall(p.read_text(errors="replace")) for p in [LOG, *DATA.glob("*.log")]
    ]
    return [dict(zip(FIELDS, line)) for line in max(found, key=len)]


def run(
    world: Path, fix: bool, seconds: int, env: dict, cpus: str, bench: bool
) -> list[dict]:
    """One server run; returns its probe lines after the first (which covers the load)"""
    stop(None)
    configure(world, fix)
    runner = "run-bench.sh" if bench else "run-test.sh"
    command = [str(MAGNETAR / "MagnetarInterim.bin")]
    if cpus:
        command = ["taskset", "-c", cpus, *command]
    process = subprocess.Popen(
        [
            str(PARALLEL / runner), "se1", "6", "--", *command,
            "-multiInstance", "-stableLogs", "-noimplicitmod", "-consent", "deny",
            "-config", str(CONFIG), "-ds64", str(DS64), "-path", str(DATA),
        ],  # fmt: skip
        cwd=MAGNETAR,
        env={**os.environ, "SE_DIRECT_TRANSPORT": "1", **env},
        stdout=open(LOG, "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    started = time.monotonic()
    wanted = seconds // 10
    try:
        # run-bench.sh may wait up to two hours for the machine to become free
        deadline = started + (7200 if bench else 0) + 1200 + seconds
        while len(probe_lines()) < wanted + 1 and time.monotonic() < deadline:
            if not server_pids() and process.poll() is not None:
                break
            time.sleep(5)
    finally:
        stop(process.pid)
    lines = probe_lines()[1 : wanted + 1]
    print(
        f"== fix={'on' if fix else 'off'} {len(lines)} of {wanted} lines after {time.monotonic() - started:.0f} s",
        flush=True,
    )
    return lines


def check(args) -> int:
    env = {"ANTENNA_PROBE_CHECK": "1", "ANTENNA_PROBE_STIR": str(args.stir)}
    lines = run(
        args.world.resolve(), args.fix == "on", args.seconds, env, args.cpus, args.bench
    )
    if not lines:
        print(f"FAIL: no probe lines; see {LOG} and {CONFIG}/info.log")
        return 1
    return summarize(lines, args.fix)


def summarize(lines: list[dict], fix: str) -> int:
    print("\t".join(FIELDS))
    for line in lines:
        print("\t".join(line[f] for f in FIELDS))
    totals = {f: sum(float(l[f]) for l in lines) for f in FIELDS[2:-1]}
    applied = {l["fix"] for l in lines}
    print(
        "total\t\t"
        + "\t".join(f"{totals[f]:.0f}" for f in FIELDS[2:8])
        + f"\tskip share {totals['skips'] / max(1, totals['refreshes'] + totals['skips']):.1%}"
    )
    ok = (
        totals["checked"] > 0
        and totals["setMismatch"] == 0
        and totals["eventMismatch"] == 0
        and applied == {fix}
    )
    print(
        f"{'PASS' if ok else 'FAIL'}: fix {','.join(sorted(applied))}, {totals['checked']:.0f} antenna updates"
        f" checked, {totals['setMismatch']:.0f} set and {totals['eventMismatch']:.0f} event mismatches"
    )
    return 0 if ok else 1


def ab(args) -> int:
    env = {"ANTENNA_PROBE_CHECK": "0", "ANTENNA_PROBE_STIR": str(args.stir)}
    results = {"off": [], "on": []}
    for rep in range(args.reps):
        for fix in ("off", "on"):
            lines = run(
                args.world.resolve(),
                fix == "on",
                args.seconds,
                env,
                args.cpus,
                args.bench,
            )
            if not lines:
                print(f"FAIL: no probe lines; see {LOG}")
                return 1
            mean = lambda f: statistics.mean(float(l[f]) for l in lines)  # noqa: E731
            results[fix].append((mean("antennaUs"), mean("sessionMs")))
            print(
                f"rep {rep + 1} fix={fix}: antennaUs/tick {mean('antennaUs'):.1f}  sessionMs/tick {mean('sessionMs'):.3f}",
                flush=True,
            )
    print("fix\truns\tantennaUs min\tmedian\tsessionMs min\tmedian")
    for fix, rows in results.items():
        a = [r[0] for r in rows]
        s = [r[1] for r in rows]
        print(
            f"{fix}\t{len(rows)}\t{min(a):.1f}\t{statistics.median(a):.1f}\t{min(s):.3f}\t{statistics.median(s):.3f}"
        )
    return 0


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("mode", choices=["check", "ab"])
    ap.add_argument("world", type=Path)
    ap.add_argument("--fix", choices=["on", "off"], default="on")
    ap.add_argument("--stir", type=int, default=0)
    ap.add_argument("--seconds", type=int, default=300)
    ap.add_argument("--reps", type=int, default=5)
    ap.add_argument("--cpus", default="")
    ap.add_argument("--bench", action="store_true")
    args = ap.parse_args()
    return check(args) if args.mode == "check" else ab(args)


if __name__ == "__main__":
    sys.exit(main())
