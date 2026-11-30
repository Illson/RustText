"""Reproduce paired summaries from the sanitized raw JSON; Python 3 standard library only."""
import json
import statistics
import sys
from collections import defaultdict
from pathlib import Path


def span(values, digits=3):
    def number(value):
        return f"{value:.6g}" if 0 < abs(value) < 0.01 else f"{value:.{digits}f}"
    return f"{number(statistics.median(values))} [{number(min(values))}; {number(max(values))}]"


def summaries(raw):
    groups = defaultdict(dict)
    for run in raw["runs"]:
        mode, series = run["mode"], run["series"]
        for line in run["stdout"]:
            row = line.split("\t")
            if mode == "core" and row[0] == "sample" and row[1] != "comparison":
                _, comparison, scenario, size, distribution, variant, pair, order, ms, allocated, g0, g1, g2, checksum = row
                assert variant in ("rope", comparison)
                assert int(order) == (1 if (int(pair) % 2 == 1) == (variant == "rope") else 2)
                key = (mode, series, int(size), distribution, scenario, comparison)
                groups[key][(int(pair), variant)] = (float(ms), int(allocated), int(g0), int(g1), int(g2))
            elif mode == "arena" and row[0] == "arena" and row[1] != "scenario":
                _, scenario, size, distribution, variant, pair, order, ms, allocated, checksum = row
                assert variant in ("nodes", "array")
                assert int(order) == (1 if (int(pair) % 2 == 1) == (variant == "nodes") else 2)
                key = (mode, series, int(size), distribution, scenario, "array")
                groups[key][(int(pair), variant)] = (float(ms), int(allocated))
            elif mode == "process" and row[0] == "process-pair" and row[1] != "repeat":
                _, repeat, pair, comparison, order, tag, scenario, variant, size, distribution, ms, allocated, private, peak_ws, payload, nodes, height, sampled_private, sampled_ws, samples = row
                assert tag == "open-process" and int(repeat) == series and int(samples) >= 2
                assert variant in ("rope", comparison)
                assert int(order) == (1 if (int(pair) % 2 == 1) == (variant == "rope") else 2)
                key = (mode, series, int(size), distribution, scenario, comparison)
                groups[key][(int(pair), variant)] = (int(private), int(peak_ws), int(sampled_private), int(sampled_ws))
    output = []
    for key, observations in sorted(groups.items()):
        mode, series, size, distribution, scenario, candidate = key
        baseline = "nodes" if mode == "arena" else "rope"
        metrics = ("private", "lifetime-peak-ws", "sampled-private", "sampled-ws") if mode == "process" else (("ms", "allocated", "gen0", "gen1", "gen2") if mode == "core" else ("ms", "allocated"))
        assert len(observations) == 12, key
        for index, metric in enumerate(metrics):
            before = [observations[(pair, baseline)][index] for pair in range(1, 7)]
            after = [observations[(pair, candidate)][index] for pair in range(1, 7)]
            ratios = [b/a for a, b in zip(before, after)] if all(before) else None
            output.append(dict(mode=mode, series=series, sizeMiB=size, distribution=distribution,
                scenario=scenario, candidate=candidate, metric=metric,
                baseline=before, candidateValues=after, pairedRatios=ratios))
    return output


def main():
    source = Path(sys.argv[1])
    raw = json.loads(source.read_text(encoding="utf-8"))
    result = summaries(raw)
    print("mode\tseries\tsizeMiB\tdistribution\tscenario\tcandidate\tmetric\tbaseline median[min;max]\tcandidate median[min;max]\tpaired ratio median[min;max]")
    for row in result:
        head = [str(row[name]) for name in ("mode", "series", "sizeMiB", "distribution", "scenario", "candidate", "metric")]
        print("\t".join(head + [span(row["baseline"]), span(row["candidateValues"]), span(row["pairedRatios"]) if row["pairedRatios"] else "undefined (zero baseline)"]))


if __name__ == "__main__":
    main()
