"""Measure the shipped worker from a compressed source through readback verification."""
import argparse
import ctypes
import json
import subprocess
import sys
import time
from ctypes import wintypes
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from compare import MemoryCounters


def main():
    p = argparse.ArgumentParser()
    p.add_argument("worker", type=Path)
    p.add_argument("source", type=Path)
    p.add_argument("stage", type=Path)
    args = p.parse_args()
    args.stage.mkdir(parents=True)
    request = dict(v=1, id="large", op="process", source=str(args.source.resolve()), stage=str(args.stage.resolve()),
        profile=dict(resolution="resize", widthLimit=1920, outputFormat="original", jpegQuality=91,
            optimizeHuffman=True, filter="lanczos3", fullVerification=True, subsampling="444"))
    start = time.perf_counter()
    with subprocess.Popen([args.worker.resolve()], stdin=subprocess.PIPE, stdout=subprocess.PIPE, encoding="utf-8") as process:
        stdout, _ = process.communicate(json.dumps(request) + "\n")
        assert process.returncode == 0
        result = json.loads(stdout)
        assert result["ok"], result
        candidate = next(c for c in result["candidates"] if c["kind"] == "resized")
        assert candidate["verified"] and (args.stage / candidate["path"]).stat().st_size == candidate["bytes"], result
        memory = MemoryCounters()
        memory.cb = ctypes.sizeof(memory)
        handle = wintypes.HANDLE(int(process._handle))
        assert ctypes.windll.psapi.GetProcessMemoryInfo(handle, ctypes.byref(memory), memory.cb)
        evidence = dict(seconds=round(time.perf_counter() - start, 3),
            sourceBytes=args.source.stat().st_size, input=[result["sourceInfo"]["width"], result["sourceInfo"]["height"]],
            output=[candidate["width"], candidate["height"]], verifiedFileBytes=candidate["bytes"],
            peakWorkingMiB=round(memory.PeakWorkingSetSize/2**20, 2), peakCommitMiB=round(memory.PeakPagefileUsage/2**20, 2))
    (args.stage / "release-results.json").write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(evidence, indent=2))


if __name__ == "__main__":
    main()
