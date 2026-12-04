"""Read-only desktop inventory plus one disposable inactive-desktop capability probe.

No app/window is launched and the input desktop is never switched. A successful
CreateDesktop only proves permission to create a desktop, not GPU presentation.
"""
import argparse
import ctypes
from ctypes import wintypes
import json
import os
from pathlib import Path
import platform
import struct
import uuid


def run():
    if os.name != "nt":
        return {"supported": False, "reason": "Windows is required"}
    user = ctypes.WinDLL("user32", use_last_error=True)
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    user.GetProcessWindowStation.restype = wintypes.HANDLE
    user.GetThreadDesktop.argtypes = [wintypes.DWORD]
    user.GetThreadDesktop.restype = wintypes.HANDLE
    user.GetUserObjectInformationW.argtypes = [wintypes.HANDLE, ctypes.c_int,
        ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD)]
    user.GetUserObjectInformationW.restype = wintypes.BOOL
    user.CreateDesktopW.argtypes = [wintypes.LPCWSTR, wintypes.LPCWSTR,
        ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p]
    user.CreateDesktopW.restype = wintypes.HANDLE
    user.CloseDesktop.argtypes = [wintypes.HANDLE]
    user.CloseDesktop.restype = wintypes.BOOL
    user.OpenInputDesktop.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    user.OpenInputDesktop.restype = wintypes.HANDLE
    kernel.GetCurrentThreadId.restype = wintypes.DWORD
    user.EnumDisplaySettingsW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, ctypes.c_void_p]
    user.EnumDisplaySettingsW.restype = wintypes.BOOL
    mode = ctypes.create_string_buffer(220)  # DEVMODEW, Windows x64
    struct.pack_into("H", mode, 68, len(mode))  # dmSize
    mode_ok = bool(user.EnumDisplaySettingsW(None, 0xffffffff, mode))
    display = None
    if mode_ok:
        bpp, width, height, flags, hz = struct.unpack_from("IIIII", mode, 168)
        display = {"width": width, "height": height, "bitsPerPixel": bpp,
                   "frequencyHz": hz, "flags": flags, "physicalPresentationProved": False}

    def name(handle):
        if not handle:
            return None
        required = wintypes.DWORD()
        user.GetUserObjectInformationW(handle, 2, None, 0, ctypes.byref(required))
        if not required.value:
            return None
        buffer = ctypes.create_unicode_buffer(required.value // ctypes.sizeof(ctypes.c_wchar) + 1)
        if not user.GetUserObjectInformationW(handle, 2, buffer, ctypes.sizeof(buffer), ctypes.byref(required)):
            return None
        return buffer.value

    station = user.GetProcessWindowStation()
    desktop = user.GetThreadDesktop(kernel.GetCurrentThreadId())
    input_desktop = user.OpenInputDesktop(0, False, 1)  # DESKTOP_READOBJECTS
    input_error = ctypes.get_last_error() if not input_desktop else 0
    input_name = name(input_desktop)
    if input_desktop:
        user.CloseDesktop(input_desktop)

    access = 0x0001 | 0x0002 | 0x0040 | 0x0080
    disposable_name = "RustTextStartupAudit_" + uuid.uuid4().hex
    ctypes.set_last_error(0)
    created = user.CreateDesktopW(disposable_name, None, None, 0, access, None)
    error = ctypes.get_last_error() if not created else 0
    closed = bool(user.CloseDesktop(created)) if created else None
    return {
        "supported": True,
        "platform": platform.platform(),
        "python": platform.python_version(),
        "currentDisplayMode": display,
        "windowStation": name(station),
        "threadDesktop": name(desktop),
        "inputDesktopName": input_name,
        "openInputDesktopError": input_error,
        "createDesktopAccessMask": hex(access),
        "createDesktopSucceeded": bool(created),
        "createDesktopError": error,
        "createDesktopErrorMessage": ctypes.FormatError(error).strip() if error else None,
        "createdDesktopClosed": closed,
        "appLaunched": False,
        "inputDesktopSwitched": False,
        "gpuPresentationTested": False,
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if args.output.exists():
        raise SystemExit("Use a new output file")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    result = run()
    args.output.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(result, ensure_ascii=False))
