"""Preserve selected task-owned evidence; no application or benchmark is run."""
import argparse
import json
from pathlib import Path
import shutil
import struct
import zlib


def png_from_bmp(source, destination):
    bitmap = source.read_bytes()
    offset = struct.unpack_from("I", bitmap, 10)[0]
    width, height = struct.unpack_from("ii", bitmap, 18)
    if height >= 0 or struct.unpack_from("H", bitmap, 28)[0] != 32:
        raise ValueError("Expected a top-down 32bpp task capture")
    height = -height
    pixels = bitmap[offset:offset + width * height * 4]
    rgb = bytearray(width * height * 3)
    rgb[0::3], rgb[1::3], rgb[2::3] = pixels[2::4], pixels[1::4], pixels[0::4]
    scanlines = b"".join(b"\0" + rgb[row * width * 3:(row + 1) * width * 3] for row in range(height))
    def chunk(name, data):
        return struct.pack(">I", len(data)) + name + data + struct.pack(">I", zlib.crc32(name + data))
    destination.write_bytes(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
        + chunk(b"IDAT", zlib.compress(scanlines)) + chunk(b"IEND", b""))


def main(args):
    output = args.output
    records = [json.loads(line) for line in (output / "raw.jsonl").read_text(encoding="utf-8").splitlines()]
    validation = {"observations": len(records)}
    for key in ["probeRestored", "sourceUnchanged", "normalClose", "desktopClosed"]:
        validation[key] = sum(record.get(key) is True for record in records)
    validation["rasterConfirmed"] = sum(record["status"] == "raster-confirmed" for record in records)
    validation["exitZero"] = sum(record["exitCode"] == 0 for record in records)
    validation["exactMarker256"] = sum(record["capture"]["markerPixels"] == 256 and record["capture"]["markerRowFound"] for record in records)
    (output / "validation.json").write_text(json.dumps(validation, indent=2) + "\n", encoding="utf-8")
    shutil.copyfile(args.task / "preflight-display.json", output / "preflight.json")
    shutil.copyfile(args.task / "smoke-final-text40/stdout.txt", output / "backend-trace.txt")
    for name in ["smoke-final-corrupt", "smoke-final-ready"]:
        record = json.loads((args.task / name / "result.json").read_text(encoding="utf-8"))
        record.pop("resourceSamples", None)
        record["exe"] = "diagnostic/rusttext.exe"
        record["profileSeed"] = "task-owned initialized empty profile copy" if record["profileSeed"] else None
        (output / (name + ".json")).write_text(json.dumps(record, indent=2) + "\n", encoding="utf-8")
    for scenario in ["empty", "text1", "text40", "log256"]:
        png_from_bmp(args.task / "exclusive-repeat1" / (scenario + "-p1-valid") / "capture.bmp", output / (scenario + "-example.png"))
    print(json.dumps(validation))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--task", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    main(parser.parse_args())
