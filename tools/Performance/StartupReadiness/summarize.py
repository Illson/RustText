"""Clean diagnostic observations and derive budgets, without running the app."""
import argparse
import csv
import json
from pathlib import Path
import re
import statistics as s

from matrix import CACHE_SCENARIOS
from run import passed_readiness


def paired_conditions(group):
    return ("absent", "valid") if group == "cache" else ("new", "initialized")


def expected_cases(pairs):
    groups = [("cache", scenario) for scenario in CACHE_SCENARIOS] + [("profile", "empty")]
    return {(group, scenario, pair, condition)
            for group, scenario in groups
            for pair in range(1, pairs + 1)
            for condition in paired_conditions(group)}


def process(root, repeat, exe_sha256=None):
    manifest_path = root / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    pairs = manifest.get("pairs")
    if type(pairs) is not int or pairs < 1:
        raise ValueError(f"{manifest_path}: expected a positive pair count")
    missing = expected_cases(pairs)
    for item in manifest["results"]:
        path = root / item["result"]
        raw = json.loads(path.read_text(encoding="utf-8"))
        if not passed_readiness(raw):
            raise ValueError(f"{path}: observation failed the startup readiness gate")
        observed_sha256 = raw.get("exeSha256")
        if not isinstance(observed_sha256, str) or not re.fullmatch(r"[a-fA-F0-9]{64}", observed_sha256):
            raise ValueError(f"{path}: missing or invalid diagnostic EXE SHA-256")
        observed_sha256 = observed_sha256.lower()
        if exe_sha256 is not None and observed_sha256 != exe_sha256:
            raise ValueError(f"{path}: diagnostic EXE SHA-256 differs ({observed_sha256}, expected {exe_sha256})")
        exe_sha256 = observed_sha256
        case = (item["group"], item["scenario"], item["pair"], item["condition"])
        if case not in missing:
            raise ValueError(f"{path}: unexpected or repeated matrix case {case}")
        missing.remove(case)
        phases = {phase["name"]: phase for phase in raw["phases"]}
        frequency = raw["qpcFrequency"]
        def elapsed(begin, end):
            return (phases[end]["qpc"] - phases[begin]["qpc"]) * 1000 / frequency if begin in phases and end in phases else None
        def endpoint(name):
            return (phases[name]["qpc"] - raw["launchQpc"]) * 1000 / frequency if name in phases else None
        row = {"repeat": repeat, "group": item["group"], "scenario": item["scenario"],
            "pair": item["pair"], "condition": item["condition"], "status": raw["status"],
            "managedEntryMs": endpoint("managed-entry"),
            "profileMs": elapsed("profile-start", "profile-ready"),
            "singleInstanceMs": elapsed("profile-ready", "single-instance-ready"),
            "nativeTotalMs": elapsed("native-payload-start", "native-payload-ready"),
            "nativeCacheMs": elapsed("native-manifest-ready", "native-materialize-ready"),
            "nativeLoadMs": sum(elapsed("native-load-" + name + "-start", "native-load-" + name + "-ready") or 0
                for name in ["libHarfBuzzSharp.dll", "libSkiaSharp.dll", "av_libglesv2.dll"]),
            "avaloniaBeforeXamlMs": elapsed("avalonia-start", "application-xaml-start"),
            "appXamlMs": elapsed("application-xaml-start", "application-xaml-ready"),
            "windowConstructMs": elapsed("window-constructor-start", "window-constructor-ready"),
            "windowXamlMs": elapsed("window-xaml-start", "window-xaml-ready"),
            "windowAfterXamlMs": elapsed("window-xaml-ready", "window-constructor-ready"),
            "windowOpenedMs": endpoint("window-opened"),
            "fileReadMs": elapsed("file-read-start", "file-read-ready"),
            "documentModelMs": elapsed("document-model-start", "document-model-ready"),
            "attachMs": elapsed("editor-attach-start", "editor-attach-ready"),
            "inputAcceptedMs": endpoint("input-probe-accepted") or endpoint("log-selection-probe-accepted"),
            "cpuReadyDrawMs": endpoint("ready-draw-submitted"),
            "rasterObservedMs": (raw["rasterObservedQpc"] - raw["launchQpc"]) * 1000 / frequency,
            "captureObserveOverCpuDrawMs": (raw["rasterObservedQpc"] - phases["ready-draw-submitted"]["qpc"]) * 1000 / frequency,
            "captureAckRestoreMs": (phases["input-probe-restored"]["qpc"] - raw["rasterObservedQpc"]) * 1000 / frequency,
            "maxUiGapMs": phases["ui-heartbeat-max-gap-ticks"]["value"] * 1000 / frequency,
            "sampleCount": len(raw["resourceSamples"])}
        last = raw["resourcesAtObservationEnd"]
        for column, source in [("workingSetAt4sMiB", "workingSetBytes"), ("privateAt4sMiB", "privateBytes"),
            ("osPeakWorkingSetMiB", "peakWorkingSetBytes"), ("osPeakCommitMiB", "peakCommitBytes")]:
            row[column] = last[source] / 1024**2
        row["sampledPeakPrivateMiB"] = max(sample["privateBytes"] for sample in raw["resourceSamples"]) / 1024**2
        row["mainProcessCpuAt4sMs"] = last["userCpuMs"] + last["kernelCpuMs"]
        row["observedThroughMs"] = (last["qpc"] - raw["launchQpc"]) * 1000 / frequency
        # Preserve phase timestamps/values, native cache hashes and final OS counters.
        # Periodic samples are reduced to count/min/max/first/last, explicitly.
        clean = {key: value for key, value in raw.items() if key not in ["resourceSamples", "exe", "profileSeed"]}
        clean["exe"] = "diagnostic/rusttext.exe"
        clean["profileSeed"] = "task-owned initialized empty profile copy" if raw["profileSeed"] else None
        clean.update(repeat=repeat, pair=item["pair"], group=item["group"], condition=item["condition"])
        clean["resourceSampling"] = {"count": len(raw["resourceSamples"]), "first": raw["resourceSamples"][0],
            "last": raw["resourceSamples"][-1], "sampledPeakPrivateBytes": max(sample["privateBytes"] for sample in raw["resourceSamples"]),
            "minimumWorkingSetBytes": min(sample["workingSetBytes"] for sample in raw["resourceSamples"]),
            "maximumWorkingSetBytes": max(sample["workingSetBytes"] for sample in raw["resourceSamples"]),
            "periodicSamplesRetained": False}
        yield row, clean
    if missing:
        raise ValueError(f"{manifest_path}: missing {len(missing)} matrix cases")


def paired_ratios(rows):
    by_group = {}
    for row in rows:
        key = (row["repeat"], row["group"], row["scenario"])
        by_group.setdefault(key, {}).setdefault(row["pair"], {})[row["condition"]] = row

    for (repeat, group, scenario), pairs in sorted(by_group.items()):
        a, b = paired_conditions(group)
        for column in ("nativeTotalMs", "inputAcceptedMs", "cpuReadyDrawMs", "rasterObservedMs"):
            values = [pair[a][column] / pair[b][column] for _, pair in sorted(pairs.items())]
            yield {"repeat": repeat, "group": group, "scenario": scenario, "metric": column,
                "ratio": a + "/" + b, "pairs": values, "median": s.median(values), "min": min(values), "max": max(values)}


def main(args):
    observations = []
    exe_sha256 = None
    for repeat, root in enumerate(args.input, 1):
        series = list(process(root, repeat, exe_sha256))
        exe_sha256 = series[0][1]["exeSha256"].lower()
        observations.extend(series)
    rows = [record[0] for record in observations]
    ratios = list(paired_ratios(rows))
    summary = []
    keys = sorted(set((row["repeat"], row["group"], row["scenario"], row["condition"]) for row in rows))
    for repeat, group, scenario, condition in keys:
        selected = [row for row in rows if (row["repeat"], row["group"], row["scenario"], row["condition"]) == (repeat, group, scenario, condition)]
        record = {"repeat": repeat, "group": group, "scenario": scenario, "condition": condition, "n": len(selected)}
        for column in rows[0]:
            values = [row[column] for row in selected if isinstance(row[column], (int, float)) and row[column] is not None]
            if values and column not in ["repeat", "pair"]:
                record[column] = {"median": s.median(values), "min": min(values), "max": max(values)}
        summary.append(record)
    args.output.mkdir(parents=True, exist_ok=False)
    with (args.output / "observations.csv").open("w", newline="", encoding="utf-8") as destination:
        writer = csv.DictWriter(destination, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)
    (args.output / "raw.jsonl").write_text("".join(json.dumps(record[1], ensure_ascii=False, separators=(",", ":")) + "\n" for record in observations), encoding="utf-8")
    (args.output / "summary.json").write_text(json.dumps({"groups": summary, "pairedRatios": ratios}, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({"observations": len(rows), "allRasterConfirmed": all(row["status"] == "raster-confirmed" for row in rows),
        "exeSha256": exe_sha256, "rawBytes": (args.output / "raw.jsonl").stat().st_size}))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--input", type=Path, action="append", required=True)
    parser.add_argument("--output", type=Path, required=True)
    main(parser.parse_args())
