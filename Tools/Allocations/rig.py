"""Allocation rig (SE-2589): loads a world on an isolated Magnetar server (Linux, .NET 10) with
the allocation probe and, unless --vanilla, the Performance plugin of this checkout. The probe
counts allocated bytes, GCs and GC pause time per tick over a window; --trace then records a
dotnet-trace gc-verbose profile for AllocReport.

    ALLOC_SLOT=60 python3 rig.py <world dir> --label NAME [--vanilla] [--option NAME=VALUE]
                                 [--warmup TICKS] [--ticks TICKS] [--trace SECONDS] [--bench]

--label     results go to ~/.se-test/<task>-ds0/results/<label>
--vanilla   leaves the Performance plugin out
--option NAME=VALUE  sets a Performance config option (repeatable), the others keep their defaults
--bench     runs under run-bench.sh (alone on the machine) instead of run-test.sh; allocation
            counts don't need it, GC pause times and frame times do
PERFORMANCE names another checkout of the plugin to load, for an A/B against this one.

Slot rules: testing/parallel-test-work/README.md in the workspace. The Magnetar install and
the Dedicated Server are the user's (MAGNETAR, DS64 override them; DS_CFG names the
SpaceEngineers-Dedicated.cfg to start from); nothing in them is written.
"""

import argparse
import os
import re
import shutil
import signal
import subprocess
import sys
import time
import xml.etree.ElementTree as ET
from pathlib import Path

HOME = Path.home()
HERE = Path(__file__).resolve().parent
REPO = Path(os.environ.get("PERFORMANCE", HERE.parents[1]))
WORKSPACE = Path(os.environ.get("SE_WORKSPACE", HOME / "ws/se"))
PARALLEL = WORKSPACE / "testing/parallel-test-work"
MAGNETAR = Path(os.environ.get("MAGNETAR", HOME / ".config/Magnetar"))
DS64 = Path(
    os.environ.get(
        "DS64",
        HOME
        / ".steam/steam/steamapps/common/SpaceEngineersDedicatedServer/DedicatedServer64",
    )
)
DOTNET_TRACE = shutil.which("dotnet-trace") or str(HOME / ".dotnet/tools/dotnet-trace")
PERFORMANCE_SERVER_ID = "454B0F55-C727-4DAB-B1A9-5AE6050A0932"

SLOT = int(os.environ["ALLOC_SLOT"])
TASK = (HOME / f".se-test/slots/{SLOT}/owner").read_text().strip()
ROOT = HOME / f".se-test/{TASK}-ds0"
CONFIG = ROOT / "magnetar"
DATA = ROOT / "data"
PROBE_DIR = ROOT / "probe"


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


def configure(world: Path, performance: bool, options: list[str]) -> None:
    CONFIG.mkdir(parents=True, exist_ok=True)
    if not (CONFIG / "Sources").exists():
        shutil.copytree(MAGNETAR / "Magnetar/Sources", CONFIG / "Sources")
        shutil.copy(MAGNETAR / "Magnetar/config.xml", CONFIG / "config.xml")
    sources = CONFIG / "Sources/sources.xml"
    register_source(sources, "alloc-probe", HERE / "probe-plugin", "AllocProbe.xml")
    register_source(sources, PERFORMANCE_SERVER_ID, REPO, "PerformanceServer.xml")
    write_profile(["alloc-probe"] + ([PERFORMANCE_SERVER_ID] if performance else []))

    # A fresh copy each run, so every run starts from the same state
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
        "ServerName": "Allocation rig",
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
    values = "".join(
        f"  <{k}>{v}</{k}>\n" for k, v in (o.split("=", 1) for o in options)
    )
    (DATA / "Performance.cfg").write_text(
        f'<?xml version="1.0" encoding="utf-8"?>\n<PerformanceConfig>\n{values}</PerformanceConfig>\n'
    )


def wait_for(text: str, deadline: float) -> bool:
    log = PROBE_DIR / "probe.log"
    while time.monotonic() < deadline:
        if log.exists() and text in log.read_text(errors="replace"):
            return True
        if not server_pids():
            return False
        time.sleep(2)
    return False


def trace(seconds: int, out: Path) -> None:
    """gc-verbose profile of the server process (the one with a diagnostics socket)"""
    sockets = {
        p.name.split("-")[2] for p in Path("/tmp").glob("dotnet-diagnostic-*-socket")
    }
    pids = [p for p in server_pids() if str(p) in sockets]
    if not pids:
        print("trace: no .NET process of the server found")
        return
    subprocess.run(
        [DOTNET_TRACE, "collect", "-p", str(pids[-1]), "--profile", "gc-verbose",
         "--duration", f"00:00:{seconds // 60:02}:{seconds % 60:02}", "-o", str(out)],
        stdout=subprocess.DEVNULL,
        check=False,
    )  # fmt: skip


def summary(result: Path) -> str:
    """The window's figures per tick, from the probe's result.tsv"""
    header, line = result.read_text().splitlines()[:2]
    v = dict(zip(header.split("\t"), map(float, line.split("\t"))))
    ticks = v["ticks"]
    return (
        f"ticks={ticks:.0f} sim_speed={ticks / v['seconds'] / 60:.3f}"
        f" process_KB_per_tick={v['process_bytes'] / ticks / 1024:.1f}"
        f" game_thread_KB_per_tick={v['game_thread_bytes'] / ticks / 1024:.1f}"
        f" gen0={v['gen0']:.0f} gen1={v['gen1']:.0f} gen2={v['gen2']:.0f}"
        f" pause_ms={v['pause_ms']:.1f} pause_ms_per_1000_ticks={v['pause_ms'] / ticks * 1000:.2f}"
    )


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("world", type=Path)
    ap.add_argument("--label", required=True)
    ap.add_argument("--vanilla", action="store_true")
    ap.add_argument("--option", action="append", default=[])
    ap.add_argument("--warmup", type=int, default=3600)
    ap.add_argument("--ticks", type=int, default=7200)
    ap.add_argument("--trace", type=int, default=0)
    ap.add_argument("--bench", action="store_true")
    ap.add_argument("--ram", default="8")
    args = ap.parse_args()

    stop(None)
    configure(args.world.resolve(), not args.vanilla, args.option)
    shutil.rmtree(PROBE_DIR, ignore_errors=True)
    PROBE_DIR.mkdir(parents=True)
    runner = "run-bench.sh" if args.bench else "run-test.sh"
    env = {
        **os.environ,
        "ALLOC_PROBE_DIR": str(PROBE_DIR),
        "ALLOC_PROBE_WARMUP": str(args.warmup),
        "ALLOC_PROBE_TICKS": str(args.ticks),
    }
    process = subprocess.Popen(
        [
            str(PARALLEL / runner), "se1", args.ram, "--", str(MAGNETAR / "MagnetarInterim.bin"),
            "-multiInstance", "-stableLogs", "-noimplicitmod", "-consent", "deny",
            "-config", str(CONFIG), "-ds64", str(DS64), "-path", str(DATA),
        ],  # fmt: skip
        cwd=MAGNETAR,
        env=env,
        stdout=open(ROOT / "server.log", "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    started = time.monotonic()
    done = False
    try:
        # run-bench.sh may wait up to two hours for the machine to become free
        deadline = started + (7200 if args.bench else 0) + 3600
        # A probe that failed to build never writes this, and the server would run on
        if not wait_for("world ready", deadline):
            print(
                f"== {args.label}: no 'world ready' from the probe; see {CONFIG}/info.log"
            )
            return 1
        done = wait_for("DONE", deadline)
        if done and args.trace:
            trace(args.trace, PROBE_DIR / "trace.nettrace")
    finally:
        stop(process.pid)
        out = ROOT / "results" / args.label
        shutil.rmtree(out, ignore_errors=True)
        shutil.copytree(PROBE_DIR, out)
        for log in [*DATA.glob("*.log"), ROOT / "server.log", CONFIG / "info.log"]:
            if log.exists():
                shutil.copy(log, out / log.name)
    if not done:
        print(f"== {args.label}: SERVER STOPPED OR TIMEOUT; see {out}")
        return 1
    print(f"== {args.label}: {summary(out / 'result.tsv')}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
