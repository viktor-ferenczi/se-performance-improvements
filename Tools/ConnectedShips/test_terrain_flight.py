"""Run an isolated Moon replay with the filtered 97-grid save as the only argument."""

import hashlib
import os
from pathlib import Path
import shutil
import sys

os.environ.setdefault("CS_TASK", f"terrain-flight-{os.getpid()}")
import rig


def run(world):
    sector = world / "SANDBOX_0_0_0_.sbs"
    with sector.open("rb") as f:
        digest = hashlib.file_digest(f, "sha256").hexdigest()
    if digest != "d202f0466915e3ce3d5b428d9c1585bfbe75a6291c28bba4d4abbe9316efd6f0":
        raise ValueError("This regression needs the filtered 97-grid Moon fixture")
    if (
        rig._alive()
        or rig.WORLD.resolve() != rig.WORLD
        or world.is_relative_to(rig.WORLD)
        or rig.WORLD.is_relative_to(world)
    ):
        raise ValueError("Supply the fixture outside an idle isolated server directory")
    slot = rig.slot()
    try:
        for reserve in (False, True):
            if rig.WORLD.exists():
                shutil.rmtree(rig.WORLD)
            shutil.copytree(world, rig.WORLD, ignore=shutil.ignore_patterns("*B5"))
            rig.prepare_server(True, True)
            (rig.DATA / "Performance.cfg").write_text(
                "<PerformanceConfig><PhysicsClusterPadding>500</PhysicsClusterPadding>"
                "<HavokThreadCountMode>Manual</HavokThreadCountMode><HavokThreadCount>4</HavokThreadCount>"
                f"<ReservePlanetClusterSpace>{str(reserve).lower()}</ReservePlanetClusterSpace></PerformanceConfig>"
            )
            try:
                rig.start(180, need_gib=10)
                reply = rig.probe("terrain-flight", 160)
                print(f"reserve={reserve} {reply}", flush=True)
                result = rig.fields(reply)
                if not float(result["drop"]) >= 3 or int(result["distant"]) < 20:
                    raise RuntimeError("Missing fall or too few distant controls")
                if reserve:
                    if (
                        result["same"] != "True"
                        or not 1 <= int(result["wake"]) <= 5
                        or result["woke"] != "0"
                    ):
                        raise RuntimeError(
                            "Expected local wake without world replacement"
                        )
                elif result["same"] != "False" or int(result["woke"]) < 20:
                    raise RuntimeError("Control did not trigger a mass wake")
            finally:
                rig.kill()
    finally:
        rig._run(rig.PARALLEL / "slot.sh", "release", slot["SLOT"])


if __name__ == "__main__":
    run(Path(sys.argv[1]).resolve())
