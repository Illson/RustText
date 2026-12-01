"""Ordinary RustText control for archived WM_NULL/title + main-process WS at 4s.

No Sublime launch, no audit input/marker. Historical and new runs are never pairs.
Fixture SHA must match the historical identity before any GUI process is launched.
Run only with a separately granted exclusive build/measurement slot.
"""
import argparse
import ctypes as c
from ctypes import wintypes as w
import datetime
import json
import os
from pathlib import Path
import random
import shutil
import subprocess
import time
import uuid
from run import Windows, StartupInfo, ProcessInfo, sha256


IDENTITIES = {
    "text1": ("notes-1mib.txt", 8192, "b9c35c7644c9403bd417fc932dfb1021c8f584456d2ca4e674946256d336a29b"),
    "text40": ("notes-40mib.txt", 327680, "658f3ea664ef31074910ae433659e139f2485c0b1bb2702e70eb7040720addf1"),
    "log256": ("events-256mib.log", 2097152, "378f036df9e5ce77217e2e295c47e6946aab6c54b62d9e9f38b83892c89a0940"),
}
SETTINGS = {"open_large_files_as_log": True, "auto_check_updates": False,
            "auto_check_updates_choice_made": True}


def historical_fixture(path, records, log):
    def line(index):
        if log:
            level = ["INFO", "INFO", "WARN", "ERROR"][index % 4]
            text = f"2026-11-28 12:34:{index % 60:02d}.000 [{level}] worker={index % 16:02d} request={index:07d} synthetic payload"
        else:
            text = f"Plain text line {index:07d}: notes from a synthetic benchmark document"
        if index == 0: text += " BENCH_FIRST"
        if index == records - 1: text += " BENCH_LAST"
        data = text.encode("ascii")
        if len(data) > 126: raise ValueError("Fixture template exceeds its record")
        return data.ljust(126, b".") + b"\r\n"
    with path.open("xb") as stream:
        stream.write(b"".join(line(index) for index in range(4096)))
        middle = b"".join(line(index) for index in range(4096, 8192))
        for unused in range(records // 4096 - 2): stream.write(middle)
        stream.write(b"".join(line(index) for index in range(records - 4096, records)))


def archive(repo, output):
    recent_path = repo / "docs/performance-runs/2026-11-29-startup-response.json"
    earlier_path = repo / "docs/performance-runs/2026-11-28-sublime-text.json"
    recent = json.loads(recent_path.read_text(encoding="utf-8"))
    earlier = json.loads(earlier_path.read_text(encoding="utf-8"))
    subset = {"source": str(recent_path.relative_to(repo)), "sourceSha256": sha256(recent_path),
        "environment": recent["environment"], "driver": recent["driver"],
        "builds": recent["comparison"]["builds"], "fixtures": recent["comparison"]["fixtures"],
        "signal": "WM_NULL response of visible main window/title; main-process working set near 4000ms; not document readiness",
        "observations": [row for row in recent["comparison"]["observations"] if row["pair"] > 0],
        "earlierSource": str(earlier_path.relative_to(repo)), "earlierSourceSha256": sha256(earlier_path),
        "earlierExecutables": earlier["executables"],
        "earlierObservations": [row for row in earlier["observations"] if row["pair"] > 0],
        "newObservationsPairedWithHistorical": False}
    (output / "archived-observations.json").write_text(json.dumps(subset, indent=2) + "\n", encoding="utf-8")
    return subset


def recent_check(profile, source, scenario):
    if source is None: return {"required": False}
    recent_path = profile / "dotnet-demo/recent-files.json"
    try:
        entries = json.loads(recent_path.read_text(encoding="utf-8"))
        entry = next(item for item in entries if os.path.normcase(item["path"]) == os.path.normcase(str(source)))
        mode = "log" if entry.get("view_as_log") else "editor"
        correct = mode == ("log" if scenario == "log256" else "editor")
        if scenario != "log256": correct = correct and entry.get("line_count") == IDENTITIES[scenario][1] + 1
        return {"required": True, "correct": correct, "mode": mode, "lineCount": entry.get("line_count")}
    except (OSError, ValueError, KeyError, StopIteration) as error:
        return {"required": True, "correct": False, "error": type(error).__name__}


def passed_control_observation(result):
    history = result.get("postCloseHistoryCheck")
    return (result.get("status") == "ok" and result.get("normalClose") is True
            and result.get("desktopClosed") is True and result.get("exitCode") == 0
            and isinstance(history, dict)
            and (history.get("required") is False
                 or (history.get("required") is True and history.get("correct") is True)))


def sample(args, output, source, scenario, iteration, order):
    import msvcrt
    profile = output / "profile"
    (profile / "dotnet-demo").mkdir(parents=True)
    shutil.copytree(args.seed.resolve(strict=True) / "native", profile / "native")
    (profile / "dotnet-demo/settings.json").write_text(json.dumps(SETTINGS), encoding="utf-8")
    win = Windows()
    signatures = [
        ("GetWindow", [w.HWND, w.UINT], w.HWND),
        ("GetWindowRect", [w.HWND, c.POINTER(w.RECT)], w.BOOL),
        ("GetWindowTextW", [w.HWND, w.LPWSTR, c.c_int], c.c_int),
        ("GetWindowLongPtrW", [w.HWND, c.c_int], w.LPARAM),
        ("SendMessageTimeoutW", [w.HWND, w.UINT, w.WPARAM, w.LPARAM, w.UINT, w.UINT, c.POINTER(c.c_size_t)], c.c_size_t),
    ]
    for name, arguments, result in signatures:
        method = getattr(win.u, name)
        method.argtypes, method.restype = arguments, result
    desktop = win.u.CreateDesktopW("RustTextHistoricalControl_" + uuid.uuid4().hex, None, None, 0, 0xc3, None)
    if not desktop: raise c.WinError(c.get_last_error())
    # Query the newly created name through the same user object API as preflight.
    win.u.GetUserObjectInformationW.argtypes = [w.HANDLE, c.c_int, c.c_void_p, w.DWORD, c.POINTER(w.DWORD)]
    win.u.GetUserObjectInformationW.restype = w.BOOL
    name_buffer = c.create_unicode_buffer(256)
    needed = w.DWORD()
    if not win.u.GetUserObjectInformationW(desktop, 2, name_buffer, c.sizeof(name_buffer), c.byref(needed)):
        win.u.CloseDesktop(desktop)
        raise c.WinError(c.get_last_error())
    info = ProcessInfo()
    result = {"app": "rusttext-ordinary-current", "scenario": scenario, "iteration": iteration, "order": order,
        "startedUtc": datetime.datetime.now(datetime.timezone.utc).isoformat(), "status": "failed",
        "windowMs": None, "responseMs": None, "titleResponseMs": None, "memoryAgeMs": None,
        "workingSetBytes": None, "peakWorkingSetBytes": None, "privateBytes": None,
        "signal": "WM_NULL/title + main-process WS at 4s, not document/model/raster readiness",
        "instrumentedAudit": False, "settings": SETTINGS, "inactiveDesktop": True, "inputDesktopSwitched": False}
    try:
        environment = {key: value for key, value in os.environ.items() if not key.startswith("RUSTTEXT_")}
        environment.update(RUSTTEXT_PROFILE_DIR=str(profile), RUSTTEXT_MEASURE="1")
        environment_block = c.create_unicode_buffer("\0".join(key + "=" + value for key, value in sorted(environment.items(), key=lambda item: item[0].upper())) + "\0\0")
        command = c.create_unicode_buffer(subprocess.list2cmdline([str(args.exe.resolve())] + ([str(source)] if source else [])))
        with (output / "stdout.txt").open("wb", buffering=0) as stdout, (output / "stderr.txt").open("wb", buffering=0) as stderr, open(os.devnull, "rb") as stdin:
            handles = [msvcrt.get_osfhandle(stream.fileno()) for stream in [stdin, stdout, stderr]]
            for handle in handles: os.set_handle_inheritable(handle, True)
            start = StartupInfo(cb=c.sizeof(StartupInfo), lpDesktop="WinSta0\\" + name_buffer.value,
                dwFlags=0x100, hStdInput=handles[0], hStdOutput=handles[1], hStdError=handles[2])
            launch = win.qpc()
            if not win.k.CreateProcessW(str(args.exe.resolve()), command, None, None, True, 0x400, environment_block,
                str(args.exe.resolve().parent), c.byref(start), c.byref(info)): raise c.WinError(c.get_last_error())
            win.k.CloseHandle(info.hThread)
            info.hThread = None
            result["pid"] = info.dwProcessId
            while (win.qpc() - launch) / win.frequency < 15:
                age = (win.qpc() - launch) * 1000 / win.frequency
                if result["memoryAgeMs"] is None and age >= 4000:
                    memory = win.sample(info.hProcess)
                    if memory is None: raise RuntimeError("Memory sample unavailable")
                    result.update(memoryAgeMs=(memory["qpc"] - launch) * 1000 / win.frequency,
                        workingSetBytes=memory["workingSetBytes"], peakWorkingSetBytes=memory["peakWorkingSetBytes"],
                        privateBytes=memory["privateBytes"], cpuMs=memory["userCpuMs"] + memory["kernelCpuMs"])
                if result["titleResponseMs"] is None:
                    for hwnd in win.windows(desktop, info.dwProcessId):
                        rect = w.RECT()
                        title_buffer = c.create_unicode_buffer(1024)
                        win.u.GetWindowRect(hwnd, c.byref(rect))
                        win.u.GetWindowTextW(hwnd, title_buffer, len(title_buffer))
                        if win.u.GetWindow(hwnd, 4) or win.u.GetWindowLongPtrW(hwnd, -20) & 0x08000000: continue
                        if rect.right - rect.left < 200 or rect.bottom - rect.top < 150 or not title_buffer.value: continue
                        if result["windowMs"] is None: result["windowMs"] = (win.qpc() - launch) * 1000 / win.frequency
                        returned = c.c_size_t()
                        if win.u.SendMessageTimeoutW(hwnd, 0, 0, 0, 2, 25, c.byref(returned)):
                            responded = (win.qpc() - launch) * 1000 / win.frequency
                            if result["responseMs"] is None: result["responseMs"] = responded
                            if source is None or source.name in title_buffer.value:
                                result.update(titleResponseMs=responded, title=title_buffer.value)
                                break
                if result["titleResponseMs"] is not None and result["memoryAgeMs"] is not None: break
                if win.k.WaitForSingleObject(info.hProcess, 0) == 0: raise RuntimeError("Process exited before sample")
                time.sleep(0.005)
            if result["titleResponseMs"] is None or result["memoryAgeMs"] is None: raise TimeoutError("Window/memory observation")
            if abs(result["memoryAgeMs"] - 4000) > 100: raise RuntimeError("Memory sample missed 100ms window")
            for hwnd in win.windows(desktop, info.dwProcessId): win.u.PostMessageW(hwnd, 0x10, 0, 0)
            result["normalClose"] = win.k.WaitForSingleObject(info.hProcess, 5000) == 0
            if not result["normalClose"]: raise RuntimeError("Normal shutdown timed out")
            result["status"] = "ok"
    except Exception as error:
        result["error"] = type(error).__name__ + ": " + str(error)
    finally:
        if info.hProcess:
            if win.k.WaitForSingleObject(info.hProcess, 0) != 0:
                result["terminatedOwnChild"] = bool(win.k.TerminateProcess(info.hProcess, 8))
                win.k.WaitForSingleObject(info.hProcess, 5000)
            exit_code = w.DWORD()
            win.k.GetExitCodeProcess(info.hProcess, c.byref(exit_code))
            result["exitCode"] = exit_code.value
            win.k.CloseHandle(info.hProcess)
        result["desktopClosed"] = bool(win.u.CloseDesktop(desktop))
        result["postCloseHistoryCheck"] = recent_check(profile, source, scenario)
        (output / "result.json").write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return result


def main(args):
    output = args.output.resolve()
    if output.exists(): raise SystemExit("Use a new historical-control directory")
    output.mkdir(parents=True)
    repo = Path(__file__).resolve().parents[3]
    archive(repo, output)
    build = json.loads((args.exe.resolve().parent / "build.json").read_text(encoding="utf-8-sig"))
    exe_sha = sha256(args.exe)
    if build.get("diagnosticEnabled") is not False or build.get("sha256") != exe_sha:
        raise SystemExit("Ordinary publish manifest/EXE identity mismatch")
    manifest = {"mode": "ordinary-control", "diagnosticEnabled": False, "ordinaryExeSha256": exe_sha,
        "build": build,
        "ordinaryExeBytes": args.exe.stat().st_size, "fixtureIdentities": {}, "observations": [],
        "historicalPairing": False, "settings": SETTINGS, "historicalSettingsBytesAvailable": False,
        "driverDifference": "Historical Python drivers are identified by SHA but their source was not retained; metric contract reconstructed from archived documentation"}
    fixtures = output / "fixtures"
    fixtures.mkdir()
    estimate = 3 * 1024**3
    manifest.update(estimatedPeakBytes=estimate, freeDiskBefore=shutil.disk_usage(output).free)
    if manifest["freeDiskBefore"] < estimate: raise SystemExit("Insufficient conservative disk budget")
    for scenario, (name, records, expected) in IDENTITIES.items():
        path = fixtures / name
        historical_fixture(path, records, scenario == "log256")
        observed = sha256(path)
        manifest["fixtureIdentities"][scenario] = {"name": name, "bytes": path.stat().st_size,
            "records": records, "expectedSha256": expected, "observedSha256": observed, "matched": observed == expected}
    (output / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    if not all(identity["matched"] for identity in manifest["fixtureIdentities"].values()):
        raise SystemExit("Historical fixture SHA mismatch; no GUI launch and no new/historical ratio")
    rng = random.Random(20261128)
    for iteration in range(args.iterations + 1):
        scenarios = ["empty", "text1", "text40", "log256"]
        rng.shuffle(scenarios)
        for order, scenario in enumerate(scenarios, 1):
            case = output / ("run" + str(iteration) + "-" + scenario)
            case.mkdir()
            source = fixtures / IDENTITIES[scenario][0] if scenario != "empty" else None
            result = sample(args, case, source, scenario, iteration, order)
            manifest["observations"].append({"scenario": scenario, "iteration": iteration, "order": order,
                "result": str(case.relative_to(output) / "result.json"), "status": result["status"]})
            (output / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
            print(json.dumps(manifest["observations"][-1]), flush=True)
            if not passed_control_observation(result):
                raise SystemExit("Functional/sample gate failed; remaining control cancelled")
    manifest["fixtureSha256After"] = {scenario: sha256(fixtures / identity[0]) for scenario, identity in IDENTITIES.items()}
    manifest["sourcesUnchanged"] = all(manifest["fixtureSha256After"][scenario] == identity[2] for scenario, identity in IDENTITIES.items())
    (output / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    if not manifest["sourcesUnchanged"]: raise SystemExit("Source fixture changed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", type=Path, required=True)
    parser.add_argument("--seed", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--iterations", type=int, default=6)
    main(parser.parse_args())
