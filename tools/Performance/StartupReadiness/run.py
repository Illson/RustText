"""Launch only the diagnostic RustText EXE on a disposable inactive desktop.

The input desktop is never switched. A captured marker proves a window raster,
not monitor presentation. Routed TextInput is performed by diagnostic app code;
this is not a hardware keyboard latency test. Timings include instrumentation.
"""
import argparse
import ctypes as c
from ctypes import wintypes as w
import hashlib
import json
import os
from pathlib import Path, PureWindowsPath
import shutil
import struct
import subprocess
import time
import uuid


NATIVE_DLLS = ("libHarfBuzzSharp.dll", "libSkiaSharp.dll", "av_libglesv2.dll")


class StartupInfo(c.Structure):
    _fields_ = [("cb", w.DWORD), ("lpReserved", w.LPWSTR), ("lpDesktop", w.LPWSTR),
        ("lpTitle", w.LPWSTR), ("dwX", w.DWORD), ("dwY", w.DWORD),
        ("dwXSize", w.DWORD), ("dwYSize", w.DWORD), ("dwXCountChars", w.DWORD),
        ("dwYCountChars", w.DWORD), ("dwFillAttribute", w.DWORD), ("dwFlags", w.DWORD),
        ("wShowWindow", w.WORD), ("cbReserved2", w.WORD), ("lpReserved2", c.c_void_p),
        ("hStdInput", w.HANDLE), ("hStdOutput", w.HANDLE), ("hStdError", w.HANDLE)]


class ProcessInfo(c.Structure):
    _fields_ = [("hProcess", w.HANDLE), ("hThread", w.HANDLE),
                ("dwProcessId", w.DWORD), ("dwThreadId", w.DWORD)]


class MemoryCounters(c.Structure):
    _fields_ = [("cb", w.DWORD), ("PageFaultCount", w.DWORD)] + [(name, c.c_size_t) for name in
        ["PeakWorkingSetSize", "WorkingSetSize", "QuotaPeakPagedPoolUsage", "QuotaPagedPoolUsage",
         "QuotaPeakNonPagedPoolUsage", "QuotaNonPagedPoolUsage", "PagefileUsage", "PeakPagefileUsage", "PrivateUsage"]]


def sha256(path):
    digest = hashlib.sha256()
    with path.open("rb") as source:
        for data in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(data)
    return digest.hexdigest()


def native_inventory(profile):
    return [{"path": str(path.relative_to(profile)), "bytes": path.stat().st_size, "sha256": sha256(path)}
            for path in sorted((profile / "native").glob("*/*.dll"))] if (profile / "native").exists() else []


def reused_native_cache(result):
    before = result.get("nativeCacheAtLaunch")
    # The bootstrap verifies DLL hashes and publishes repairs or extractions in new directories.
    if not before or before != result.get("nativeCacheAfter"):
        return False
    phases = {phase["name"] for phase in result.get("phases", ())}
    paths = {PureWindowsPath(entry["path"]) for entry in before}
    return all(f"native-load-{name}-ready" in phases for name in NATIVE_DLLS) and any(
        all(directory / name in paths for name in NATIVE_DLLS) for directory in {path.parent for path in paths})


def passed_readiness(result):
    return (result.get("status") == "raster-confirmed" and result.get("exitCode") == 0
            and all(result.get(key) is True for key in
                    ("probeRestored", "sourceUnchanged", "normalClose", "desktopClosed")))


def fixture(path, size, as_log):
    # Short ASCII lines; decoding width equals byte count. Both sentinels checked.
    head = b"BEGIN_SENTINEL startup audit\r\n"
    tail = b"END_SENTINEL startup audit\r\n"
    line = (b"2026-11-30T00:00:00 INFO fixed startup audit fixture 0123456789\r\n" if as_log
            else b"Plain text startup fixture with letters and numbers abcdef 0123456789\r\n")
    block = line * 16384
    remaining = size - len(head) - len(tail)
    with path.open("xb") as target:
        target.write(head)
        while remaining:
            amount = min(remaining, len(block))
            target.write(block[:amount])
            remaining -= amount
        target.write(tail)


class Windows:
    def __init__(self):
        self.u = c.WinDLL("user32", use_last_error=True)
        self.k = c.WinDLL("kernel32", use_last_error=True)
        self.g = c.WinDLL("gdi32", use_last_error=True)
        self.callback = c.WINFUNCTYPE(w.BOOL, w.HWND, w.LPARAM)
        signatures = [
            (self.u, "CreateDesktopW", [w.LPCWSTR, w.LPCWSTR, c.c_void_p, w.DWORD, w.DWORD, c.c_void_p], w.HANDLE),
            (self.u, "CloseDesktop", [w.HANDLE], w.BOOL),
            (self.u, "EnumDesktopWindows", [w.HANDLE, self.callback, w.LPARAM], w.BOOL),
            (self.u, "GetWindowThreadProcessId", [w.HWND, c.POINTER(w.DWORD)], w.DWORD),
            (self.u, "IsWindowVisible", [w.HWND], w.BOOL),
            (self.u, "GetClientRect", [w.HWND, c.POINTER(w.RECT)], w.BOOL),
            (self.u, "GetDC", [w.HWND], w.HDC),
            (self.u, "ReleaseDC", [w.HWND, w.HDC], c.c_int),
            (self.u, "PrintWindow", [w.HWND, w.HDC, w.UINT], w.BOOL),
            (self.u, "PostMessageW", [w.HWND, w.UINT, w.WPARAM, w.LPARAM], w.BOOL),
            (self.g, "CreateCompatibleDC", [w.HDC], w.HDC),
            (self.g, "CreateDIBSection", [w.HDC, c.c_void_p, w.UINT, c.POINTER(c.c_void_p), w.HANDLE, w.DWORD], w.HBITMAP),
            (self.g, "SelectObject", [w.HDC, w.HGDIOBJ], w.HGDIOBJ),
            (self.g, "DeleteObject", [w.HGDIOBJ], w.BOOL),
            (self.g, "DeleteDC", [w.HDC], w.BOOL),
            (self.k, "CreateProcessW", [w.LPCWSTR, w.LPWSTR, c.c_void_p, c.c_void_p, w.BOOL, w.DWORD, c.c_void_p, w.LPCWSTR, c.POINTER(StartupInfo), c.POINTER(ProcessInfo)], w.BOOL),
            (self.k, "WaitForSingleObject", [w.HANDLE, w.DWORD], w.DWORD),
            (self.k, "TerminateProcess", [w.HANDLE, w.UINT], w.BOOL),
            (self.k, "GetExitCodeProcess", [w.HANDLE, c.POINTER(w.DWORD)], w.BOOL),
            (self.k, "K32GetProcessMemoryInfo", [w.HANDLE, c.POINTER(MemoryCounters), w.DWORD], w.BOOL),
            (self.k, "GetProcessTimes", [w.HANDLE, c.POINTER(w.FILETIME), c.POINTER(w.FILETIME), c.POINTER(w.FILETIME), c.POINTER(w.FILETIME)], w.BOOL),
            (self.k, "CloseHandle", [w.HANDLE], w.BOOL),
            (self.k, "QueryPerformanceCounter", [c.POINTER(c.c_longlong)], w.BOOL),
            (self.k, "QueryPerformanceFrequency", [c.POINTER(c.c_longlong)], w.BOOL),
        ]
        for library, name, args, result in signatures:
            method = getattr(library, name)
            method.argtypes, method.restype = args, result
        frequency = c.c_longlong()
        self.k.QueryPerformanceFrequency(c.byref(frequency))
        self.frequency = frequency.value

    def qpc(self):
        value = c.c_longlong()
        self.k.QueryPerformanceCounter(c.byref(value))
        return value.value

    def sample(self, process):
        memory = MemoryCounters(cb=c.sizeof(MemoryCounters))
        if not self.k.K32GetProcessMemoryInfo(process, c.byref(memory), c.sizeof(memory)):
            return None
        values = [w.FILETIME() for unused in range(4)]
        cpu_ok = self.k.GetProcessTimes(process, *(c.byref(value) for value in values))
        ticks = lambda item: (item.dwHighDateTime << 32) | item.dwLowDateTime
        return {"qpc": self.qpc(), "workingSetBytes": memory.WorkingSetSize,
            "peakWorkingSetBytes": memory.PeakWorkingSetSize, "privateBytes": memory.PrivateUsage,
            "peakCommitBytes": memory.PeakPagefileUsage, "pageFaults": memory.PageFaultCount,
            "userCpuMs": ticks(values[3]) / 10000 if cpu_ok else None,
            "kernelCpuMs": ticks(values[2]) / 10000 if cpu_ok else None}

    def windows(self, desktop, pid):
        result = []
        @self.callback
        def visit(hwnd, unused):
            owner = w.DWORD()
            self.u.GetWindowThreadProcessId(hwnd, c.byref(owner))
            if owner.value == pid and self.u.IsWindowVisible(hwnd):
                result.append(hwnd)
            return True
        c.set_last_error(0)
        if not self.u.EnumDesktopWindows(desktop, visit, 0) and c.get_last_error():
            raise c.WinError(c.get_last_error())
        return result

    def capture(self, hwnd):
        rect = w.RECT()
        if not self.u.GetClientRect(hwnd, c.byref(rect)):
            return {"error": "GetClientRect"}, None
        width, height = rect.right, rect.bottom
        if width <= 0 or height <= 0 or width * height > 16_000_000:
            return {"error": "invalid dimensions", "width": width, "height": height}, None
        dc = self.u.GetDC(hwnd)
        memory = self.g.CreateCompatibleDC(dc)
        bits = c.c_void_p()
        header = struct.pack("IiiHHIIiiII", 40, width, -height, 1, 32, 0, width * height * 4, 0, 0, 0, 0)
        bitmap = self.g.CreateDIBSection(dc, c.create_string_buffer(header), 0, c.byref(bits), None, 0)
        if not bitmap or not bits.value:
            if memory: self.g.DeleteDC(memory)
            if dc: self.u.ReleaseDC(hwnd, dc)
            return {"error": "CreateDIBSection", "win32Error": c.get_last_error()}, None
        previous = self.g.SelectObject(memory, bitmap)
        try:
            c.memset(bits, 0, width * height * 4)
            ok = bool(self.u.PrintWindow(hwnd, memory, 3))  # CLIENTONLY | RENDERFULLCONTENT
            pixels = c.string_at(bits, width * height * 4)
            matches = sum(pixels[i:i + 3] == b"\x7a\xcf\x31" for i in range(0, len(pixels), 4))
            # Sixteen consecutive exact marker pixels avoid unrelated color hits.
            row_match = b"\x7a\xcf\x31\xff" * 16 in pixels or b"\x7a\xcf\x31\x00" * 16 in pixels
            bmp = b"BM" + struct.pack("IHHI", 54 + len(pixels), 0, 0, 54) + header + pixels
            return {"api": "PrintWindow", "apiSucceeded": ok, "width": width, "height": height,
                    "markerPixels": matches, "markerRowFound": row_match,
                    "rasterConfirmed": ok and matches >= 64 and row_match,
                    "gpuPresentationProved": False}, bmp
        finally:
            self.g.SelectObject(memory, previous)
            self.g.DeleteObject(bitmap)
            self.g.DeleteDC(memory)
            self.u.ReleaseDC(hwnd, dc)


def run(args):
    if os.name != "nt":
        raise SystemExit("Windows required")
    import msvcrt
    exe = args.exe.resolve(strict=True)
    output = args.output.resolve()
    if output.exists():
        raise SystemExit("Use a new output directory")
    output.mkdir(parents=True)
    profile = output / "profile"
    if args.profile_seed:
        shutil.copytree(args.profile_seed.resolve(strict=True), profile)
    else:
        (profile / "dotnet-demo").mkdir(parents=True)
    if args.native_seed:
        if (profile / "native").exists():
            raise SystemExit("Profile seed and native seed both supply a cache")
        shutil.copytree(args.native_seed.resolve(strict=True) / "native", profile / "native")
    cache_before = native_inventory(profile)
    if args.corrupt_native:
        candidates = list((profile / "native").glob("*/libSkiaSharp.dll"))
        if len(candidates) != 1:
            raise SystemExit("Corruption probe requires exactly one copied libSkiaSharp.dll")
        with candidates[0].open("r+b") as damaged:
            first = damaged.read(1)
            damaged.seek(0)
            damaged.write(bytes([first[0] ^ 0xff]))
    settings = {"auto_check_updates": False, "auto_check_updates_choice_made": True,
                "open_large_files_as_log": args.scenario == "log256", "word_wrap": False}
    (profile / "dotnet-demo" / "settings.json").write_text(json.dumps(settings), encoding="utf-8")
    sizes = {"empty": 0, "text1": 1024**2, "text40": 40 * 1024**2, "log256": 256 * 1024**2}
    size = sizes[args.scenario]
    free = shutil.disk_usage(output).free
    estimated = size + 1024**3  # native extraction, snapshots and conservative spare
    if free < estimated:
        raise SystemExit("Insufficient free space for conservative task estimate")
    source = output / ("fixture.log" if args.scenario == "log256" else "fixture.txt")
    if size:
        fixture(source, size, args.scenario == "log256")
    original_hash = sha256(source) if size else None
    win = Windows()
    desktop_name = "RustTextStartupAudit_" + uuid.uuid4().hex
    desktop = win.u.CreateDesktopW(desktop_name, None, None, 0, 0xc3, None)
    if not desktop:
        raise c.WinError(c.get_last_error())
    info = ProcessInfo()
    result = {"scenario": args.scenario, "phase": args.phase,
        "exe": str(exe), "exeSha256": sha256(exe), "fixtureBytes": size,
        "fixtureSha256Before": original_hash, "freeDiskBefore": free, "estimatedPeakBytes": estimated,
        "qpcFrequency": win.frequency, "inactiveDesktop": True, "inputDesktopSwitched": False,
        "instrumented": True, "profileSeed": str(args.profile_seed) if args.profile_seed else None,
        "profileState": "initialized-copy" if args.profile_seed else "new-with-explicit-settings",
        "nativeCacheBefore": cache_before, "nativeCacheAtLaunch": native_inventory(profile),
        "phases": [], "details": {}, "capture": None, "resourceSamples": [],
        "meaning": "Diagnostic routed input/model and window raster, not hardware input or physical GPU presentation"}
    try:
        environment = dict(os.environ)
        environment.update(RUSTTEXT_PROFILE_DIR=str(profile), RUSTTEXT_STARTUP_AUDIT="1",
            RUSTTEXT_STARTUP_AUDIT_EXPECT="log" if args.scenario == "log256" else "editor",
            RUSTTEXT_STARTUP_AUDIT_ACK=str(output / "raster-ack"))
        environment_block = c.create_unicode_buffer("\0".join(key + "=" + value for key, value in sorted(environment.items(), key=lambda item: item[0].upper())) + "\0\0")
        command = c.create_unicode_buffer(subprocess.list2cmdline([str(exe)] + ([str(source)] if size else [])))
        with (output / "stdout.txt").open("wb", buffering=0) as stdout, (output / "stderr.txt").open("wb", buffering=0) as stderr, open(os.devnull, "rb") as stdin:
            handles = [msvcrt.get_osfhandle(file.fileno()) for file in [stdin, stdout, stderr]]
            for handle in handles: os.set_handle_inheritable(handle, True)
            start = StartupInfo(cb=c.sizeof(StartupInfo), lpDesktop="WinSta0\\" + desktop_name,
                dwFlags=0x100, hStdInput=handles[0], hStdOutput=handles[1], hStdError=handles[2])
            result["launchQpc"] = win.qpc()
            launch_monotonic = time.monotonic()
            if not win.k.CreateProcessW(str(exe), command, None, None, True, 0x400, environment_block, str(exe.parent), c.byref(start), c.byref(info)):
                raise c.WinError(c.get_last_error())
            result["createProcessReturnedQpc"] = win.qpc()
            result["pid"] = info.dwProcessId
            win.k.CloseHandle(info.hThread)
            info.hThread = None
            deadline = time.monotonic() + args.timeout
            capture_started = None
            while time.monotonic() < deadline:
                sample = win.sample(info.hProcess)
                if sample: result["resourceSamples"].append(sample)
                text = (output / "stdout.txt").read_text(encoding="utf-8", errors="replace")
                if "ready-draw-submitted\t" in text or "readiness-failed\t" in text:
                    if "readiness-failed\t" in text:
                        result["status"] = "readiness-failed"
                        break
                    if capture_started is None: capture_started = time.monotonic()
                    for hwnd in win.windows(desktop, info.dwProcessId):
                        captured, bitmap = win.capture(hwnd)
                        result["capture"] = captured
                        if bitmap: (output / "capture.bmp").write_bytes(bitmap)
                        if captured.get("rasterConfirmed"):
                            result["rasterObservedQpc"] = win.qpc()
                            result["status"] = "raster-confirmed"
                            break
                    if result.get("status") == "raster-confirmed":
                        (output / "raster-ack").write_text("captured", encoding="ascii")
                        restore_deadline = time.monotonic() + 3
                        while time.monotonic() < restore_deadline:
                            if "input-probe-restored\t" in (output / "stdout.txt").read_text(encoding="utf-8", errors="replace"):
                                result["probeRestored"] = True
                                break
                            time.sleep(0.01)
                        break
                    if time.monotonic() - capture_started > 5:
                        result["status"] = "model-ready-raster-unconfirmed"
                        break
                if win.k.WaitForSingleObject(info.hProcess, 0) == 0:
                    result["status"] = "exited-before-readiness"
                    break
                time.sleep(0.01)
            else:
                result["status"] = "timeout"
            while time.monotonic() - launch_monotonic < args.observe_seconds and win.k.WaitForSingleObject(info.hProcess, 0) != 0:
                sample = win.sample(info.hProcess)
                if sample: result["resourceSamples"].append(sample)
                time.sleep(0.01)
            result["resourcesAtObservationEnd"] = win.sample(info.hProcess)
            for hwnd in win.windows(desktop, info.dwProcessId):
                win.u.PostMessageW(hwnd, 0x10, 0, 0)  # WM_CLOSE, own process only
            result["normalClose"] = win.k.WaitForSingleObject(info.hProcess, 5000) == 0
    except Exception as error:
        result["status"] = "harness-error"
        result["error"] = type(error).__name__ + ": " + str(error)
    finally:
        if info.hProcess:
            if win.k.WaitForSingleObject(info.hProcess, 0) != 0:
                result["terminatedOwnChild"] = bool(win.k.TerminateProcess(info.hProcess, 7))
                win.k.WaitForSingleObject(info.hProcess, 5000)
            exit_code = w.DWORD()
            exit_code_read = win.k.GetExitCodeProcess(info.hProcess, c.byref(exit_code))
            result["exitCode"] = exit_code.value if exit_code_read else None
            win.k.CloseHandle(info.hProcess)
        result["desktopClosed"] = bool(win.u.CloseDesktop(desktop))
        text = (output / "stdout.txt").read_text(encoding="utf-8", errors="replace") if (output / "stdout.txt").exists() else ""
        for line in text.splitlines():
            fields = line.split("\t")
            if len(fields) == 6 and fields[0] == "startup-audit":
                result["phases"].append({"name": fields[1], "qpc": int(fields[2]), "pid": int(fields[3]), "thread": int(fields[4]), "value": int(fields[5]),
                    "sinceLaunchMs": (int(fields[2]) - result["launchQpc"]) * 1000 / win.frequency})
            elif len(fields) == 3 and fields[0] == "startup-detail":
                result["details"][fields[1]] = fields[2]
        result["fixtureSha256After"] = sha256(source) if size else None
        result["sourceUnchanged"] = result["fixtureSha256After"] == original_hash
        result["nativeCacheAfter"] = native_inventory(profile)
        if args.corrupt_native:
            result["nativeCacheState"] = "corrupt-copy"
        elif cache_before:
            result["nativeCacheState"] = "valid-copy" if reused_native_cache(result) else "unverified-copy"
        else:
            result["nativeCacheState"] = "absent"
        if size:
            source.unlink()
            result["fixtureRemoved"] = True
        (output / "result.json").write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--scenario", choices=["empty", "text1", "text40", "log256"], required=True)
    parser.add_argument("--profile-seed", type=Path)
    parser.add_argument("--native-seed", type=Path)
    parser.add_argument("--corrupt-native", action="store_true")
    parser.add_argument("--phase", choices=["preparation", "exclusive"], default="preparation")
    parser.add_argument("--timeout", type=float, default=45)
    parser.add_argument("--observe-seconds", type=float, default=4)
    args = parser.parse_args()
    value = run(args)
    print(json.dumps({key: value.get(key) for key in ["scenario", "phase", "status", "details", "capture", "error", "normalClose", "desktopClosed", "sourceUnchanged"]}, ensure_ascii=False))
    raise SystemExit(0 if passed_readiness(value) else 1)
