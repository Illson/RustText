import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from run import passed_readiness
from summarize import paired_ratios, process


class ReadinessGateTests(unittest.TestCase):
    def test_summary_rejects_failed_observation_recorded_in_manifest(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "manifest.json").write_text(json.dumps({
                "pairs": 1,
                "results": [{"result": "result.json", "status": "raster-confirmed"}],
            }), encoding="utf-8")
            (root / "result.json").write_text(json.dumps({
                "status": "raster-confirmed",
                "probeRestored": True,
                "sourceUnchanged": True,
                "normalClose": True,
                "desktopClosed": True,
                "exitCode": 7,
            }), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, r"result\.json: observation failed"):
                list(process(root, 1))

    def test_summary_rejects_an_incomplete_matrix(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "manifest.json").write_text('{"pairs": 1, "results": []}', encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "missing 10 matrix cases"):
                list(process(root, 1))

    def test_ratios_support_one_repeat_with_a_single_pair(self):
        shared = {"repeat": 1, "group": "cache", "scenario": "empty", "pair": 1}
        metrics = ("nativeTotalMs", "inputAcceptedMs", "cpuReadyDrawMs", "rasterObservedMs")
        rows = [shared | {"condition": condition} | dict.fromkeys(metrics, value)
                for condition, value in (("absent", 12), ("valid", 8))]
        ratios = list(paired_ratios(rows))
        self.assertEqual(list(metrics), [ratio["metric"] for ratio in ratios])
        self.assertTrue(all(ratio["pairs"] == [1.5] for ratio in ratios))

    def test_requires_acknowledgement_clean_exit_and_unchanged_source(self):
        successful = {
            "status": "raster-confirmed",
            "probeRestored": True,
            "sourceUnchanged": True,
            "normalClose": True,
            "desktopClosed": True,
            "exitCode": 0,
        }
        self.assertTrue(passed_readiness(successful))

        for field, rejected in (
            ("status", "readiness-failed"),
            ("probeRestored", False),
            ("sourceUnchanged", False),
            ("normalClose", False),
            ("desktopClosed", False),
            ("exitCode", 7),
            ("exitCode", None),
        ):
            with self.subTest(field=field, value=rejected):
                self.assertFalse(passed_readiness(successful | {field: rejected}))
