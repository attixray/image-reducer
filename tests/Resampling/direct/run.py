import argparse
import json
import os
import platform
import subprocess
from pathlib import Path

import numpy as np


def srgb(linear):
    linear = np.clip(linear, 0, 1)
    return np.where(linear <= .0031308, 12.92 * linear, 1.055 * np.power(linear, 1/2.4) - .055)


def quality(tag, pixels):
    if tag == "checker":
        inner = pixels[4:-4, 4:-4, :3]
        values = srgb(inner) * 255
        return {"meanEncoded": round(float(values.mean()), 4), "maxErrorFrom188": round(float(np.abs(values - 188).max()), 4)}
    if tag == "translucent":
        coverage = np.clip(pixels[:, :, 3], 0, 1)
        alpha = pixels[:, :, 3:4]
        straight = np.divide(pixels[:, :, :3], alpha, out=np.zeros_like(pixels[:, :, :3]), where=alpha > 1e-7)
        premultiplied = np.clip(straight, 0, 1) * coverage[:, :, None]
        on_black = srgb(premultiplied)
        on_white = srgb(premultiplied + (1-coverage[:, :, None]))
        return {"maxGreenFringeBlack": round(float(on_black[:, :, 1].max()), 6),
            "maxRedWhiteError": round(float(np.abs(on_white[:, :, 0]-1).max()), 6),
            "hasIntermediateCoverage": bool(((coverage > .05) & (coverage < .45)).any())}
    return {"distinctColorSamples": [int(np.unique(np.rint(srgb(pixels[:, :, c]) * 65535)).size) for c in range(3)]}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("binary", type=Path)
    parser.add_argument("vips_bin", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    env = os.environ | {"PATH": f"{args.vips_bin.resolve()}{os.pathsep}{os.environ['PATH']}"}
    evidence = {"platform": platform.platform(), "samples": []}
    for tag in ("checker", "translucent", "tagged16"):
        saved = {}
        trial = {"fixture": tag}
        for backend in ("zimg", "vips"):
            raw = args.output / f"{tag}-{backend}.float"
            result = subprocess.run([args.binary.resolve(), backend, tag, raw.resolve()], env=env, check=True, capture_output=True, text=True)
            stats = json.loads(result.stdout)
            saved[backend] = np.fromfile(raw, dtype="<f4").reshape(stats["height"], stats["width"], 4)
            stats.update(quality(tag, saved[backend]))
            raw.unlink()
            trial[backend] = stats
        delta = saved["zimg"] - saved["vips"]
        trial["linearDifferenceRms"] = round(float(np.sqrt((delta**2).mean())), 7)
        trial["linearDifferenceMax"] = round(float(np.abs(delta).max()), 7)
        evidence["samples"].append(trial)
    (args.output / "direct-results.json").write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(evidence, indent=2))


if __name__ == "__main__":
    main()
