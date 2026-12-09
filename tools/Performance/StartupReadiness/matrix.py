"""Diagnostic cache/profile pairs. Run only after an exclusive-slot grant.

Six pairs alternate AB/BA; repeat is a separate invocation/output directory.
No candidate speedup or Sublime comparison is implemented by this matrix.
"""
import argparse
import json
from pathlib import Path
import platform
import shutil
from types import SimpleNamespace
import run


CACHE_SCENARIOS = ("empty", "text1", "text40", "log256")


def check_observation(record, condition, path):
    if not run.passed_readiness(record):
        raise ValueError(f"{path}: observation failed the startup readiness gate")
    cache_matches = (record.get("nativeCacheAtLaunch") == [] if condition == "absent"
                     else run.reused_native_cache(record))
    if not cache_matches:
        raise ValueError(f"{path}: DLL cache does not match the {condition!r} condition")
    if condition in ("new", "initialized"):
        seeded = condition == "initialized"
        phases = {phase["name"] for phase in record.get("phases", [])}
        expected_state = "initialized-copy" if seeded else "new-with-explicit-settings"
        if (record.get("scenario") != "empty" or record.get("profileState") != expected_state
                or bool(record.get("profileSeed")) != seeded or "input-probe-accepted" not in phases
                or ("home-ready-before-test-command" in phases) == seeded):
            raise ValueError(f"{path}: startup tab does not match the {condition!r} profile condition")


def execute(args):
    if args.pairs < 1:
        raise SystemExit("Use at least one pair")
    output = args.output.resolve()
    if output.exists():
        raise SystemExit("Use a new matrix directory")
    output.mkdir(parents=True)
    # Max one 256 MiB fixture per sequential launch. Retained profiles/captures are
    # budgeted conservatively for all launches before any fixture is generated.
    cases = (len(CACHE_SCENARIOS) + 1) * args.pairs * 2
    budget = cases * 128 * 1024**2 + 1024**3
    free = shutil.disk_usage(output).free
    if free < budget:
        raise SystemExit("Insufficient conservative matrix disk budget")
    manifest = {"phase": "exclusive-diagnostic", "pairs": args.pairs,
        "platform": platform.platform(), "estimatedPeakBytes": budget, "freeDiskBefore": free,
        "conditions": "RustText cache absent/valid copies; OS cache is not flushed; fixture is SHA-read before launch",
        "comparison": "cache/profile budgets of one diagnostic EXE; no production speedup or Sublime comparison",
        "results": []}
    (output / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    for scenario in CACHE_SCENARIOS:
        for pair in range(args.pairs):
            for condition in (["absent", "valid"] if pair % 2 == 0 else ["valid", "absent"]):
                case = output / (scenario + "-p" + str(pair + 1) + "-" + condition)
                record = run.run(SimpleNamespace(exe=args.exe, output=case, scenario=scenario,
                    native_seed=args.seed if condition == "valid" else None, profile_seed=None,
                    corrupt_native=False, phase="exclusive", timeout=45, observe_seconds=4))
                manifest["results"].append({"group": "cache", "scenario": scenario, "pair": pair + 1,
                    "condition": condition, "result": str(case.relative_to(output) / "result.json"), "status": record["status"]})
                (output / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
                print(json.dumps(manifest["results"][-1]), flush=True)
                check_observation(record, condition, case / "result.json")
    for pair in range(args.pairs):
        for condition in (["new", "initialized"] if pair % 2 == 0 else ["initialized", "new"]):
            case = output / ("profile-p" + str(pair + 1) + "-" + condition)
            record = run.run(SimpleNamespace(exe=args.exe, output=case, scenario="empty",
                native_seed=args.seed if condition == "new" else None,
                profile_seed=args.seed if condition == "initialized" else None,
                corrupt_native=False, phase="exclusive", timeout=45, observe_seconds=4))
            manifest["results"].append({"group": "profile", "scenario": "empty", "pair": pair + 1,
                "condition": condition, "result": str(case.relative_to(output) / "result.json"), "status": record["status"]})
            (output / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
            print(json.dumps(manifest["results"][-1]), flush=True)
            check_observation(record, condition, case / "result.json")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", type=Path, required=True)
    parser.add_argument("--seed", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--pairs", type=int, default=6)
    execute(parser.parse_args())
