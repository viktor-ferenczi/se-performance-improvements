"""SE-2602 client driver: N clients join, spawn, then fly around the world's grids.

SSS_SLOT=<slot> python3 drive.py N SECONDS SAVE_DIR [--period 20] [--far 0.25]
Each client loops: admin-teleport 10-150 m from a random grid of the save, weighted by its
block count, or (--far share) 6-9 km away, out of sync range, fly with the jetpack (W held, random mouse turn), use what's in
front of it (terminals, inventories, doors). Prints one summary line per client at the end."""
import argparse, random, re, sys, threading, time
from pathlib import Path
sys.path.insert(0, str(Path(__file__).parent))
import rig

ap = argparse.ArgumentParser()
ap.add_argument("n", type=int); ap.add_argument("seconds", type=float); ap.add_argument("save")
ap.add_argument("--period", type=float, default=20); ap.add_argument("--far", type=float, default=0.25); ap.add_argument("--first", type=int, default=0)
a = ap.parse_args()

import xml.etree.ElementTree as ET
XT = "{http://www.w3.org/2001/XMLSchema-instance}type"
grids, weights = [], []
for e in ET.parse(Path(a.save) / "SANDBOX_0_0_0_.sbs").getroot().iter("MyObjectBuilder_EntityBase"):
    if e.get(XT) != "MyObjectBuilder_CubeGrid":
        continue
    pos = e.find("PositionAndOrientation/Position")
    grids.append(tuple(float(pos.get(k)) for k in "xyz"))
    weights.append(len(e.find("CubeBlocks")))
print(f"{len(grids)} grids, {sum(weights)} blocks", flush=True)
stats = {}
stop_at = None

def client(i):
    st = stats[i] = {"joined": False, "teleports": 0, "uses": 0, "used": 0, "errors": 0}
    api = rig.api(i)
    if not rig.spawn(api, 1800):
        print(f"c{i} no character", flush=True); return
    st["joined"] = True
    print(f"c{i} spawned", flush=True)
    try:
        if not api.get_character().get("jetpack"): api.key("X")
    except Exception: pass
    rnd = random.Random(i)
    while stop_at is None or time.monotonic() < stop_at:
        try:
            # mostly near a grid (by block count), sometimes out of sync range and back,
            # which makes the server stream the grids to that client again
            gx, gy, gz = rnd.choices(grids, weights)[0]
            d = rnd.uniform(6000, 9000) if rnd.random() < a.far else rnd.uniform(10, 150)
            v = [rnd.gauss(0, 1) for _ in range(3)]; n = sum(x * x for x in v) ** 0.5
            api.character_teleport(gx + v[0] / n * d, gy + v[1] / n * d, gz + v[2] / n * d)
            st["teleports"] += 1
            t0 = time.monotonic()
            while time.monotonic() - t0 < a.period and (stop_at is None or time.monotonic() < stop_at):
                api.set_input_state(keys=["W"] if rnd.random() < 0.7 else ["W", "Space"],
                                    mouse_x=rnd.randint(-40, 40), mouse_y=rnd.randint(-15, 15), mode="override")
                time.sleep(rnd.uniform(1.5, 4))
                api.clear_input_state()
                st["uses"] += 1
                try:
                    if api.character_use().get("used"): st["used"] += 1
                except Exception:
                    pass
                time.sleep(0.5)
                for _ in range(2):  # close what Use opened (terminal, inventory)
                    try:
                        if len(api.list_screens()) > 1: api.key("Escape")
                    except Exception: pass
        except Exception as e:
            st["errors"] += 1
            if st["errors"] < 5: print(f"c{i} error {e}", flush=True)
            time.sleep(3)

threads = [threading.Thread(target=client, args=(i,), daemon=True) for i in range(a.first, a.first + a.n)]
for t in threads: t.start()
# the clock starts once every client has spawned (or gave up)
while any(t.is_alive() and not stats.get(i, {}).get("joined") for i, t in zip(range(a.first, a.first + a.n), threads)):
    time.sleep(2)
print("all spawned", time.strftime("%H:%M:%S"), flush=True)
stop_at = time.monotonic() + a.seconds
for t in threads: t.join(a.seconds + 120)
for i in sorted(stats): print(f"c{i}", stats[i], flush=True)
