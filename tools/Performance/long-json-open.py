"""Repeat the six paired Windows launches from the long-line JSON report."""
import argparse
import ctypes
import hashlib
import json
import os
import subprocess
import tempfile
import time
import uuid
from ctypes import wintypes as w
from pathlib import Path


def api(dll, name, args, result=w.BOOL):
    func = getattr(dll, name)
    func.argtypes = args
    func.restype = result
    return func


def checked(result):
    if not result:
        raise ctypes.WinError(ctypes.get_last_error())
    return result


class StartupInfo(ctypes.Structure):
    _fields_ = [("cb", w.DWORD), ("reserved", w.LPWSTR), ("desktop", w.LPWSTR), ("title", w.LPWSTR),
                ("geometry_and_flags", w.DWORD * 8), ("show", w.WORD), ("reserved_size", w.WORD),
                ("reserved_data", w.LPVOID), ("handles", w.HANDLE * 3)]


class ProcessInfo(ctypes.Structure):
    _fields_ = [("process", w.HANDLE), ("thread", w.HANDLE), ("pid", w.DWORD), ("tid", w.DWORD)]


kernel = ctypes.WinDLL("kernel32", use_last_error=True)
user = ctypes.WinDLL("user32", use_last_error=True)
create_process = api(kernel, "CreateProcessW", [w.LPCWSTR, w.LPWSTR, w.LPVOID, w.LPVOID, w.BOOL,
    w.DWORD, w.LPVOID, w.LPCWSTR, ctypes.POINTER(StartupInfo), ctypes.POINTER(ProcessInfo)])
wait = api(kernel, "WaitForSingleObject", [w.HANDLE, w.DWORD], w.DWORD)
terminate = api(kernel, "TerminateProcess", [w.HANDLE, w.UINT])
close_handle = api(kernel, "CloseHandle", [w.HANDLE])
get_exit_code = api(kernel, "GetExitCodeProcess", [w.HANDLE, ctypes.POINTER(w.DWORD)])
create_desktop = api(user, "CreateDesktopW", [w.LPCWSTR, w.LPCWSTR, w.LPVOID, w.DWORD, w.DWORD, w.LPVOID], w.HANDLE)
close_desktop = api(user, "CloseDesktop", [w.HANDLE])
set_desktop = api(user, "SetThreadDesktop", [w.HANDLE])
get_desktop = api(user, "GetThreadDesktop", [w.DWORD], w.HANDLE)
get_thread = api(kernel, "GetCurrentThreadId", [], w.DWORD)
callback = ctypes.WINFUNCTYPE(w.BOOL, w.HWND, w.LPARAM)
enum_windows = api(user, "EnumDesktopWindows", [w.HANDLE, callback, w.LPARAM])
get_pid = api(user, "GetWindowThreadProcessId", [w.HWND, ctypes.POINTER(w.DWORD)], w.DWORD)
visible = api(user, "IsWindowVisible", [w.HWND])
get_title = api(user, "GetWindowTextW", [w.HWND, w.LPWSTR, ctypes.c_int], ctypes.c_int)
send = api(user, "SendMessageTimeoutW",
    [w.HWND, w.UINT, w.WPARAM, w.LPARAM, w.UINT, w.UINT, ctypes.POINTER(ctypes.c_size_t)], w.LPARAM)
post = api(user, "PostMessageW", [w.HWND, w.UINT, w.WPARAM, w.LPARAM])


def observe(exe, fixture, profile, desktop, desktop_name):
    env = {k: v for k, v in os.environ.items() if not k.startswith("RUSTTEXT_")}
    env.update(RUSTTEXT_PROFILE_DIR=str(profile), RUSTTEXT_MEASURE="1")
    block = ctypes.create_unicode_buffer("\0".join(f"{k}={v}" for k, v in sorted(env.items())) + "\0\0")
    info = StartupInfo()
    info.cb = ctypes.sizeof(info)
    info.desktop = desktop_name
    process = ProcessInfo()
    command = ctypes.create_unicode_buffer(subprocess.list2cmdline([str(exe), str(fixture)]))
    window = 0

    @callback
    def find(hwnd, _):
        nonlocal window
        pid = w.DWORD()
        get_pid(hwnd, ctypes.byref(pid))
        if pid.value == process.pid and visible(hwnd):
            title = ctypes.create_unicode_buffer(256)
            get_title(hwnd, title, len(title))
            if title.value.startswith(fixture.name + " "):
                window = hwnd
        return True

    recent = profile / "dotnet-demo" / "recent-files.json"
    result = ctypes.c_size_t()
    responded_ms = editor_lines = None
    responses = 0
    start = time.perf_counter()
    checked(create_process(str(exe), command, None, None, False, 0x400, block, str(exe.parent),
                           ctypes.byref(info), ctypes.byref(process)))
    close_handle(process.thread)
    try:
        while time.perf_counter() - start < 8:
            if wait(process.process, 0) != 258:  # WAIT_TIMEOUT: the process is still running.
                raise RuntimeError(f"{exe} exited before readiness was confirmed")
            if not window:
                enum_windows(desktop, find, 0)
            if window and recent.exists() and send(window, 0, 0, 0, 2, 50, ctypes.byref(result)):
                responses += 1
                if responses == 5:
                    entries = json.loads(recent.read_text(encoding="utf-8"))
                    entry = next((e for e in entries if e["path"] == str(fixture)), None)
                    if not entry or not entry.get("line_count") or entry.get("view_as_log") or entry.get("log"):
                        raise RuntimeError("The recent-file entry does not confirm ordinary editor mode")
                    responded_ms = round((time.perf_counter() - start) * 1000)
                    editor_lines = entry["line_count"]
                    break
            else:
                responses = 0
            time.sleep(0.03)
    finally:
        try:
            if window and wait(process.process, 0) == 258:
                post(window, 0x10, 0, 0)  # WM_CLOSE
            exited = wait(process.process, 1500) == 0
            if not exited:
                checked(terminate(process.process, 1))
                if wait(process.process, 3000) != 0:
                    raise RuntimeError(f"{exe} did not exit after termination")
            exit_code = w.DWORD()
            checked(get_exit_code(process.process, ctypes.byref(exit_code)))
        finally:
            close_handle(process.process)
    return {"responded_ms": responded_ms, "editor_lines": editor_lines, "closed": exited and exit_code.value == 0}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("baseline", type=Path)
    parser.add_argument("candidate", type=Path)
    parser.add_argument("output", type=Path, help="new directory for the run")
    args = parser.parse_args()
    apps = [("baseline", args.baseline.resolve(strict=True)), ("candidate", args.candidate.resolve(strict=True))]
    report = Path(__file__).resolve().parents[2] / "docs/performance-runs/2026-12-03-long-json-open.json"
    recipe = json.loads(report.read_text(encoding="utf-8"))["fixture"]
    data = (recipe["prefix"] + recipe["record"] * recipe["repeat"] + recipe["suffix"]).encode("ascii")
    digest = hashlib.sha256(data).hexdigest()
    if len(data) != recipe["bytes"] or digest != recipe["sha256"]:
        raise ValueError("The fixture does not match the recorded run")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)

    def sample(exe, content):
        with tempfile.TemporaryDirectory(dir=output) as folder:
            profile = Path(folder) / "profile"
            settings = profile / "dotnet-demo"
            settings.mkdir(parents=True)
            (settings / "settings.json").write_text(json.dumps({
                "word_wrap": True, "auto_check_updates": False, "auto_check_updates_choice_made": True
            }), encoding="utf-8")
            fixture = Path(folder) / "input.json"
            fixture.write_bytes(content)
            return observe(exe, fixture, profile, desktop, desktop_name)

    pairs = []
    original = checked(get_desktop(get_thread()))
    desktop_name = "RustTextLongLine_" + uuid.uuid4().hex
    desktop = checked(create_desktop(desktop_name, None, None, 0, 0x01ff, None))
    try:
        checked(set_desktop(desktop))
        control = sample(apps[0][1], b'{\r\n  "values":[1,2]\r\n}')
        if control["editor_lines"] != 3 or not control["closed"]:
            raise RuntimeError("The short control file did not open and close normally")
        sample(apps[1][1], data)
        for pair in range(6):
            results = {}
            for label, exe in (reversed(apps) if pair % 2 else apps):
                results[label] = sample(exe, data)
                print(f"Pair {pair + 1}, {label}: {results[label]}", flush=True)
            pairs.append(results)
    finally:
        try:
            checked(set_desktop(original))
        finally:
            checked(close_desktop(desktop))

    result = {"executable_sha256": {label: hashlib.sha256(exe.read_bytes()).hexdigest() for label, exe in apps},
              "fixture_sha256": digest, "pairs": pairs}
    (output / "paired-observations.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
