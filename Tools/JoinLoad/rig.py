#!/usr/bin/env python3
"""Join load rig (SE-3264): times one client joining several servers in one session.

Three Magnetar servers of its own, with a script heavy mod list (A), a definition
heavy one (B) and no mods (C), and one Steam client with the Performance plugin from
source and the join probe. See Tools/README.md. With JOINLOAD_OFFLINE set, one
client without Steam loads worlds with the same mods from <root>/client-data/Mods.

  rig.py setup                   folders, worlds and configs under --root
  rig.py servers start|stop      start keeps running servers
  rig.py client start|stop
  rig.py joins A B C ... [--off] [--cold] [--rounds N] [--label TEXT]
  rig.py first [--off] [--cold]  one join of A after a fresh client start
  rig.py animations [--cold] [--rounds N]   times the animation preload alone
  rig.py warm-up A B [--rounds N]    cold joins with the files read ahead in the menu
  rig.py failures                leaves at several moments of a join, loses the server
                                 while loading and in the world, joins again after each
  rig.py send COMMAND...         one probe command, see probe-plugin/Source/Plugin.cs
  rig.py report                  median per label, server and step, fingerprints compared
"""

import argparse
import json
import os
import re
import shutil
import signal
import statistics
import subprocess
import sys
import time
from pathlib import Path

HOME = Path.home()
HERE = Path(__file__).resolve().parent
ROOT = Path(os.environ.get("JOINLOAD_ROOT", HOME / ".se-test/SE-3264"))
PERFORMANCE = Path(os.environ.get("JOINLOAD_PLUGIN", HERE.parents[1]))
PARALLEL = Path(
    os.environ.get("JOINLOAD_PARALLEL", HOME / "ws/se/testing/parallel-test-work")
)
# Install folder of a Magnetar server
MAGNETAR = Path(os.environ.get("JOINLOAD_MAGNETAR", ""))
# A Magnetar config folder with a hub snapshot, copied
MAGNETAR_SEED = Path(os.environ.get("JOINLOAD_SEED", ""))
# A Pulsar working folder to copy, see testing/pulsar-dev-instances
PULSAR_SEED = Path(os.environ.get("JOINLOAD_PULSAR", ""))
# LAN address of this machine, which the client joins at
HOST = os.environ.get("JOINLOAD_HOST", "")
# Worlds with local copies of the mods, no Steam and no servers
OFFLINE = "JOINLOAD_OFFLINE" in os.environ
# Claimed with slot.sh
SLOT = int(os.environ.get("JOINLOAD_SLOT", "0"))

STEAMAPPS = HOME / ".steam/steam/steamapps"
GAME = STEAMAPPS / "common/SpaceEngineers"
DS = STEAMAPPS / "common/SpaceEngineersDedicatedServer"
WORKSHOP = STEAMAPPS / "workshop/content/244850"

MODS = {
    "A": [3730092649, 3841029557, 514062285, 1475392343, 1697184408, 1965654081]
    + [1359618037, 758597413, 3082595868, 3040438530, 2756894170],
    "B": [1521905890, 2802625870, 2390106048, 2470950657, 2539299261, 2609155402]
    + [973526550, 445996030, 2310821218, 2966429095, 514062285],
    "C": [],
}
# MES crashes a client hosting it as a local mod, with or without the new options
if OFFLINE and "JOINLOAD_MES" not in os.environ:
    MODS["B"].remove(1521905890)
WORLDS = {"A": "Earth Planet/PC", "B": "Earth Planet/PC", "C": "Empty World"}
SWITCHES = ("LoadAnimationsInParallel", "ReadModScriptsInParallel")
APPDATA = ROOT / "client-data"
PULSAR = ROOT / "pulsar"
PROBE = APPDATA / "JoinProbe"
RESULTS = ROOT / "results.jsonl"
XSI = (
    'xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
    'xmlns:xsd="http://www.w3.org/2001/XMLSchema"'
)
XML = '<?xml version="1.0" encoding="utf-8"?>\n'


def log(text: str) -> None:
    print(time.strftime("%H:%M:%S", time.gmtime()), text, flush=True)


def address(name: str) -> str:
    return f"{HOST}:{28000 + 10 * SLOT + list(MODS).index(name)}"


# --- setup ---------------------------------------------------------------------


def setup() -> None:
    for name in MODS:
        if OFFLINE:
            setup_world(name, APPDATA / "Saves" / name)
        else:
            setup_server(name)
    setup_client()


def setup_server(name: str) -> None:
    index = list(MODS).index(name)
    root = ROOT / f"ds-{name}"
    world = root / "data/Saves/World"
    config = root / "magnetar"
    if not config.exists():
        (config / "Profiles").mkdir(parents=True)
        shutil.copytree(MAGNETAR_SEED / "Sources/Hubs", config / "Sources/Hubs")
        shutil.copytree(MAGNETAR_SEED / "GitHub", config / "GitHub")
        shutil.copy2(MAGNETAR_SEED / "config.xml", config / "config.xml")
        text = (MAGNETAR_SEED / "Sources/sources.xml").read_text()
        for tag in ("LocalHubSources", "LocalPluginSources"):
            text = re.sub(f"<{tag}>.*?</{tag}>", f"<{tag} />", text, flags=re.S)
        (config / "Sources/sources.xml").write_text(text)
        (config / "Profiles/Current.xml").write_text(
            f"{XML}<Profile {XSI}><Name>Current</Name><GitHub /><DevFolder />"
            "<Local /><Mods /></Profile>\n"
        )
    setup_world(name, world)
    settings = {
        "LoadWorld": world,
        "IP": "0.0.0.0",
        "SteamPort": 29000 + 10 * SLOT + index,
        "ServerPort": 28000 + 10 * SLOT + index,
        "ServerName": f"SE-3264 {name}",
        "WorldName": f"SE-3264 {name}",
        "PauseGameWhenEmpty": "false",
        "AutoRestartEnabled": "false",
        "AutoUpdateEnabled": "false",
        "IgnoreLastSession": "true",
        "RemoteApiEnabled": "false",
        "NetworkType": "steam",
    }
    (root / "data/SpaceEngineers-Dedicated.cfg").write_text(
        f"{XML}<MyConfigDedicated {XSI}>\n"
        + "".join(f"  <{k}>{v}</{k}>\n" for k, v in settings.items())
        + "</MyConfigDedicated>\n"
    )


def setup_world(name: str, world: Path) -> None:
    if world.exists():
        shutil.rmtree(world)
    shutil.copytree(DS / "Content/CustomWorlds" / WORLDS[name], world)
    mods = "".join(
        # A mod without an id is the folder of this name in Mods
        (
            f"<ModItem><Name>{mod}.sbm</Name></ModItem>"
            if OFFLINE
            else f'<ModItem FriendlyName="{mod}"><Name>{mod}.sbm</Name><PublishedFileId>{mod}'
            "</PublishedFileId><PublishedServiceName>Steam</PublishedServiceName></ModItem>"
        )
        for mod in MODS[name]
    )
    for path in (world / "Sandbox.sbc", world / "Sandbox_config.sbc"):
        text = path.read_text(encoding="utf-8-sig")
        for tag, value in (
            ("OnlineMode", "OFFLINE" if OFFLINE else "PUBLIC"),
            ("AutoSaveInMinutes", "0"),
            ("ExperimentalMode", "true"),
        ):
            text = re.sub(f"<{tag}>.*?</{tag}>", f"<{tag}>{value}</{tag}>", text)
        text, count = re.subn(
            r"<Mods\s*/>|<Mods>.*?</Mods>",
            f"<Mods>{mods}</Mods>",
            text,
            flags=re.S,
        )
        if not count and path.name == "Sandbox_config.sbc":
            sys.exit(f"No Mods element in {path}")
        path.write_text(text, encoding="utf-8")


def setup_client() -> None:
    if not PULSAR.exists():
        shutil.copytree(
            PULSAR_SEED,
            PULSAR,
            symlinks=True,
            ignore=shutil.ignore_patterns("DevFolder", "Modern.*"),
        )
    sources = {
        "performance": (PERFORMANCE, "PerformanceClient.xml"),
        "join-probe": (HERE / "probe-plugin", "JoinProbe.xml"),
    }
    if OFFLINE:
        # Has the --no-steam option
        sources["remote"] = (Path(os.environ["JOINLOAD_REMOTE"]), "Remote.xml")
        APPDATA.mkdir(parents=True, exist_ok=True)
        (APPDATA / "Remote.cfg").write_text(
            f"{XML}<PluginConfig {XSI}><Enabled>true</Enabled>"
            f"<ListenIP>127.0.0.1</ListenIP><ListenPort>{25000 + 10 * SLOT}</ListenPort>"
            "</PluginConfig>\n"
        )
    local = "".join(
        f"<LocalPlugin><Name>{name}</Name><Folder>{folder}</Folder>"
        f"<File>{file}</File><Enabled>true</Enabled></LocalPlugin>"
        for name, (folder, file) in sources.items()
    )
    (PULSAR / "Interim/Sources").mkdir(parents=True, exist_ok=True)
    (PULSAR / "Interim/Sources/sources.xml").write_text(
        f"{XML}<SourcesConfig {XSI}><ShowWarning>false</ShowWarning>"
        "<MaxSourceAge>2</MaxSourceAge><LocalHubSources /><RemoteHubSources><RemoteHub>"
        "<Name>PluginHub</Name><Repo>StarCpt/PluginHub</Repo><Branch>main</Branch>"
        "<Enabled>true</Enabled><Trusted>true</Trusted></RemoteHub></RemoteHubSources>"
        f"<RemotePluginSources /><LocalPluginSources>{local}</LocalPluginSources>"
        "<ModSources /></SourcesConfig>\n"
    )
    ids = ["viktor-ferenczi/se-performance-improvements", "join-probe"]
    ids += ["remote"] if OFFLINE else []
    folders = "".join(
        f"<LocalFolderConfig><Id>{i}</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"
        for i in ids
    )
    (PULSAR / "Interim/Profiles").mkdir(exist_ok=True)
    (PULSAR / "Interim/Profiles/Current.xml").write_text(
        f"{XML}<Profile {XSI}><Name>Current</Name><GitHub /><DevFolder>{folders}"
        "</DevFolder><Local /><Mods /></Profile>\n"
    )
    PROBE.mkdir(parents=True, exist_ok=True)
    config = APPDATA / "SpaceEngineers.cfg"
    if not config.exists():
        items = "".join(
            f'<item><Key>{k}</Key><Value><Value xsi:type="xsd:string">{v}</Value>'
            "</Value></item>"
            for k, v in {
                "FirstTimeRun": "False",
                "WelcomeScreenCurrentStatus": "1",
                "GDPRConsent": "False",
                "GDPRConsentSentUpdated": "True",
                "GoodBotHints": "False",
                "ExperimentalMode": "True",
            }.items()
        )
        config.write_text(
            f"{XML}<MyObjectBuilder_ConfigData {XSI}><Data><dictionary>{items}"
            "</dictionary></Data></MyObjectBuilder_ConfigData>\n"
        )


# --- processes -----------------------------------------------------------------


def running(pid_file: Path, marker: Path) -> list[int]:
    """Processes of the group this rig started whose command line has the marker"""
    try:
        group = int(pid_file.read_text())
    except (OSError, ValueError):
        return []
    pids = []
    for proc in Path("/proc").glob("[0-9]*"):
        try:
            stat = (proc / "stat").read_text()
            fields = stat[stat.rindex(")") + 2 :].split()
            # Zombies have no command line
            if int(fields[2]) == group and str(marker) in (proc / "cmdline").read_text(
                errors="replace"
            ):
                pids.append(int(proc.name))
        except (OSError, ValueError):
            continue
    return pids


def stop(pid_file: Path, marker: Path, grace: float = 60) -> None:
    for sig, wait in ((signal.SIGTERM, grace), (signal.SIGKILL, 15)):
        if not running(pid_file, marker):
            break
        os.killpg(int(pid_file.read_text()), sig)
        deadline = time.monotonic() + wait
        while running(pid_file, marker) and time.monotonic() < deadline:
            time.sleep(1)
    pid_file.unlink(missing_ok=True)


def launch(argv: list[str], cwd: Path, out: Path, pid_file: Path, env=None) -> None:
    with open(out, "w") as stream:
        process = subprocess.Popen(
            argv,
            cwd=cwd,
            env={**os.environ, **(env or {})},
            stdin=subprocess.DEVNULL,
            stdout=stream,
            stderr=subprocess.STDOUT,
            start_new_session=True,
        )
    pid_file.write_text(str(process.pid))


def start_server(name: str) -> None:
    root = ROOT / f"ds-{name}"
    if running(root / "pid", root):
        return
    launch(
        [str(PARALLEL / "run-test.sh"), "se1", "5", "--"]
        + [str(MAGNETAR / "MagnetarInterim.bin"), "-multiInstance", "-stableLogs"]
        + ["-noimplicitmod", "-consent", "deny", "-config", str(root / "magnetar")]
        + ["-ds64", str(DS / "DedicatedServer64"), "-path", str(root / "data")],
        MAGNETAR,
        root / "out.log",
        root / "pid",
        {"MAGNETAR_GITHUB_CACHE": str(root / "magnetar/GitHub")},
    )


def wait_server(name: str, timeout: float = 900) -> None:
    root = ROOT / f"ds-{name}"
    deadline = time.monotonic() + timeout
    while "Game ready" not in (root / "out.log").read_text(errors="replace"):
        if time.monotonic() > deadline:
            sys.exit(f"Server {name} did not get ready, see {root}/out.log")
        time.sleep(2)
    log(f"server {name} ready on {address(name)}")


def stop_server(name: str) -> None:
    root = ROOT / f"ds-{name}"
    stop(root / "pid", root, 90)


def start_client() -> None:
    if running(ROOT / "client.pid", APPDATA):
        return
    (PROBE / "cmd").unlink(missing_ok=True)
    mark = events_size()
    # The Steam client is one per machine: the slot script waits for its holder.
    # The offline client runs inside run-bench.sh, which has the machine already.
    prefix = (
        [str(PARALLEL / "no-steam-home.sh"), "--"]
        if OFFLINE
        else [str(PARALLEL / "steam-slot.sh"), "se1", str(APPDATA), "--"]
        + [str(PARALLEL / "run-test.sh"), "se1", "8", "--"]
    )
    launch(
        prefix
        + [str(PULSAR / "Interim.bin"), "-multiInstance", "-noprompt", "-noupdate"]
        + ["-nosplash", "-stablelogs", "-sources", "-appdata", str(APPDATA)]
        + ["-bin64", str(GAME / "Bin64")]
        + ["--headless", "--quality", "minimal", "--resolution", "1280x720"]
        + ["--no-audio"]
        + (["-lazySteam", "--no-steam"] if OFFLINE else []),
        PULSAR,
        ROOT / "client.out",
        ROOT / "client.pid",
    )
    if not wait_event(mark, {"menu"}, 3900):
        sys.exit(f"The client did not start, see {ROOT}/client.out and {PULSAR}")
    time.sleep(10)
    log("client in the menu")


def stop_client() -> None:
    if running(ROOT / "client.pid", APPDATA):
        send("exit")
        deadline = time.monotonic() + 40
        while running(ROOT / "client.pid", APPDATA) and time.monotonic() < deadline:
            time.sleep(1)
    stop(ROOT / "client.pid", APPDATA)


# --- probe ---------------------------------------------------------------------


def events_size() -> int:
    path = PROBE / "events"
    return path.stat().st_size if path.exists() else 0


def events(since: int) -> list[list[str]]:
    path = PROBE / "events"
    if not path.exists():
        return []
    with open(path, "rb") as stream:
        stream.seek(since)
        lines = stream.read().decode(errors="replace").split("\n")
    return [line.split("\t") for line in lines[:-1]]


def wait_event(since: int, names: set[str], timeout: float) -> list[str] | None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        for event in events(since):
            if event[1] in names:
                return event
        if not running(ROOT / "client.pid", APPDATA):
            return None
        time.sleep(0.2)
    return None


def send(*commands: str) -> None:
    path = PROBE / "cmd"
    while path.exists() and running(ROOT / "client.pid", APPDATA):
        time.sleep(0.1)
    (PROBE / "cmd.new").write_text("\n".join(commands) + "\n")
    (PROBE / "cmd.new").rename(path)


def drop_file_cache() -> None:
    """Puts the client's game and mod files out of the page cache, without root"""
    for folder in (
        GAME / "Content/Data",
        GAME / "Content/Models",
        APPDATA / "Mods" if OFFLINE else WORKSHOP,
    ):
        for path in folder.rglob("*"):
            if not path.is_file():
                continue
            fd = os.open(path, os.O_RDONLY)
            os.posix_fadvise(fd, 0, 0, os.POSIX_FADV_DONTNEED)
            os.close(fd)


def other_load() -> float:
    return os.getloadavg()[0]


def join(name: str, label: str, cold: bool) -> bool:
    if cold:
        # Unload first: a loaded world keeps files mapped
        send("leave")
        time.sleep(4)
        drop_file_cache()
    mark = events_size()
    load = other_load()
    log_mark = client_log_size()
    send(f"load {APPDATA}/Saves/{name}" if OFFLINE else f"join {address(name)}")
    # Without a word from the server the game waits in the menu, before it loads anything
    begun = wait_event(mark, {"load-begin", "message-box"}, 45)
    end = begun and wait_event(mark, {"joined", "message-box"}, 300)
    record = {
        "time": time.time(),
        "label": label,
        "server": name,
        "cold": cold,
        "load": load,
    }
    if end and end[1] == "joined":
        record.update((k, float(v)) for k, v in re.findall(r"(\S+)=(\S+)", end[2]))
        prints = wait_event(mark, {"fingerprint"}, 60)
        record["fingerprint"] = prints[2] if prints else None
    else:
        record["failed"] = (
            (end[2] if end else "stuck while loading or client gone")
            if begun
            else "no answer from the server, nothing loaded"
        )
    record["steps_failed"] = [e[2] for e in events(mark) if e[1] == "step-failed"]
    record["errors"] = client_errors(log_mark)
    with open(RESULTS, "a") as stream:
        stream.write(json.dumps(record) + "\n")
    log(
        f"{label} {name} "
        + (
            f"FAILED {record['failed']}"
            if "failed" in record
            else f"total {record['total']:.0f} ms, "
            f"scripts {record.get('MyScriptManager.Compile', 0):.0f}, "
            f"animations {record.get('MySession.PreloadAnimations', 0):.0f}, "
            f"{record['fingerprint']}"
        )
        + f", {len(record['errors'])} log errors"
    )
    return "failed" not in record


def animations(rounds: int, cold: bool) -> None:
    """The preload of a first join, on and off in turn, each in a fresh game"""
    for number in range(2 * rounds):
        on = number % 2 == 1
        stop_client()
        start_client()
        switches(on)
        if cold:
            drop_file_cache()
        mark = events_size()
        send("animations")
        event = wait_event(mark, {"animations"}, 60)
        log(
            f"animations {'on' if on else 'off'} {'cold' if cold else 'warm'} "
            f"{event[2] if event else 'FAILED'} ms, load {other_load():.1f}"
        )


def warm_up(names: list[str], race: bool) -> None:
    """Experiment: another cold join, with the probe reading the world's files before
    it in the menu, or still reading them when the join starts"""
    for name in names:
        send("leave")
        time.sleep(4)
        drop_file_cache()
        mods = APPDATA / "Mods" if OFFLINE else WORKSHOP
        suffix = ".sbm" if OFFLINE else ""
        folders = [f"{mods}/{mod}{suffix}" for mod in MODS[name]]
        folders.append(f"{GAME}/Content/Data")
        (PROBE / "warm").write_text("\n".join(folders) + "\n")
        mark = events_size()
        send("warm")
        if not race:
            event = wait_event(mark, {"warmed"}, 120)
            log(f"warmed {event[2] if event else 'FAILED'}")
        join(name, "warm-up-running" if race else "warm-up-done", False)


def failures(on: bool) -> int:
    """Every broken join has to be followed by two good ones"""
    bad = 0
    switches(on)

    def label(case: str) -> str:
        return f"after-{case}-{'on' if on else 'off'}"

    def recover(case: str) -> None:
        nonlocal bad
        for name in ("B", "A"):
            if join(name, label(case), False):
                continue
            # The server may still hold the session of the broken join
            log(f"{name} did not load after {case}, again after leaving and 20 s")
            send("leave")
            time.sleep(20)
            if not join(name, label(case) + "-again", False):
                bad += 1
                log(f"FAIL {name} did not load after: {case}")

    for delay in (0.1, 1.0, 3.0, 6.0):
        send(f"join {address('A')}")
        time.sleep(delay)
        mark = events_size()
        send("leave")
        wait_event(mark, {"left"}, 120)
        recover(f"leave-{delay}s")

    for case, event in (("lost-loading", "load-begin"), ("lost-in-world", "joined")):
        mark = events_size()
        send(f"join {address('A')}")
        wait_event(mark, {event}, 120)
        time.sleep(1)
        root = ROOT / "ds-A"
        for pid in running(root / "pid", root):
            os.kill(pid, signal.SIGKILL)
        log(f"{case}: server A killed")
        ended = wait_event(events_size(), {"message-box", "world-closed"}, 120)
        log(
            f"{case}: client {' '.join(ended[1:]) if ended else 'still in after 120 s'}"
        )
        start_server("A")
        wait_server("A")
        recover(case)
    alive = bool(running(ROOT / "client.pid", APPDATA))
    log(f"client {'alive' if alive else 'GONE'}, {bad} failed joins")
    return int(bad > 0 or not alive)


def client_log_size() -> int:
    path = APPDATA / "SpaceEngineers.log"
    return path.stat().st_size if path.exists() else 0


def client_errors(since: int) -> list[str]:
    path = APPDATA / "SpaceEngineers.log"
    if not path.exists():
        return []
    with open(path, "rb") as stream:
        stream.seek(since)
        text = stream.read().decode(errors="replace")
    lines = [l for l in text.splitlines() if re.search(r"Exception|\bERROR\b", l)]
    return [re.sub(r"^.*?-> +", "", line)[:240] for line in lines]


def switches(on: bool) -> None:
    send(*(f"set {name} {on}" for name in SWITCHES))


# --- report --------------------------------------------------------------------


def report() -> int:
    records = [json.loads(line) for line in RESULTS.read_text().splitlines()]
    groups: dict[tuple, list[dict]] = {}
    for record in records:
        groups.setdefault(
            (record["server"], record["cold"], record["label"]), []
        ).append(record)
    steps = [
        ("total", "total"),
        ("load", "MySession.LoadMultiplayer"),
        ("scripts", "MyScriptManager.Compile"),
        ("animations", "MySession.PreloadAnimations"),
        ("definitions", "MyDefinitionManager.LoadData"),
        ("gcPause", "gcPause"),
        ("rssMB", "rssMB"),
    ]
    print("| server | files | label | joins | failed |", end="")
    print("".join(f" {name} |" for name, _ in steps))
    print("|---" * (5 + len(steps)) + "|")
    for (server, cold, label), group in sorted(groups.items()):
        good = [r for r in group if "failed" not in r]
        row = [server, "cold" if cold else "warm", label]
        row += [str(len(group)), str(len(group) - len(good))]
        for _, key in steps:
            values = [r.get(key, 0.0) for r in good]
            row.append(
                f"{statistics.median(values):.0f} ({min(values):.0f}-{max(values):.0f})"
                if values
                else "-"
            )
        print("| " + " | ".join(row) + " |")
    bad = 0
    for server in MODS:
        prints = {}
        for r in records:
            if r["server"] == server and r.get("fingerprint"):
                for part in r["fingerprint"].split():
                    prints.setdefault(part.split("=")[0], {}).setdefault(
                        part, set()
                    ).add(r["label"])
        for name, values in prints.items():
            values.pop("texts=-", None)
            if len(values) > 1:
                bad += 1
                print(f"DIFFERENT {server} {name}: {values}")
    print(f"{len(records)} joins, {sum('failed' in r for r in records)} failed")
    print("fingerprints", "DIFFER" if bad else "equal")
    return int(bad > 0)


def main() -> int:
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument("action")
    parser.add_argument("args", nargs="*")
    parser.add_argument("--off", action="store_true")
    parser.add_argument("--cold", action="store_true")
    parser.add_argument("--rounds", type=int, default=1)
    parser.add_argument("--label")
    args = parser.parse_args()
    needed = ["SLOT", "PULSAR"]
    needed += ["REMOTE"] if OFFLINE else ["MAGNETAR", "SEED", "HOST"]
    missing = [f"JOINLOAD_{n}" for n in needed if not os.environ.get(f"JOINLOAD_{n}")]
    if missing:
        sys.exit(f"Set {', '.join(missing)}, see the top of rig.py")
    ROOT.mkdir(parents=True, exist_ok=True)
    label = args.label or ("off" if args.off else "on")
    match args.action, args.args:
        case "setup", _:
            setup()
        case "servers", ["start", *names]:
            for name in names or MODS:
                start_server(name)
                wait_server(name)
        case "servers", ["stop", *names]:
            for name in names or MODS:
                stop_server(name)
        case "client", ["start"]:
            start_client()
        case "client", ["stop"]:
            stop_client()
        case "joins", names:
            switches(not args.off)
            for _ in range(args.rounds):
                for name in names:
                    join(name, label, args.cold)
        case "first", names:
            for _ in range(args.rounds):
                stop_client()
                start_client()
                switches(not args.off)
                join((names or ["A"])[0], f"first-{label}", args.cold)
        case "animations", _:
            animations(args.rounds, args.cold)
        case "warm-up", names:
            for _ in range(args.rounds):
                warm_up(names, False)
                warm_up(names, True)
        case "failures", _:
            return failures(not args.off)
        case "send", words:
            send(" ".join(words))
        case "report", _:
            return report()
        case _:
            parser.error("unknown action")
    return 0


if __name__ == "__main__":
    sys.exit(main())
