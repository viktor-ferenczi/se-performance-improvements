"""SE-2595 grid update queue rig: loads a world on an isolated Magnetar server (Linux) with the
Performance plugin of this checkout and the grid updates probe, and prints the probe's summary.

    GUP_SLOT=<slot> python3 rig.py <world dir> --fix on|off [--locks] [--seq]
                                   [--warmup FRAMES] [--frames FRAMES] [--cpus LIST] [--out DIR]

--fix       FixGridUpdates on or off; every other Performance option keeps its server default
--locks     times the locks of the game's Schedule, DeSchedule, BeginUpdate and EndUpdate
            (meaningful with --fix off only: the fix replaces those methods)
--seq       hashes the callbacks every grid dispatches, per frame (seq.tsv)
--gridtime  times the main thread's MyCubeGrid.UpdateBeforeSimulation and UpdateAfterSimulation
--cpus      pins the server to these CPUs (taskset -c), for timing runs
--trace S   dotnet-trace CPU samples of S seconds, from the start of the measured frames
            (trace.nettrace with the contention events, trace.speedscope.json; DOTNET_TRACE names
            the dotnet-trace binary)
--out       copies the probe's tables there

Slot rules: testing/parallel-test-work/README.md in the workspace. MAGNETAR is the Magnetar
install to run, MAGNETAR_TEMPLATE the Magnetar config folder whose Sources and config.xml are
copied once, DS64 the Dedicated Server. Nothing in them is written. The DS data folder is kept
between runs, so the world's Workshop mods are downloaded only once.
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
REPO = Path(os.environ.get("GUP_PERFORMANCE", HERE.parents[1]))
WORKSPACE = Path(os.environ.get("SE_WORKSPACE", HOME / "ws/se"))
PARALLEL = WORKSPACE / "testing/parallel-test-work"
MAGNETAR = Path(os.environ.get("MAGNETAR", HOME / ".se-test/se2199-magnetar2415"))
TEMPLATE = Path(os.environ.get("MAGNETAR_TEMPLATE", HOME / ".config/Magnetar/Magnetar"))
DS64 = Path(
    os.environ.get(
        "DS64",
        HOME
        / ".steam/steam/steamapps/common/SpaceEngineersDedicatedServer/DedicatedServer64",
    )
)
PERFORMANCE_SERVER_ID = "454B0F55-C727-4DAB-B1A9-5AE6050A0932"

SLOT = int(os.environ["GUP_SLOT"])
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


def configure(world: Path, fix: bool) -> None:
    CONFIG.mkdir(parents=True, exist_ok=True)
    if not (CONFIG / "Sources").exists():
        shutil.copytree(TEMPLATE / "Sources", CONFIG / "Sources")
        shutil.copy(TEMPLATE / "config.xml", CONFIG / "config.xml")
    sources = CONFIG / "Sources/sources.xml"
    register_source(
        sources, "grid-updates-probe", HERE / "probe-plugin", "GridUpdatesProbe.xml"
    )
    register_source(sources, PERFORMANCE_SERVER_ID, REPO, "PerformanceServer.xml")
    folders = "".join(
        f"<LocalFolderConfig><Id>{i}</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"
        for i in ("grid-updates-probe", PERFORMANCE_SERVER_ID)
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

    # A fresh copy of the world every run, without autosave and trash removal
    target = DATA / "Saves" / world.name
    shutil.rmtree(target, ignore_errors=True)
    shutil.copytree(world, target)
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / name
        if path.exists():
            text = path.read_text(encoding="utf-8-sig")
            for old, new in (
                ("<TrashRemovalEnabled>true<", "<TrashRemovalEnabled>false<"),
                ("<OnlineMode>OFFLINE<", "<OnlineMode>PUBLIC<"),
            ):
                text = text.replace(old, new)
            text = re.sub(
                r"<AutoSaveInMinutes>\d+</AutoSaveInMinutes>",
                "<AutoSaveInMinutes>0</AutoSaveInMinutes>",
                text,
            )
            path.write_text(text, encoding="utf-8")

    (DATA / "SpaceEngineers-Dedicated.cfg").write_text(
        f"""<?xml version="1.0" encoding="utf-8"?>
<MyConfigDedicated xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <LoadWorld>{target}</LoadWorld>
  <IP>127.0.0.1</IP>
  <SteamPort>{29000 + 10 * SLOT}</SteamPort>
  <ServerPort>{28000 + 10 * SLOT}</ServerPort>
  <Administrators />
  <ServerName>SE-2595 grid updates</ServerName>
  <WorldName>{world.name}</WorldName>
  <PauseGameWhenEmpty>false</PauseGameWhenEmpty>
  <AutoRestartEnabled>false</AutoRestartEnabled>
  <AutoUpdateEnabled>false</AutoUpdateEnabled>
  <IgnoreLastSession>true</IgnoreLastSession>
  <RemoteApiEnabled>false</RemoteApiEnabled>
  <AutodetectDependencies>true</AutodetectDependencies>
  <NetworkType>steam</NetworkType>
</MyConfigDedicated>
""",
        encoding="utf-8",
    )
    # The server plugin reads <UserDataPath>/Performance.cfg; options it lacks keep their defaults
    (DATA / "Performance.cfg").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<PerformanceConfig>\n'
        f"  <FixGridUpdates>{str(fix).lower()}</FixGridUpdates>\n</PerformanceConfig>\n"
    )
    for old in DATA.glob("*.log"):
        old.unlink()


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
    return [p for p in pids if p != os.getpid()]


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


# dotnet-trace's default profiles plus the contention events (keyword 0x4000), whose stacks and
# lock owner tell which lock a thread waits on without patching the game's code
TRACE_PROVIDERS = (
    "Microsoft-Windows-DotNETRuntime:0x100003C01D:4,"
    "Microsoft-DotNETCore-SampleProfiler:0xF00000000000:4"
)


def start_trace(seconds: int) -> subprocess.Popen:
    tool = os.environ.get("DOTNET_TRACE", str(HOME / ".dotnet/tools/dotnet-trace"))
    server = next(
        p
        for p in server_pids()
        if Path(f"/proc/{p}/exe").resolve().name.startswith("MagnetarInterim")
    )
    out = PROBE_DIR / "trace.nettrace"
    script = (
        f"'{tool}' collect -p {server} --providers {TRACE_PROVIDERS} --duration 00:00:{seconds // 60:02}:{seconds % 60:02} "
        f"-o '{out}' >'{PROBE_DIR}/trace.log' 2>&1 && "
        f"'{tool}' convert --format speedscope '{out}' -o '{PROBE_DIR}/trace' >>'{PROBE_DIR}/trace.log' 2>&1"
    )
    return subprocess.Popen(["bash", "-c", script])


def wait_for(text: str, deadline: float) -> bool:
    log = PROBE_DIR / "probe.log"
    while time.monotonic() < deadline:
        if log.exists() and text in log.read_text(errors="replace"):
            return True
        if not server_pids():
            return False
        time.sleep(2)
    return False


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("world", type=Path)
    ap.add_argument("--fix", choices=("on", "off"), required=True)
    ap.add_argument("--locks", action="store_true")
    ap.add_argument("--seq", action="store_true")
    ap.add_argument("--gridtime", action="store_true")
    ap.add_argument("--warmup", type=int, default=1800)
    ap.add_argument("--frames", type=int, default=3600)
    ap.add_argument("--cpus")
    ap.add_argument("--out", type=Path)
    ap.add_argument("--trace", type=int)
    ap.add_argument("--ram", default="10")
    args = ap.parse_args()

    stop(None)
    configure(args.world.resolve(), args.fix == "on")
    shutil.rmtree(PROBE_DIR, ignore_errors=True)
    PROBE_DIR.mkdir(parents=True)
    env = {
        **os.environ,
        "GUP_DIR": str(PROBE_DIR),
        "GUP_WARMUP": str(args.warmup),
        "GUP_FRAMES": str(args.frames),
        "GUP_LOCKS": "1" if args.locks else "0",
        "GUP_SEQ": "1" if args.seq else "0",
        "GUP_GRIDTIME": "1" if args.gridtime else "0",
    }
    pin = ["taskset", "-c", args.cpus] if args.cpus else []
    process = subprocess.Popen(
        [
            str(PARALLEL / "run-test.sh"), "se1", args.ram, "--", *pin,
            str(MAGNETAR / "MagnetarInterim.bin"),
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
    try:
        # World load with a first mod download can take a long time
        if not wait_for("world ready", started + 3600):
            print(
                f"== no 'world ready' from the probe; see {ROOT}/server.log and {DATA}"
            )
            return 1
        frames = (args.warmup + args.frames) / 60
        trace = None
        if args.trace:
            time.sleep(args.warmup / 60)
            trace = start_trace(args.trace)
        ok = wait_for("DONE", time.monotonic() + 600 + 4 * frames)
        if trace:
            trace.wait()
    finally:
        stop(process.pid)
    print(
        f"== {'finished' if ok else 'SERVER STOPPED OR TIMEOUT'} after {time.monotonic() - started:.0f} s"
    )
    print((PROBE_DIR / "probe.log").read_text(errors="replace"))
    if args.out:
        args.out.mkdir(parents=True, exist_ok=True)
        for f in PROBE_DIR.iterdir():
            shutil.copy(f, args.out / f.name)
        for log in DATA.glob("*.log"):
            shutil.copy(log, args.out / "ds.log")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
