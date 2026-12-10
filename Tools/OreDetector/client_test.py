"""Ore detector check (SE-1607, DIS-0151): loads a world with Earth offline on a headless, isolated
Pulsar client (Interim, .NET 10) with the client plugin of this checkout and the probe in
probe-plugin, and prints the probe's summary. In an offline game the client is the server too,
so this covers both features. See probe-plugin/Source/Plugin.cs for what is checked.

    ORE_SLOT=31 uv run --no-project --with httpx python3 client_test.py <world dir>
        [--reps N] [--timing-only] [--bench] [--taskset CPUS]

--reps N       repetitions of each timed query, vanilla and patched interleaved (default 3; final
               numbers take at least 5, see the timing protocol of SE-2583)
--timing-only  only the vanilla/patched comparisons, no other checks (no GPS checks either)
--bench        runs under run-bench.sh (alone with its game on the machine) instead of run-test.sh
--taskset CPUS pins the client to these CPUs, e.g. 0-11 for the performance cores of msi
The minimum and median job CPU per query of each spot and range are printed at the end.

Needs the Remote plugin checkout (REMOTE_REPO, default se1/plugins/remote) for loading the world.
BIN64 names the game's Bin64 folder on hosts without a Steam client. Results go to
~/.se-test/<task>-c0-data/results/. Slot rules: testing/parallel-test-work/README.md.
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

HERE = Path(__file__).resolve().parent
HOME = Path.home()
REPO = HERE.parents[1]
WORKSPACE = Path(os.environ.get("SE_WORKSPACE", HOME / "ws/se"))
REMOTE = Path(os.environ.get("REMOTE_REPO", WORKSPACE / "se1/plugins/remote"))
SLOT = int(os.environ["ORE_SLOT"])
TASK = (HOME / f".se-test/slots/{SLOT}/owner").read_text().strip()
PULSAR = HOME / f".se-test/{TASK}-c0"
APPDATA = HOME / f".se-test/{TASK}-c0-data"
PROBE_DIR = APPDATA / "probe"
OPTIONS = {
    "FixOreDetector": "true"
}  # OreDetectorGps stays off: the probe turns it on after the off check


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


def prepare(world: Path) -> tuple[Path, int]:
    if not (PULSAR / "Interim.bin").exists():
        subprocess.run(
            [
                str(WORKSPACE / "testing/pulsar-dev-instances/new-pulsar-instance.sh"),
                str(PULSAR),
                str(HOME / ".config/Pulsar"),
            ],
            check=True,
            stdout=subprocess.DEVNULL,
        )
    legacy = PULSAR / "Legacy"
    sources = legacy / "Sources/sources.xml"
    if not sources.exists():
        sources.parent.mkdir(parents=True, exist_ok=True)
        sources.write_text(
            '<?xml version="1.0" encoding="utf-8"?>\n<SourcesConfig><ShowWarning>false</ShowWarning>'
            "<LocalHubSources /><RemoteHubSources><RemoteHub><Name>PluginHub</Name>"
            "<Repo>StarCpt/PluginHub</Repo><Branch>main</Branch><Enabled>true</Enabled>"
            "<Trusted>true</Trusted></RemoteHub></RemoteHubSources><RemotePluginSources />"
            "<LocalPluginSources /><ModSources /></SourcesConfig>\n"
        )
    register_source(sources, "remote", REMOTE, "Remote.xml")
    register_source(sources, "performance", REPO, "PerformanceClient.xml")
    register_source(sources, "ore-probe", HERE / "probe-plugin", "OreProbe.xml")
    ids = ["remote", "ore-probe", "viktor-ferenczi/se-performance-improvements"]
    folders = "".join(
        f"<LocalFolderConfig><Id>{i}</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"
        for i in ids
    )
    (legacy / "Profiles").mkdir(exist_ok=True)
    (legacy / "Profiles/Current.xml").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<Profile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        f'xmlns:xsd="http://www.w3.org/2001/XMLSchema"><Name>Current</Name><GitHub /><DevFolder>{folders}</DevFolder>'
        "<Local /><Mods /></Profile>\n"
    )

    port = 25000 + 10 * SLOT
    (APPDATA / "Storage").mkdir(parents=True, exist_ok=True)
    (APPDATA / "Remote.cfg").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<PluginConfig xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        'xmlns:xsd="http://www.w3.org/2001/XMLSchema">\n  <Enabled>true</Enabled>\n  <ListenIP>127.0.0.1</ListenIP>\n'
        f"  <ListenPort>{port}</ListenPort>\n  <AdminPassword>SpaceEngineers</AdminPassword>\n</PluginConfig>\n"
    )
    settings = "".join(f"<{k}>{v}</{k}>" for k, v in OPTIONS.items())
    (APPDATA / "Storage/Performance.cfg").write_text(
        f'<?xml version="1.0" encoding="utf-8"?>\n<Config>{settings}</Config>\n'
    )
    game_cfg = APPDATA / "SpaceEngineers.cfg"
    if not game_cfg.exists():
        shutil.copy(
            os.environ.get(
                "GAME_CFG", HOME / ".config/SpaceEngineers/SpaceEngineers.cfg"
            ),
            game_cfg,
        )
    # No first-run screens (GDPR, welcome) over the game's message boxes
    text = game_cfg.read_text()
    for key, value in {
        "ExperimentalMode": "true",
        "FirstTimeRun": "False",
        "WelcomeScreenCurrentStatus": "1",
        "GDPRConsent": "False",
        "GDPRConsentSentUpdated": "True",
        "GoodBotHints": "False",
    }.items():
        text, count = re.subn(
            rf"(<Key>{key}</Key>\s*<Value>\s*<Value[^>]*>)[^<]*(</Value>)",
            lambda m: m.group(1) + value + m.group(2),
            text,
        )
        if not count:
            text = text.replace(
                "<dictionary>",
                f'<dictionary><item><Key>{key}</Key><Value><Value xsi:type="xsd:string">{value}</Value></Value></item>',
                1,
            )
    game_cfg.write_text(text)

    target = APPDATA / "Saves/tests" / world.name
    shutil.rmtree(target, ignore_errors=True)
    shutil.copytree(world, target, ignore=shutil.ignore_patterns("Backup"))
    for old in APPDATA.glob("*.log"):
        old.unlink()
    return target, port


def probe_has(text: str) -> bool:
    log = PROBE_DIR / "probe.log"
    return log.exists() and text in log.read_text(errors="replace")


def timing_table(compare: Path) -> str:
    rows = [line.split("\t") for line in compare.read_text().splitlines()]
    head = {name: i for i, name in enumerate(rows[0])}
    lines = [
        "place  range  cells vanilla->patched  job ms vanilla min/median  patched min/median"
    ]
    for r in rows[1:]:
        lines.append(
            f"{r[head['place']]:<10} {r[head['range']]:>4} m  {r[head['cells_vanilla']]:>5} -> {r[head['cells_patched']]:<5}"
            f"  {r[head['job_ms_vanilla_min']]:>6} / {r[head['job_ms_vanilla_median']]:<6}"
            f"  {r[head['job_ms_patched_min']]:>6} / {r[head['job_ms_patched_median']]}"
        )
    return "\n".join(lines)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("world", type=Path)
    ap.add_argument("--reps", type=int, default=3)
    ap.add_argument("--timing-only", action="store_true")
    ap.add_argument("--bench", action="store_true")
    ap.add_argument("--taskset")
    args = ap.parse_args()
    world = args.world.resolve()
    sys.path.insert(0, str(REMOTE / "skills/se-remote"))
    from se_remote import RemoteAPI

    target, port = prepare(world)
    shutil.rmtree(PROBE_DIR, ignore_errors=True)
    PROBE_DIR.mkdir(parents=True)
    launch = [
        str(PULSAR / "Interim.bin"),
        "-multiInstance", "-lazySteam", "-noprompt", "-noupdate", "-nosplash", "-stablelogs", "-sources",
        "--no-steam", "-appdata", str(APPDATA), "--quality", "minimal", "--resolution", "640x480",
        "--no-audio", "--headless", "--no-render", "--client-id", str(76561199500010000 + 10 * SLOT),
    ]  # fmt: skip
    if "BIN64" in os.environ:
        launch += ["-bin64", os.environ["BIN64"]]
    if args.taskset:
        launch = ["taskset", "-c", args.taskset, *launch]
    process = subprocess.Popen(
        [
            str(
                WORKSPACE
                / "testing/parallel-test-work"
                / ("run-bench.sh" if args.bench else "run-test.sh")
            ),
            "se1",
            "5",
            "--",
            *launch,
        ],
        cwd=PULSAR,
        env={
            **os.environ,
            "PULSAR_NO_RENDER": "true",
            "ORE_PROBE_DIR": str(PROBE_DIR),
            "ORE_PROBE_REPS": str(args.reps),
            "ORE_PROBE_TIMING_ONLY": "1" if args.timing_only else "0",
        },
        stdout=open(APPDATA / "launch.out", "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    done = False
    out = APPDATA / "results"
    try:
        api = RemoteAPI(
            f"http://127.0.0.1:{port}", username="admin", password="SpaceEngineers"
        )
        # run-bench.sh may wait up to two hours for the machine
        deadline = time.monotonic() + 1800 + (7200 if args.bench else 0)
        while time.monotonic() < deadline and process.poll() is None:
            try:
                api.ping()
                break
            except Exception:  # noqa: BLE001
                time.sleep(2)
        try:
            api.load(str(target))
        except Exception:  # noqa: BLE001 -- the load outlives the HTTP timeout
            pass
        deadline = time.monotonic() + 2400
        while (
            not (done := probe_has("DONE"))
            and time.monotonic() < deadline
            and process.poll() is None
        ):
            try:
                if (
                    not api.get_state().get("ready")
                    and api.get_focused_screen().get("type") == "MyGuiScreenMessageBox"
                ):
                    api.control_click("OK")
            except Exception:  # noqa: BLE001 -- no screen or no API yet
                pass
            time.sleep(5)
    finally:
        # The game may outlive the launcher in its process group
        try:
            os.killpg(process.pid, signal.SIGTERM)
            process.wait(60)
        except ProcessLookupError:
            pass
        except subprocess.TimeoutExpired:
            os.killpg(process.pid, signal.SIGKILL)
        shutil.rmtree(out, ignore_errors=True)
        shutil.copytree(PROBE_DIR, out)
        for log in APPDATA.glob("*.log"):
            shutil.copy(log, out / log.name)
    if not done:
        print(f"CLIENT STOPPED OR TIMEOUT; see {out}")
        return 1
    summary = (out / "summary.txt").read_text()
    print(summary)
    if (out / "compare.tsv").exists():
        print(timing_table(out / "compare.tsv"))
    print(f"results in {out}")
    return 1 if "FAIL" in summary else 0


if __name__ == "__main__":
    sys.exit(main())
