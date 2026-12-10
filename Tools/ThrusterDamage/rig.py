"""SE-2603 thruster damage rig: loads a world on an isolated Magnetar server (Linux) with this
checkout's Performance plugin and the flame probe, and prints the probe's summary.

    FLAME_SLOT=34 python3 rig.py <world dir> --fix on|off [--scenario] [--disable] [--replicate] [--no-verify]
                                [--warmup FRAMES] [--frames FRAMES] [--cpus LIST] [--trace SECONDS]
                                [--option NAME=VALUE] [--out DIR] [--bench]

--fix        FixThrusterDamage on or off; the plugin is always loaded, so the probe can ask it
             what it would skip while the fix is off (the shadow check)
--scenario   thrusters on test ships fire at armor, a character and a container (FlameScenario)
--disable    skip the thruster damage path altogether: the most any fix could save
--replicate  mark every grid as replicated to a player, so thrusters run their damage timer
             every 100 frames, as near a connected player (a DS without players runs it every
             3600 frames or never)
--no-verify  no shadow check (for timing runs: the check adds synchronous Havok queries)
--cpus       taskset CPU list for the server
--trace      dotnet-trace sample profile of that many seconds from the start of the window
--out        copy the probe output there (default: ~/.se-test/<task>-results/<world>-<fix>)
--bench      runs under run-bench.sh (alone on the machine) instead of run-test.sh

Slot rules: testing/parallel-test-work/README.md in the workspace. MAGNETAR and DS64 name the
Magnetar install and the Dedicated Server; nothing in them is written. DS_CFG names the
SpaceEngineers-Dedicated.cfg to start from.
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
REPO = HERE.parents[1]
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

SLOT = int(os.environ["FLAME_SLOT"])
TASK = (HOME / f".se-test/slots/{SLOT}/owner").read_text().strip()
ROOT = HOME / f".se-test/{TASK}-ds0"
CONFIG = ROOT / "magnetar"
DATA = ROOT / "data"
PROBE_DIR = ROOT / "probe"
TIMEOUT = 3600


def write_sources() -> None:
    plugins = [
        ("flame-probe", HERE / "probe-plugin", "FlameProbe.xml"),
        (PERFORMANCE_SERVER_ID, REPO, "PerformanceServer.xml"),
    ]
    # The hub source is needed for Magnetar's core plugins; the template's local plugins are not
    sources = CONFIG / "Sources"
    if not sources.exists():
        shutil.copytree(
            Path(
                os.environ.get(
                    "MAGNETAR_SOURCES", HOME / ".config/Magnetar/Magnetar/Sources"
                )
            ),
            sources,
        )
    tree = ET.parse(sources / "sources.xml")
    local = tree.getroot().find("LocalPluginSources")
    if local is None:
        local = ET.SubElement(tree.getroot(), "LocalPluginSources")
    for plugin in list(local):
        local.remove(plugin)
    for name, folder, file in plugins:
        plugin = ET.SubElement(local, "LocalPlugin")
        for tag, value in (
            ("Name", name),
            ("Folder", str(folder)),
            ("File", file),
            ("Enabled", "true"),
        ):
            ET.SubElement(plugin, tag).text = value
    tree.write(sources / "sources.xml", encoding="utf-8", xml_declaration=True)
    folders = "".join(
        f"<LocalFolderConfig><Id>{name}</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"
        for name, _, _ in plugins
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


def alive(pid: int) -> bool:
    try:
        return str(CONFIG).encode() in Path(f"/proc/{pid}/cmdline").read_bytes()
    except OSError:
        return False


def server_pids() -> list[int]:
    """Processes of this rig's server: every process whose command line names its config folder"""
    return [
        int(p.name)
        for p in Path("/proc").iterdir()
        if p.name.isdigit() and alive(int(p.name))
    ]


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


def configure(world: Path, options: dict[str, str]) -> None:
    CONFIG.mkdir(parents=True, exist_ok=True)
    # Magnetar keeps a DevFolder build across runs even after its sources changed
    shutil.rmtree(CONFIG / "DevFolder", ignore_errors=True)
    if not (CONFIG / "config.xml").exists():
        template = Path(
            os.environ.get(
                "MAGNETAR_CONFIG", HOME / ".config/Magnetar/Magnetar/config.xml"
            )
        )
        shutil.copy(template, CONFIG / "config.xml")
    write_sources()

    target = DATA / "Saves" / world.name
    shutil.rmtree(target, ignore_errors=True)
    shutil.copytree(world, target)
    for sbc in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / sbc
        if path.exists():
            text = path.read_text(encoding="utf-8-sig")
            text = re.sub(
                r"<AutoSaveInMinutes>\d+</AutoSaveInMinutes>",
                "<AutoSaveInMinutes>0</AutoSaveInMinutes>",
                text,
            )
            text = text.replace(
                "<TrashRemovalEnabled>true</TrashRemovalEnabled>",
                "<TrashRemovalEnabled>false</TrashRemovalEnabled>",
            )
            # Room for the scenario's floating objects (Safe Zone Space Test allows 56)
            text = re.sub(
                r"<MaxFloatingObjects>\d+</MaxFloatingObjects>",
                "<MaxFloatingObjects>1000</MaxFloatingObjects>",
                text,
            )
            path.write_text(text, encoding="utf-8")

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
        "ServerName": "SE-2603 thruster damage rig",
        "WorldName": world.name,
        "PauseGameWhenEmpty": "false",
        "AutoRestartEnabled": "false",
        "IgnoreLastSession": "true",
        "RemoteApiEnabled": "false",
        "LoadWorld": target,
    }.items():
        text, count = re.subn(
            rf"<{tag}>.*?</{tag}>|<{tag} />",
            lambda _: f"<{tag}>{value}</{tag}>",
            text,
            flags=re.S,
        )
        assert count == 1, tag
    DATA.mkdir(parents=True, exist_ok=True)
    (DATA / "SpaceEngineers-Dedicated.cfg").write_text(text, encoding="utf-8")
    for old in DATA.glob("*.log"):
        old.unlink()

    # The server plugin reads <UserDataPath>/Performance.cfg; options it lacks keep their defaults
    lines = "".join(f"  <{k}>{v}</{k}>\n" for k, v in options.items())
    (DATA / "Performance.cfg").write_text(
        f'<?xml version="1.0" encoding="utf-8"?>\n<PerformanceConfig>\n{lines}</PerformanceConfig>\n'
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


def trace(seconds: int) -> None:
    sockets = {
        p.name.split("-")[2] for p in Path("/tmp").glob("dotnet-diagnostic-*-socket")
    }
    pids = [p for p in server_pids() if str(p) in sockets]
    if not pids:
        print("trace: no .NET process of the server found")
        return
    out = PROBE_DIR / "trace.nettrace"
    subprocess.run(
        [DOTNET_TRACE, "collect", "-p", str(pids[-1]), "--duration", f"00:00:{seconds // 60:02}:{seconds % 60:02}", "-o", str(out)],
        stdout=subprocess.DEVNULL,
        check=False,
    )  # fmt: skip
    subprocess.run(
        [DOTNET_TRACE, "convert", "--format", "speedscope", str(out)],
        stdout=subprocess.DEVNULL,
        check=False,
    )


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("world", type=Path)
    ap.add_argument("--fix", choices=("on", "off"), required=True)
    ap.add_argument("--scenario", action="store_true")
    ap.add_argument("--disable", action="store_true")
    ap.add_argument("--replicate", action="store_true")
    ap.add_argument("--no-verify", action="store_true")
    ap.add_argument("--option", action="append", default=[])
    ap.add_argument("--warmup", type=int, default=1800)
    ap.add_argument("--frames", type=int, default=3600)
    ap.add_argument("--cpus", default="")
    ap.add_argument("--trace", type=int, default=0)
    ap.add_argument("--out", type=Path)
    ap.add_argument("--bench", action="store_true")
    ap.add_argument("--ram", default="8")
    args = ap.parse_args()

    world = args.world.resolve()
    options = dict(o.split("=", 1) for o in args.option)
    options["FixThrusterDamage"] = "true" if args.fix == "on" else "false"
    out = (
        args.out
        or HOME / f".se-test/{TASK}-results/{world.name.replace(' ', '')}-{args.fix}"
    )

    stop(None)
    configure(world, options)
    shutil.rmtree(PROBE_DIR, ignore_errors=True)
    PROBE_DIR.mkdir(parents=True)
    runner = "run-bench.sh" if args.bench else "run-test.sh"
    env = {
        **os.environ,
        "FLAME_PROBE_DIR": str(PROBE_DIR),
        "FLAME_PROBE_WARMUP": str(args.warmup),
        "FLAME_PROBE_FRAMES": str(args.frames),
        "FLAME_PROBE_VERIFY": "0" if args.no_verify else "1",
        "FLAME_PROBE_SCENARIO": "1" if args.scenario else "0",
        "FLAME_PROBE_DISABLE": "1" if args.disable else "0",
        "FLAME_PROBE_REPLICATE": "1" if args.replicate else "0",
    }
    command = [
        str(MAGNETAR / "MagnetarInterim.bin"),
        "-multiInstance", "-stableLogs", "-noimplicitmod", "-consent", "deny",
        "-config", str(CONFIG), "-ds64", str(DS64), "-path", str(DATA),
    ]  # fmt: skip
    if args.cpus:
        command = ["taskset", "-c", args.cpus] + command
    process = subprocess.Popen(
        [str(PARALLEL / runner), "se1", args.ram, "--"] + command,
        cwd=MAGNETAR,
        env=env,
        stdout=open(ROOT / "server.log", "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    started = time.monotonic()
    try:
        deadline = started + TIMEOUT
        # A probe that failed to build never writes this, and the server would run on
        if not wait_for("world ready", started + 1800):
            print(f"== no 'world ready' from the probe; see {CONFIG}/info.log")
            return 1
        if args.trace:
            if not wait_for("window open", deadline):
                print("== server stopped or timed out before measuring")
                return 1
            trace(args.trace)
        result = (
            "finished" if wait_for("DONE", deadline) else "SERVER STOPPED OR TIMEOUT"
        )
    finally:
        stop(process.pid)
        shutil.rmtree(out, ignore_errors=True)
        shutil.copytree(PROBE_DIR, out)
        for log in (CONFIG / "info.log", DATA / "SpaceEngineersDedicated.log"):
            if log.exists():
                shutil.copy(log, out / log.name)
    print(f"== {result} after {time.monotonic() - started:.0f} s; output in {out}")
    log = (
        (out / "probe.log").read_text(errors="replace")
        if (out / "probe.log").exists()
        else ""
    )
    print(
        "\n".join(
            line
            for line in log.splitlines()
            if any(k in line for k in ("SUMMARY", "VIOLATION", "loaded", "paste at"))
        )
    )
    return 0 if result == "finished" and "VIOLATION" not in log else 1


if __name__ == "__main__":
    sys.exit(main())
