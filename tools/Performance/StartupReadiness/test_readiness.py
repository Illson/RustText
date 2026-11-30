import json
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest

from run import passed_readiness
from summarize import expected_cases, main, paired_ratios, process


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

    def test_summary_rejects_different_executables_within_and_between_repeats(self):
        for changed_repeat in (1, 2):
            with self.subTest(changed_repeat=changed_repeat), TemporaryDirectory() as directory:
                root = Path(directory)
                first = self.write_ready_matrix(root / "first", "a" * 64, change_last=changed_repeat == 1)
                second = self.write_ready_matrix(root / "second", "a" * 64 if changed_repeat == 1 else "b" * 64)
                output = root / "summary"
                with self.assertRaisesRegex(ValueError, r"diagnostic EXE SHA-256 differs"):
                    main(SimpleNamespace(input=[first, second], output=output))
                self.assertFalse(output.exists())

    @staticmethod
    def write_ready_matrix(root, exe_sha256, change_last=False):
        root.mkdir()
        results = []
        resources = dict(qpc=6, workingSetBytes=1, privateBytes=1, peakWorkingSetBytes=1, peakCommitBytes=1,
                         userCpuMs=1, kernelCpuMs=1)
        cases = sorted(expected_cases(1))
        for index, (group, scenario, pair, condition) in enumerate(cases, 1):
            filename = f"result-{index}.json"
            phases = [
                dict(name="native-payload-start", qpc=1),
                dict(name="native-payload-ready", qpc=2),
                dict(name="input-probe-accepted", qpc=3),
                dict(name="ready-draw-submitted", qpc=4),
                dict(name="input-probe-restored", qpc=6),
                dict(name="ui-heartbeat-max-gap-ticks", qpc=6, value=1),
            ]
            raw = dict(exeSha256="b" * 64 if change_last and index == len(cases) else exe_sha256,
                       status="raster-confirmed", probeRestored=True, sourceUnchanged=True,
                       normalClose=True, desktopClosed=True, exitCode=0, phases=phases,
                       qpcFrequency=1000, launchQpc=0, rasterObservedQpc=5,
                       resourceSamples=[resources], resourcesAtObservationEnd=resources, profileSeed=None)
            (root / filename).write_text(json.dumps(raw), encoding="utf-8")
            results.append(dict(result=filename, group=group, scenario=scenario, pair=pair, condition=condition))
        (root / "manifest.json").write_text(json.dumps(dict(pairs=1, results=results)), encoding="utf-8")
        return root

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
