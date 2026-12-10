"""Event lookup rig, multiplayer (SE-2599): an isolated Magnetar server (rig.py) and a headless
Pulsar client (client_test.py) that joins it over DirectTransport, both with Performance from
this checkout and the event probe. Each side writes its own probe output; the run passes when
the client stays in the game for the whole run and both sides resolve every key alike.

    EVENT_SLOT=60 python3 mp_test.py <world dir> --tag NAME [--option NAME=VALUE]
        [--seconds 300] [--passes 2]

--option sets a Performance option on both sides. DIRECT_TRANSPORT names the direct-transport
checkout (default se1/direct-transport in the workspace). Results go to
~/.se-test/<task>-ds0/runs/NAME/{server,client}.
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
sys.path.insert(0, str(HERE))
import client_test  # noqa: E402
import rig  # noqa: E402

DIRECT = Path(
    os.environ.get("DIRECT_TRANSPORT", rig.WORKSPACE / "se1/direct-transport")
)
PORT = 28000 + 10 * rig.SLOT


def add_dev_folder(profile: Path, plugin_id: str) -> None:
    tree = ET.parse(profile)
    dev = tree.getroot().find("DevFolder")
    if not any(c.findtext("Id") == plugin_id for c in dev):
        config = ET.SubElement(dev, "LocalFolderConfig")
        ET.SubElement(config, "Id").text = plugin_id
        ET.SubElement(config, "DebugBuild").text = "false"
    tree.write(profile, encoding="utf-8", xml_declaration=True)


def start_server(world: Path, options: list[str], out: Path, passes: int):
    rig.configure(world, options)
    client_test.register_source(
        rig.CONFIG / "Sources/sources.xml",
        "direct-transport",
        DIRECT,
        "DirectTransportServer.xml",
    )
    add_dev_folder(rig.CONFIG / "Profiles/Current.xml", "direct-transport")
    out.mkdir(parents=True)
    return subprocess.Popen(
        [
            str(rig.PARALLEL / "run-test.sh"), "se1", "8", "--",
            str(rig.MAGNETAR / "MagnetarInterim.bin"),
            "-multiInstance", "-stableLogs", "-noimplicitmod", "-consent", "deny",
            "-config", str(rig.CONFIG), "-ds64", str(rig.DS64), "-path", str(rig.DATA),
        ],  # fmt: skip
        cwd=rig.MAGNETAR,
        env={
            **os.environ,
            "SE_DIRECT_TRANSPORT": "1",
            "EVENT_PROBE_DIR": str(out),
            "EVENT_PROBE_PASSES": str(passes),
            "EVENT_PROBE_WARMUP": "1800",
            "EVENT_PROBE_EVERY": "3600",
        },
        stdout=open(out / "server.log", "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )


def start_client(world: Path, options: list[str], out: Path, passes: int):
    client_test.prepare(world, options)
    edition = client_test.PULSAR / "Interim"
    if not edition.exists():
        edition = client_test.PULSAR / "Legacy"
    client_test.register_source(
        edition / "Sources/sources.xml",
        "direct-transport",
        DIRECT,
        "DirectTransportClient.xml",
    )
    add_dev_folder(edition / "Profiles/Current.xml", "direct-transport")
    out.mkdir(parents=True)
    launch = [
        str(client_test.PULSAR / "Interim.bin"),
        "-multiInstance", "-lazySteam", "-noprompt", "-noupdate", "-nosplash", "-stablelogs", "-sources",
        "--no-steam", "-appdata", str(client_test.APPDATA), "--quality", "minimal", "--resolution", "640x480",
        "--no-audio", "--headless", "--no-render",
        "--client-id", str(76561199500010000 + 10 * rig.SLOT), "--client-name", "EventProbe",
        "--connect", f"127.0.0.1:{PORT}",
    ]  # fmt: skip
    if "BIN64" in os.environ:
        launch += ["-bin64", os.environ["BIN64"]]
    return subprocess.Popen(
        [str(rig.PARALLEL / "run-test.sh"), "se1", "6", "--", *launch],
        cwd=client_test.PULSAR,
        env={
            **os.environ,
            "PULSAR_NO_RENDER": "true",
            "SE_DIRECT_TRANSPORT": "1",
            "EVENT_PROBE_DIR": str(out),
            "EVENT_PROBE_PASSES": str(passes),
            "EVENT_PROBE_WARMUP": "1800",
            "EVENT_PROBE_EVERY": "3600",
        },
        stdout=open(out / "launch.out", "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )


def lines(path: Path) -> list[str]:
    return path.read_text().splitlines() if path.exists() else []


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("world", type=Path)
    ap.add_argument("--tag", required=True)
    ap.add_argument("--option", action="append", default=[])
    ap.add_argument("--seconds", type=int, default=300)
    ap.add_argument("--passes", type=int, default=2)
    args = ap.parse_args()

    out = rig.ROOT / "runs" / args.tag
    shutil.rmtree(out, ignore_errors=True)
    world = args.world.resolve()
    rig.stop(None)
    server = start_server(world, args.option, out / "server", args.passes)
    client = None
    started = time.monotonic()
    try:
        deadline = started + 1800
        while not lines(out / "server/ticks.log"):
            if time.monotonic() > deadline or server.poll() is not None:
                print("server not ready")
                return 1
            time.sleep(5)
        print(f"server ready after {time.monotonic() - started:.0f} s", flush=True)

        client = start_client(world, args.option, out / "client", args.passes)
        deadline = time.monotonic() + 1800 + args.seconds
        while time.monotonic() < deadline and client.poll() is None:
            done = all(
                "done" in "".join(lines(out / side / "events.log"))
                for side in ("server", "client")
            )
            if done and len(lines(out / "client/ticks.log")) >= args.seconds // 10:
                break
            time.sleep(5)
    finally:
        if client is not None:
            try:
                os.killpg(client.pid, signal.SIGTERM)
                client.wait(60)
            except ProcessLookupError:
                pass
            except subprocess.TimeoutExpired:
                os.killpg(client.pid, signal.SIGKILL)
            for log in client_test.APPDATA.glob("*.log"):
                shutil.copy(log, out / "client" / log.name)
        rig.stop(server.pid)
        for log in [*rig.DATA.glob("*.log"), rig.CONFIG / "info.log"]:
            if log.exists():
                shutil.copy(log, out / "server" / log.name)

    ok = True
    for side in ("server", "client"):
        events = "\n".join(lines(out / side / "events.log"))
        ticks = lines(out / side / "ticks.log")
        print(f"== {side}: {len(ticks)} tick lines")
        print(events)
        differ = [int(n) for n in re.findall(r"differ=(\d+)", events)]
        failed = [int(n) for n in re.findall(r"failed=(\d+)", events)]
        ok &= bool(differ) and not any(differ) and not any(failed)
    game_log = "\n".join(lines(out / "client/SpaceEngineers.log"))
    disconnects = re.findall(
        r".*(?:disconnect|kicked|connection lost).*", game_log, re.I
    )
    print(f"client log disconnect lines: {len(disconnects)}")
    for line in disconnects[:5]:
        print("  " + line[:200])
    ok &= len(lines(out / "client/ticks.log")) >= args.seconds // 10
    print("PASS" if ok else "FAIL")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
