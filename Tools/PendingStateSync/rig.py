"""Paths and ports of the PendingStateSync rig, the same as rig.env: from the claimed slot in SSS_SLOT"""

import os
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
SLOT = int(os.environ["SSS_SLOT"])
TASK = (Path.home() / f".se-test/slots/{SLOT}/owner").read_text().strip()
ROOT = Path.home() / f".se-test/{TASK}-ds0"
TICK_LOG = ROOT / "tick.log"
REMOTE_PORT = 25000 + 10 * SLOT
WORKSPACE = Path(os.environ.get("SE_WORKSPACE", Path.home() / "ws/se"))
RUNTEST = WORKSPACE / "testing/parallel-test-work/run-test.sh"
# se_remote.py, the Remote plugin's Python client, from its checkout
REMOTE_SRC = Path(os.environ.get("REMOTE_SRC", WORKSPACE / "se1/plugins/remote"))
sys.path.insert(0, str(REMOTE_SRC / "skills/se-remote"))
from se_remote import RemoteAPI  # noqa: E402


def api(i: int) -> RemoteAPI:
    return RemoteAPI(f"http://127.0.0.1:{REMOTE_PORT + i}", username="admin", password="SpaceEngineers", timeout=30)


def spawn(client: RemoteAPI, timeout: float = 600) -> bool:
    """Waits for the world and a live character, pressing Respawn on the medical screen"""
    import time

    end = time.monotonic() + timeout
    while time.monotonic() < end:
        try:
            if client.get_state().get("ready") and client.get_character().get("state") not in (None, "dead"):
                return True
        except Exception:
            pass
        try:
            screens = client.list_screens()
            med = next((s.get("index", k) for k, s in enumerate(screens) if "Medical" in s.get("type", "")), None)
            if med is not None:
                # a new player picks a faction first (Join), then a spawn point
                try:
                    client.control_click(text="Join", screen=med)
                except Exception:
                    pass
                try:
                    client.control_set("m_respawnsTable", 0, screen=med)
                    time.sleep(1)
                    client.control_click(text="Respawn", screen=med)
                except Exception:
                    pass
        except Exception:
            pass
        time.sleep(3)
    return False
