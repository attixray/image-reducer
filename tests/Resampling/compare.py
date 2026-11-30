"""Development benchmark. Requires Pillow, NumPy, FFmpeg with zscale, and the libvips CLI."""
import argparse
import ctypes
import json
import platform
import subprocess
import time
from pathlib import Path
from ctypes import wintypes

import numpy as np
from PIL import Image


class MemoryCounters(ctypes.Structure):
    _fields_ = [("cb", wintypes.DWORD), ("PageFaultCount", wintypes.DWORD)] + [
        (name, ctypes.c_size_t) for name in ("PeakWorkingSetSize", "WorkingSetSize", "QuotaPeakPagedPoolUsage",
        "QuotaPagedPoolUsage", "QuotaPeakNonPagedPoolUsage", "QuotaNonPagedPoolUsage", "PagefileUsage", "PeakPagefileUsage")]


def measure(command):
    start = time.perf_counter()
    with subprocess.Popen(command, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE) as process:
        _, err = process.communicate()
        if process.returncode:
            raise RuntimeError(err.decode(errors="replace"))
        memory = MemoryCounters()
        memory.cb = ctypes.sizeof(memory)
        # The process handle remains valid after exit until Popen is closed.
        ok = ctypes.windll.psapi.GetProcessMemoryInfo(wintypes.HANDLE(int(process._handle)), ctypes.byref(memory), memory.cb)
        return dict(seconds=round(time.perf_counter() - start, 3), peak_working_MiB=round(memory.PeakWorkingSetSize / 2**20, 1) if ok else None,
                    peak_commit_MiB=round(memory.PeakPagefileUsage / 2**20, 1) if ok else None)


def make_source(path, w, h):
    # Row-sized fixture generation keeps the 100 MP input reproducible.
    x = np.arange(w, dtype=np.uint32)
    with path.open("wb") as file:
        file.write(f"P6\n{w} {h}\n255\n".encode("ascii"))
        for y in range(h):
            row = np.column_stack(((x * 13 + y * 3) % 256, (x // 3 + y) % 256, ((x ^ y) & 1) * 255))
            file.write(row.astype(np.uint8).tobytes())


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("temp", type=Path)
    parser.add_argument("--vips", required=True)
    parser.add_argument("--ffmpeg", default="ffmpeg")
    parser.add_argument("--large", action="store_true")
    args = parser.parse_args()
    root = args.temp.resolve()
    root.mkdir(exist_ok=True, parents=True)
    cases = [(2048, 1536, 512)]
    if args.large:
        cases.append((20000, 5000, 1920))
    result = {"platform": platform.platform(), "trials": []}
    for w, h, out_w in cases:
        ppm = root / f"input-{w}.ppm"
        jpeg = ppm.with_suffix(".jpg")
        png = ppm.with_suffix(".png")
        make_source(ppm, w, h)
        with Image.open(ppm) as im:
            im.save(jpeg, quality=91, subsampling=0)
            im.save(png, compress_level=1)
        for src in (png, jpeg):
            for backend in ("zimg", "libvips"):
                out = root / f"{src.stem}-{src.suffix[1:]}-{backend}.png"
                if backend == "libvips":
                    command = [args.vips, "thumbnail", str(src), str(out), str(out_w), "--linear", "--vips-concurrency=1"]
                else:
                    common = "matrixin=gbr:matrix=gbr:primariesin=709:primaries=709:rangein=full:range=full"
                    linear = f"zscale={common}:transferin=iec61966-2-1:transfer=linear"
                    encode = f"zscale={common}:transferin=linear:transfer=iec61966-2-1"
                    vf = f"format=gbrp,{linear},format=gbrpf32le,zscale=w={out_w}:h={h*out_w//w}:filter=lanczos,{encode},format=gbrp,format=rgb24"
                    command = [args.ffmpeg, "-loglevel", "error", "-y", "-threads", "1", "-filter_threads", "1", "-i",
                               str(src), "-vf", vf, "-threads", "1", str(out)]
                stats = measure(command)
                with Image.open(out) as image:
                    pixels = np.asarray(image.convert("RGB"))
                stats.update(backend=backend, source=src.suffix, width=w, height=h, output=list(pixels.shape[:2][::-1]),
                             checker_blue_mean=round(float(pixels[:, :, 2].mean()), 2), bytes=out.stat().st_size)
                result["trials"].append(stats)
                print(stats, flush=True)
    (root / "results.json").write_text(json.dumps(result, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
