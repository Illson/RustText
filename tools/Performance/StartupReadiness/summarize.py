"""Clean diagnostic observations and derive budgets, without running the app."""
import argparse
import csv
import json
from pathlib import Path
import statistics as s

from run import passed_readiness


def process(root, repeat):
    manifest = json.loads((root / "manifest.json").read_text(encoding="utf-8"))
    for item in manifest["results"]:
        path = root / item["result"]
        raw = json.loads(path.read_text(encoding="utf-8"))
        if not passed_readiness(raw):
            raise ValueError(f"{path}: observation failed the startup readiness gate")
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


def main(args):
    observations = [record for index, root in enumerate(args.input, 1) for record in process(root, index)]
    args.output.mkdir(parents=True, exist_ok=False)
    rows = [record[0] for record in observations]
    with (args.output / "observations.csv").open("w", newline="", encoding="utf-8") as destination:
        writer = csv.DictWriter(destination, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)
    (args.output / "raw.jsonl").write_text("".join(json.dumps(record[1], ensure_ascii=False, separators=(",", ":")) + "\n" for record in observations), encoding="utf-8")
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
    ratios = []
    for repeat in [1, 2]:
        for group, scenario in sorted(set((row["group"], row["scenario"]) for row in rows)):
            a, b = ("absent", "valid") if group == "cache" else ("new", "initialized")
            for column in ["nativeTotalMs", "inputAcceptedMs", "cpuReadyDrawMs", "rasterObservedMs"]:
                values = []
                for pair in range(1, 7):
                    left = next(row for row in rows if (row["repeat"], row["group"], row["scenario"], row["pair"], row["condition"]) == (repeat, group, scenario, pair, a))
                    right = next(row for row in rows if (row["repeat"], row["group"], row["scenario"], row["pair"], row["condition"]) == (repeat, group, scenario, pair, b))
                    values.append(left[column] / right[column])
                ratios.append({"repeat": repeat, "group": group, "scenario": scenario, "metric": column,
                    "ratio": a + "/" + b, "pairs": values, "median": s.median(values), "min": min(values), "max": max(values)})
    (args.output / "summary.json").write_text(json.dumps({"groups": summary, "pairedRatios": ratios}, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({"observations": len(rows), "allRasterConfirmed": all(row["status"] == "raster-confirmed" for row in rows),
        "exeSha256": observations[0][1]["exeSha256"], "rawBytes": (args.output / "raw.jsonl").stat().st_size}))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--input", type=Path, action="append", required=True)
    parser.add_argument("--output", type=Path, required=True)
    main(parser.parse_args())
