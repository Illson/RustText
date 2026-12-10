"""Preserve archived and new WM_NULL/WS observations without cross-date pairing."""
import argparse
import csv
import hashlib
import json
from pathlib import Path
import re
import shutil
import statistics

from historical_control import passed_control_observation


def main(args):
    output = args.output.resolve()
    build_path = args.build / "build.json"
    build_bytes = build_path.read_bytes()
    build = json.loads(build_bytes)
    exe_sha256 = build.get("sha256")
    if build.get("diagnosticEnabled") is not False or not isinstance(exe_sha256, str) or not re.fullmatch(r"[a-f0-9]{64}", exe_sha256):
        raise ValueError(f"{build_path}: expected a SHA-256 for an ordinary EXE")
    archived = json.loads((args.series[0] / "archived-observations.json").read_text(encoding="utf-8"))
    rows, raw, warmups, manifests = [], [], [], []
    for series, folder in enumerate(args.series, 1):
        manifest_path = folder / "manifest.json"
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        observed_sha256 = manifest.get("ordinaryExeSha256")
        if observed_sha256 != exe_sha256:
            raise ValueError(f"{manifest_path}: ordinary EXE SHA-256 differs ({observed_sha256}, expected {exe_sha256})")
        manifest["series"] = series
        manifests.append(manifest)
        for item in manifest["observations"]:
            path = folder / item["result"]
            record = json.loads(path.read_text(encoding="utf-8"))
            if not passed_control_observation(record):
                raise ValueError(f"{path}: observation failed the historical control gate")
            record["series"] = series
            record["historicalPairing"] = False
            if record["iteration"] == 0:
                warmups.append(record)
                continue
            raw.append(record)
            rows.append({"series": series, "scenario": record["scenario"], "iteration": record["iteration"],
                "order": record["order"], "startedUtc": record["startedUtc"], "windowMs": record["windowMs"],
                "responseMs": record["responseMs"], "titleResponseMs": record["titleResponseMs"],
                "memoryAgeMs": record["memoryAgeMs"], "workingSetBytes": record["workingSetBytes"],
                "peakWorkingSetBytes": record["peakWorkingSetBytes"], "privateBytes": record["privateBytes"],
                "cpuMs": record["cpuMs"], "normalClose": record["normalClose"], "desktopClosed": record["desktopClosed"],
                "exitCode": record["exitCode"], "historyCorrect": record["postCloseHistoryCheck"].get("correct", True)})
        if manifest.get("sourcesUnchanged") is not True:
            raise ValueError(f"{manifest_path}: source fixtures did not pass verification")

    def stats(values):
        return {"n": len(values), "median": statistics.median(values), "min": min(values), "max": max(values)}
    summary = {"historical": [], "ordinary": [], "newHistoricalPairing": False}
    for date, records in [("2026-11-29", archived["observations"]), ("2026-11-28", archived["earlierObservations"])]:
        for app in sorted(set(record["app"] for record in records)):
            for scenario in ["empty", "text1", "text40", "log256"]:
                selected = [record for record in records if record["app"] == app and record["scenario"] == scenario]
                if len(selected) != 6: raise ValueError("Historical count must be six measured observations")
                summary["historical"].append({"date": date, "app": app, "scenario": scenario,
                    "titleResponseMs": stats([record["titleResponseMs"] for record in selected]),
                    "workingSetMiB": stats([record["workingSetBytes"] / 1024**2 for record in selected])})
    for series in range(1, len(args.series) + 1):
        for scenario in ["empty", "text1", "text40", "log256"]:
            selected = [record for record in rows if record["series"] == series and record["scenario"] == scenario]
            if len(selected) != 6: raise ValueError("Ordinary count must be six measured observations")
            summary["ordinary"].append({"series": series, "scenario": scenario,
                "titleResponseMs": stats([record["titleResponseMs"] for record in selected]),
                "workingSetMiB": stats([record["workingSetBytes"] / 1024**2 for record in selected]),
                "maxMemoryAgeErrorMs": max(abs(record["memoryAgeMs"] - 4000) for record in selected)})
    validation = {"measured": len(raw), "excludedWarmups": len(warmups), "statusOk": sum(record["status"] == "ok" for record in raw),
        "normalClose": sum(record["normalClose"] is True for record in raw),
        "desktopClosed": sum(record["desktopClosed"] is True for record in raw),
        "exitZero": sum(record["exitCode"] == 0 for record in raw),
        "historyPassedOrNotRequired": sum(record["postCloseHistoryCheck"].get("correct", True) for record in raw),
        "maxMemoryAgeErrorMs": max(abs(record["memoryAgeMs"] - 4000) for record in raw),
        "allFixturesMatched": all(all(identity["matched"] for identity in manifest["fixtureIdentities"].values()) for manifest in manifests),
        "allSourcesUnchanged": all(manifest["sourcesUnchanged"] for manifest in manifests), "historicalPairing": False}

    output.mkdir(parents=True, exist_ok=False)
    (output / "archived-observations.json").write_text(json.dumps(archived, indent=2) + "\n", encoding="utf-8")
    for filename, records in [("ordinary-observations.jsonl", raw), ("warmups-excluded.jsonl", warmups)]:
        (output / filename).write_text("".join(json.dumps(record, ensure_ascii=False, separators=(",", ":")) + "\n" for record in records), encoding="utf-8")
    with (output / "ordinary-observations.csv").open("w", newline="", encoding="utf-8") as destination:
        writer = csv.DictWriter(destination, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)
    (output / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    (output / "control-manifests.json").write_text(json.dumps(manifests, indent=2) + "\n", encoding="utf-8")
    (output / "validation.json").write_text(json.dumps(validation, indent=2) + "\n", encoding="utf-8")
    if args.excluded_attempt:
        failure = json.loads(args.excluded_attempt.read_text(encoding="utf-8"))
        failure["exclusionReason"] = "Harness EnumDesktopWindows FALSE/LastError0 before any window; own child stopped; no measured sample; fixed in helper before both completed series"
        (output / "excluded-harness-attempt.json").write_text(json.dumps(failure, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    (output / "build.json").write_bytes(build_bytes)
    shutil.copyfile(args.build / "publish.log", output / "publish.log")
    report = []
    for filename in ["2026-11-29-startup-response.json", "2026-11-28-sublime-text.json"]:
        path = Path(__file__).resolve().parents[3] / "docs/performance-runs" / filename
        report.append({"source": "docs/performance-runs/" + filename,
            "sha256RawWorkingTreeBytes": hashlib.sha256(path.read_bytes()).hexdigest(),
            "sha256Utf8Lf": hashlib.sha256(path.read_text(encoding="utf-8").encode("utf-8")).hexdigest()})
    (output / "source-identities.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    drivers = []
    for filename in ["PublishOrdinary.ps1", "historical_control.py", "run.py"]:
        path = Path(__file__).resolve().parent / filename
        drivers.append({"path": "tools/Performance/StartupReadiness/" + filename,
            "sha256RawWorkingTreeBytes": hashlib.sha256(path.read_bytes()).hexdigest(),
            "sha256Utf8Lf": hashlib.sha256(path.read_text(encoding="utf-8").encode("utf-8")).hexdigest()})
    (output / "control-driver-identities.json").write_text(json.dumps(drivers, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(validation))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--series", type=Path, action="append", required=True)
    parser.add_argument("--build", type=Path, required=True)
    parser.add_argument("--excluded-attempt", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    main(parser.parse_args())
