"""Ore GPS lines in multiplayer (DIS-0151): an isolated Magnetar server with DirectTransport, the
server plugin of this checkout (OreDetectorGps on) and the probe, and a headless Pulsar client
with the client plugin (OreDetectorGps left off: the server decides) and the probe. The server's
probe builds three ore detectors at ORE_PROBE_SPOT once the player is in, the client's probe goes
there and checks what it sees and what its slider changes do. Both print PASS or FAIL lines.

    ORE_SLOT=31 uv run --no-project --with httpx python3 mp_test.py <world dir> [spot]

Reuses the client instance of client_test.py. MAGNETAR, DS64 and DS_CFG override the Magnetar
install, the Dedicated Server and the SpaceEngineers-Dedicated.cfg to start from; nothing in them
is written. Results go to ~/.se-test/<task>-ds0/results.
"""

import os
import re
import shutil
import signal
import subprocess
import sys
import time
from pathlib import Path

import client_test as ct

HOME = ct.HOME
MAGNETAR = Path(os.environ.get("MAGNETAR", HOME / ".config/Magnetar"))
DS64 = Path(
    os.environ.get(
        "DS64",
        HOME
        / ".steam/steam/steamapps/common/SpaceEngineersDedicatedServer/DedicatedServer64",
    )
)
DS_CFG = Path(
    os.environ.get(
        "DS_CFG", HOME / ".config/SpaceEngineersDedicated/SpaceEngineers-Dedicated.cfg"
    )
)
ROOT = HOME / f".se-test/{ct.TASK}-ds0"
CONFIG = ROOT / "magnetar"
DATA = ROOT / "data"
SERVER_PROBE = ROOT / "probe"
PORT = 28000 + 10 * ct.SLOT
CLIENT_ID = 76561199500010000 + 10 * ct.SLOT
PERFORMANCE_SERVER_ID = "454B0F55-C727-4DAB-B1A9-5AE6050A0932"


def profile(ids: list[str]) -> str:
    folders = "".join(
        f"<LocalFolderConfig><Id>{i}</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"
        for i in ids
    )
    return (
        '<?xml version="1.0" encoding="utf-8"?>\n<Profile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        f'xmlns:xsd="http://www.w3.org/2001/XMLSchema"><Name>Current</Name><GitHub /><DevFolder>{folders}</DevFolder>'
        "<Local /><Mods /></Profile>\n"
    )


def prepare_server(world: Path) -> None:
    CONFIG.mkdir(parents=True, exist_ok=True)
    if not (CONFIG / "Sources").exists():
        shutil.copytree(MAGNETAR / "Magnetar/Sources", CONFIG / "Sources")
        shutil.copy(MAGNETAR / "Magnetar/config.xml", CONFIG / "config.xml")
    sources = CONFIG / "Sources/sources.xml"
    ct.register_source(sources, "ore-probe", ct.HERE / "probe-plugin", "OreProbe.xml")
    ct.register_source(sources, PERFORMANCE_SERVER_ID, ct.REPO, "PerformanceServer.xml")
    ct.register_source(
        sources,
        "direct-transport",
        ct.WORKSPACE / "se1/direct-transport",
        "DirectTransportServer.xml",
    )
    (CONFIG / "Profiles").mkdir(exist_ok=True)
    (CONFIG / "Profiles/Current.xml").write_text(
        profile(["direct-transport", "ore-probe", PERFORMANCE_SERVER_ID])
    )

    target = DATA / "Saves" / world.name
    shutil.rmtree(target, ignore_errors=True)
    shutil.copytree(world, target, ignore=shutil.ignore_patterns("Backup"))
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / name
        path.write_text(
            re.sub(
                r"<OnlineMode>\w+</OnlineMode>",
                "<OnlineMode>PUBLIC</OnlineMode>",
                path.read_text(),
            )
        )
    text = DS_CFG.read_text(encoding="utf-8")
    for tag, value in {
        "IP": "127.0.0.1",
        "ServerPort": PORT,
        "SteamPort": 29000 + 10 * ct.SLOT,
        "Administrators": f"<unsignedLong>{CLIENT_ID}</unsignedLong>",
        "ServerName": "Ore GPS rig",
        "WorldName": world.name,
        "PauseGameWhenEmpty": "false",
        "AutoRestartEnabled": "false",
        "IgnoreLastSession": "true",
        "RemoteApiEnabled": "false",
        "LoadWorld": target,
    }.items():
        text, count = re.subn(
            rf"<{tag}>.*?</{tag}>|<{tag} />",
            lambda _, t=tag, v=value: f"<{t}>{v}</{t}>",
            text,
            flags=re.S,
        )
        assert count == 1, tag
    DATA.mkdir(parents=True, exist_ok=True)
    (DATA / "SpaceEngineers-Dedicated.cfg").write_text(text, encoding="utf-8")
    (DATA / "Performance.cfg").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<PerformanceConfig>\n  <OreDetectorGps>true</OreDetectorGps>\n</PerformanceConfig>\n'
    )
    for old in DATA.glob("*.log"):
        old.unlink()
    shutil.rmtree(SERVER_PROBE, ignore_errors=True)
    SERVER_PROBE.mkdir(parents=True)


def has(probe: Path, text: str) -> bool:
    log = probe / "probe.log"
    return log.exists() and text in log.read_text(errors="replace")


def spawn(api, deadline: float) -> None:
    """Through the respawn screen: the first respawn option, then Respawn or Join"""
    attempt = 0
    while time.monotonic() < deadline:
        try:
            if api.get_character().get("state") not in (None, "dead"):
                return
        except Exception:  # noqa: BLE001 -- no character yet
            pass
        try:
            screens = api.list_screens()
            medical = next((s for s in screens if "Medical" in s.get("type", "")), None)
            if medical is not None:
                index = medical["index"]
                controls = api.get_controls(index, depth=10) or []
                table = next(
                    (
                        c["name"]
                        for c in controls
                        if c.get("type") == "MyGuiControlTable"
                        and c.get("properties", {}).get("rowsCount", 0) > 0
                    ),
                    None,
                )
                if table:
                    api.control_set(table, attempt % 2, screen=index)
                    attempt += 1
                for button in ("Respawn", "Join"):
                    try:
                        api.control_click(text=button, screen=index)
                        break
                    except Exception:  # noqa: BLE001 -- the other page of the screen
                        continue
        except Exception:  # noqa: BLE001 -- screens come and go while spawning
            pass
        time.sleep(3)


def kill(process) -> None:
    try:
        os.killpg(process.pid, signal.SIGTERM)
        process.wait(90)
    except ProcessLookupError:
        pass
    except subprocess.TimeoutExpired:
        os.killpg(process.pid, signal.SIGKILL)


def main():
    world = Path(sys.argv[1]).resolve()
    spot = sys.argv[2] if len(sys.argv) > 2 else "earth1"
    sys.path.insert(0, str(ct.REMOTE / "skills/se-remote"))
    from se_remote import RemoteAPI

    prepare_server(world)
    _, port = ct.prepare(world)
    # The client follows the server's OreDetectorGps, its own stays at the default (off)
    (ct.APPDATA / "Storage/Performance.cfg").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<Config></Config>\n'
    )
    legacy = ct.PULSAR / "Legacy"
    ct.register_source(
        legacy / "Sources/sources.xml",
        "direct-transport",
        ct.WORKSPACE / "se1/direct-transport",
        "DirectTransportClient.xml",
    )
    (legacy / "Profiles/Current.xml").write_text(
        profile(
            [
                "remote",
                "ore-probe",
                "direct-transport",
                "viktor-ferenczi/se-performance-improvements",
            ]
        )
    )
    shutil.rmtree(ct.PROBE_DIR, ignore_errors=True)
    ct.PROBE_DIR.mkdir(parents=True)
    runner = str(ct.WORKSPACE / "testing/parallel-test-work/run-test.sh")
    server = subprocess.Popen(
        [runner, "se1", "5", "--", str(MAGNETAR / "MagnetarInterim.bin"), "-multiInstance", "-stableLogs", "-noimplicitmod",
         "-consent", "deny", "-config", str(CONFIG), "-ds64", str(DS64), "-path", str(DATA)],
        cwd=MAGNETAR,
        env={**os.environ, "SE_DIRECT_TRANSPORT": "1", "ORE_PROBE_DIR": str(SERVER_PROBE), "ORE_PROBE_SPOT": spot},
        stdout=open(ROOT / "server.log", "w"), stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, start_new_session=True,
    )  # fmt: skip
    client = None
    ok = False
    try:
        deadline = time.monotonic() + 1800
        while (
            not has(SERVER_PROBE, "world ready")
            and time.monotonic() < deadline
            and server.poll() is None
        ):
            time.sleep(3)
        if not has(SERVER_PROBE, "world ready"):
            print(
                f"no 'world ready' from the server probe; see {ROOT}/server.log and {CONFIG}/info.log"
            )
            return 1
        launch = [
            str(ct.PULSAR / "Interim.bin"),
            "-multiInstance", "-lazySteam", "-noprompt", "-noupdate", "-nosplash", "-stablelogs", "-sources",
            "--no-steam", "-appdata", str(ct.APPDATA), "--quality", "minimal", "--resolution", "640x480",
            "--no-audio", "--headless", "--no-render", "--client-id", str(CLIENT_ID), "--client-name", "OreTester",
            "--connect", f"127.0.0.1:{PORT}",
        ]  # fmt: skip
        client = subprocess.Popen(
            [runner, "se1", "4", "--", *launch],
            cwd=ct.PULSAR,
            env={**os.environ, "PULSAR_NO_RENDER": "true", "ORE_PROBE_DIR": str(ct.PROBE_DIR), "ORE_PROBE_SPOT": spot},
            stdout=open(ct.APPDATA / "launch.out", "w"), stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, start_new_session=True,
        )  # fmt: skip
        api = RemoteAPI(
            f"http://127.0.0.1:{port}", username="admin", password="SpaceEngineers"
        )
        deadline = time.monotonic() + 1800
        while (
            not has(ct.PROBE_DIR, "world ready")
            and time.monotonic() < deadline
            and client.poll() is None
        ):
            time.sleep(3)
        spawn(api, time.monotonic() + 600)
        deadline = time.monotonic() + 1200
        while (
            not (has(ct.PROBE_DIR, "DONE") and has(SERVER_PROBE, "DONE"))
            and time.monotonic() < deadline
        ):
            if server.poll() is not None or client.poll() is not None:
                break
            time.sleep(5)
        ok = has(ct.PROBE_DIR, "DONE") and has(SERVER_PROBE, "DONE")
    finally:
        if client is not None:
            kill(client)
        kill(server)
        out = ROOT / "results"
        shutil.rmtree(out, ignore_errors=True)
        out.mkdir(parents=True)
        shutil.copytree(SERVER_PROBE, out / "server")
        shutil.copytree(ct.PROBE_DIR, out / "client")
        for log in [
            *DATA.glob("*.log"),
            ROOT / "server.log",
            *CONFIG.glob("info*.log"),
        ]:
            shutil.copy(log, out / "server" / log.name)
        for log in ct.APPDATA.glob("*.log"):
            shutil.copy(log, out / "client" / log.name)
    lines = []
    for side in ("server", "client"):
        summary = out / side / "summary.txt"
        lines += [
            f"{side}: {l}"
            for l in (
                summary.read_text().splitlines()
                if summary.exists()
                else ["FAIL no summary"]
            )
        ]
    print("\n".join(lines))
    print(f"results in {out}")
    return 0 if ok and not any("FAIL" in l for l in lines) else 1


if __name__ == "__main__":
    sys.exit(main())
