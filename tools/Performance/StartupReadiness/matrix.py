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


def execute(args):
    output = args.output.resolve()
    if output.exists():
        raise SystemExit("Use a new matrix directory")
    output.mkdir(parents=True)
    # Max one 256 MiB fixture per sequential launch. Retained profiles/captures are
    # budgeted conservatively for all launches before any fixture is generated.
    cases = 4 * args.pairs * 2 + args.pairs * 2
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
    for scenario in ["empty", "text1", "text40", "log256"]:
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
                if record["status"] != "raster-confirmed" or not all(record.get(key) for key in ["probeRestored", "sourceUnchanged", "normalClose", "desktopClosed"]):
                    raise SystemExit("Failed functional gate; remaining matrix cancelled")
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
            if record["status"] != "raster-confirmed" or not all(record.get(key) for key in ["probeRestored", "sourceUnchanged", "normalClose", "desktopClosed"]):
                raise SystemExit("Failed functional gate; remaining matrix cancelled")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", type=Path, required=True)
    parser.add_argument("--seed", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--pairs", type=int, default=6)
    execute(parser.parse_args())
