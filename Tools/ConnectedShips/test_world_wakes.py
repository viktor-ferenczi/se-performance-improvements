"""Offline regression tests for the world reorder comparison and launch settings."""

import io
import os
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
from unittest.mock import patch

import world_wakes


def trace(request, motion="", retained=False):
    lines = [f"0 {request}", "0 reorder awake=2"]
    if retained:
        lines.extend(["0 kept world=1", "0 done awake=2"])
    else:
        lines.append("0 done awake=18")
    lines.append(f"0 step ms={1 if retained else 2} callbacks=0 islands=2")
    if motion:
        lines.append(f"1 motion x={motion}")
    lines.append("1 step ms=1 callbacks=0 islands=2")
    return "\n".join(lines)


class WorldWakesTest(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()

    def compare(self, baseline, candidate):
        first, second = self.root / "a.txt", self.root / "b.txt"
        first.write_text(baseline)
        second.write_text(candidate)
        with redirect_stdout(io.StringIO()) as output:
            world_wakes.compare(first, second)
        return output.getvalue()

    def test_approach_is_diagnostic_even_when_the_numbers_improve(self):
        start = "approach position=X:10 Y:0 Z:0"
        for x, drift in [("9", "0.0000"), ("8.5075", "0.4925")]:
            with self.subTest(x=x):
                output = self.compare(trace(start, "9"), trace(start, x, retained=True))
                self.assertIn("DIAGNOSTIC", output)
                self.assertIn(f"max_x_delta_m={drift}", output)
                self.assertNotIn("PASS", output)

    def test_approach_rejects_different_starts_or_sample_ticks(self):
        baseline = trace("approach position=X:10", "9")
        moved = baseline.replace("1 motion x=9\n", "").replace(
            "0 step", "0 motion x=9\n0 step"
        )
        for changed in (baseline.replace("X:10", "X:20"), moved):
            with self.assertRaisesRegex(SystemExit, "unmatched"):
                self.compare(baseline, changed)

    def test_approach_reports_largest_difference_even_when_endpoints_match(self):
        baseline = (
            trace("approach position=X:10", "9")
            + "\n2 motion x=8\n2 step ms=1 callbacks=0 islands=2"
        )
        result = self.compare(baseline, baseline.replace("x=9", "x=9.125"))
        self.assertIn("samples=2 max_x_delta_m=0.1250", result)

    def test_approach_requires_valid_samples(self):
        for x in ("", "nan"):
            with self.assertRaises(ValueError):
                self.compare(trace("approach position=X:10", x), trace("request 1"))

    def test_scripted_replay_still_requires_improvement(self):
        baseline = trace("request 1")
        candidate = trace("request 1", retained=True)
        self.assertIn("PASS", self.compare(baseline, candidate))
        with self.assertRaisesRegex(SystemExit, "no reduction"):
            self.compare(baseline, baseline)
        with self.assertRaisesRegex(SystemExit, "percentiles"):
            self.compare(baseline, candidate.replace("ms=1", "ms=2"))
        with self.assertRaisesRegex(SystemExit, "unmatched"):
            self.compare(baseline, trace("request 2", retained=True))

    def test_server_guard_arguments(self):
        rig = world_wakes.rig
        with (
            patch.multiple(
                rig,
                DATA=self.root,
                LOG=self.root / "server.log",
                PID=self.root / "server.pid",
                PROBE_DIR=self.root / "probe",
            ),
            patch.object(
                rig.subprocess, "Popen", side_effect=RuntimeError("captured")
            ) as launch,
        ):
            for options, guard, gib in (
                ({}, "run-test.sh", "5"),
                ({"need_gib": 10}, "run-test.sh", "10"),
                ({"bench": True, "need_gib": 10}, "run-bench.sh", "10"),
            ):
                with self.subTest(options=options):
                    with self.assertRaisesRegex(RuntimeError, "captured"):
                        rig.start(**options)
                    self.assertEqual(
                        launch.call_args.args[0][:4],
                        [str(rig.PARALLEL / guard), "se1", gib, "--"],
                    )

    def test_launch_uses_shared_timeout(self):
        source = self.root / "fixture"
        source.mkdir()
        for name in ("Sandbox.sbc", "Sandbox_config.sbc", "SANDBOX_0_0_0_.sbs"):
            (source / name).touch()
        args = SimpleNamespace(world=source, detail=False, terrain=False, approach=None)
        with patch.object(world_wakes, "rig") as rig, patch.dict(os.environ):
            rig.WORLD = self.root / "disposable"
            rig.DATA = self.root
            rig._alive.return_value = None
            world_wakes.run_arm(args, keep=False)
            rig.start.assert_called_once_with(bench=True, need_gib=10)
