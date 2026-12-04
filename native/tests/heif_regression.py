"""Generate and verify static HEIF/AVIF, alpha, metadata and protected sequences."""
from __future__ import annotations

import argparse
from pathlib import Path

from PIL import Image, ImageCms
from pillow_heif import register_heif_opener

from worker_regression import Worker, candidate


def run(binary: Path, root: Path) -> None:
    register_heif_opener()
    fixtures = root / "fixtures"
    fixtures.mkdir(parents=True)
    pixels = Image.new("RGBA", (72, 48))
    pixels.putdata([(x * 3, y * 5, 120, (x * 7 + y * 13) % 256)
                    for y in range(pixels.height) for x in range(pixels.width)])
    exif = Image.Exif()
    exif[271] = "Image Reducer test"
    exif[274] = 1
    icc = ImageCms.ImageCmsProfile(ImageCms.createProfile("sRGB")).tobytes()
    xmp = (b'<x:xmpmeta xmlns:x="adobe:ns:meta/" xmlns:tiff="http://ns.adobe.com/tiff/1.0/" '
           b'tiff:Make="Image Reducer test" tiff:Orientation="1"/>')
    profile = dict(outputFormat="jxl", forceFormat=True, jxlEffort=3)

    with Worker(binary, root) as worker:
        for codec, suffix, kind in [("AVIF", "avif", "avif"), ("HEIF", "heic", "heif")]:
            alpha = fixtures / f"alpha.{suffix}"
            opaque = fixtures / f"opaque.{suffix}"
            for source, file in [(pixels, alpha), (pixels.convert("RGB"), opaque)]:
                source.save(file, codec, quality=95, exif=exif, xmp=xmp, icc_profile=icc)

            inspection = worker.request("inspect", source=alpha, profile=profile)
            assert inspection["ok"] and inspection["format"] == kind and inspection["alpha"], inspection
            assert (inspection["width"], inspection["height"]) == pixels.size
            result, stage = worker.encode(alpha, preview=True, **profile)
            lossless = candidate(result, "pixelLossless")
            assert lossless and not lossless["metadataLoss"], result
            with Image.open(stage / result["sourcePreview"]) as before:
                with Image.open(stage / lossless["preview"]) as after:
                    assert before.mode == after.mode == "RGBA" and before.tobytes() == after.tobytes()
                    with Image.open(alpha) as independent:
                        assert before.getchannel("A").tobytes() == independent.getchannel("A").tobytes()

            resized, stage = worker.encode(alpha, preview=True, **profile, resolution="resize",
                                           widthLimit=36, heightLimit=36, requireLimits=True)
            small = candidate(resized, "resized")
            assert small and (small["width"], small["height"]) == (36, 24), resized
            with Image.open(stage / small["preview"]) as preview:
                assert preview.mode == "RGBA" and preview.getchannel("A").getextrema()[0] < 255

            blocked, _ = worker.encode(alpha, outputFormat="jpeg", forceFormat=True)
            assert blocked["candidates"] == [], blocked
            converted, _ = worker.encode(opaque, outputFormat="jpeg", forceFormat=True)
            jpeg = candidate(converted, "fullLossy")
            assert jpeg and not jpeg["metadataLoss"], converted
            with Image.open(jpeg["file"]) as saved:
                assert saved.getexif()[271] == exif[271]
                assert saved.info["icc_profile"] == icc
                assert saved.info["xmp"] == xmp

            source_format, _ = worker.encode(opaque, outputFormat="original", resolution="resize", widthLimit=36)
            assert source_format["candidates"] == [], source_format

        other = pixels.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
        animation = fixtures / "animation.avif"
        pixels.save(animation, save_all=True, append_images=[other], duration=100, loop=0)
        animated, _ = worker.encode(animation, **profile)
        assert animated["sourceInfo"]["animated"] and animated["candidates"] == [], animated

        collection = fixtures / "multiple.heic"
        pixels.save(collection, "HEIF", save_all=True, append_images=[other], quality=90)
        multi, _ = worker.encode(collection, **profile)
        assert multi["sourceInfo"]["secondary"] and multi["candidates"] == [], multi

        rotated = fixtures / "rotated.avif"
        exif[274] = 6
        pixels.convert("RGB").save(rotated, exif=exif, icc_profile=icc)
        oriented, _ = worker.encode(rotated, **profile)
        dimensions = oriented["sourceInfo"]
        assert (dimensions["width"], dimensions["height"]) == (48, 72), dimensions
        assert candidate(oriented, "pixelLossless"), oriented
    print("HEIF and AVIF pixel, alpha, EXIF/XMP/ICC, rotation and sequence checks passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("worker", type=Path)
    parser.add_argument("scratch", type=Path, help="A fresh directory for generated files and output")
    args = parser.parse_args()
    run(args.worker.resolve(), args.scratch.resolve())
