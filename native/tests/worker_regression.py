from __future__ import annotations

import argparse
import io
import json
import os
import random
import struct
import subprocess
import tempfile
import zlib
from pathlib import Path
from threading import Timer

from PIL import Image, ImageCms, ImageDraw, PngImagePlugin, TiffImagePlugin


class Worker:
    def __init__(self, binary: Path, root: Path):
        self.process = subprocess.Popen([binary], stdin=subprocess.PIPE, stdout=subprocess.PIPE, encoding="utf-8", text=True)
        self.root = root
        self.sequence = 0

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.process.stdin.close()
        assert self.process.wait(timeout=10) == 0

    def request(self, op, source=None, stage=None, **fields):
        self.sequence += 1
        request = dict(v=1, id=str(self.sequence), op=op, **fields)
        if source is not None:
            request["source"] = str(source)
        if stage is not None:
            request["stage"] = str(stage)
        self.process.stdin.write(json.dumps(request, ensure_ascii=False) + "\n")
        self.process.stdin.flush()
        response = json.loads(self.process.stdout.readline())
        assert response["v"] == 1 and response["id"] == request["id"], response
        return response

    def encode(self, source, *, preview=False, codec_threads=1, savings_context=None, **profile):
        stage = self.root / f"stage-{self.sequence}"
        stage.mkdir()
        response = self.request("process", source=source, stage=stage, profile=profile, renderPreview=preview,
                                codecThreads=codec_threads, savingsEstimateContext=savings_context)
        assert response["ok"], response
        for candidate in response["candidates"]:
            candidate["file"] = stage / candidate["path"]
            assert candidate["verified"] and candidate["file"].stat().st_size == candidate["bytes"], candidate
        return response, stage


def candidate(result, kind):
    return next((it for it in result["candidates"] if it["kind"] == kind), None)


def check_fast_savings(worker, jpeg, jxl):
    profile = dict(outputFormat="jxl", resolution="resize", widthLimit=48, heightLimit=48,
                   jxlQuality=85, jxlEffort=6, originalSavings=0, fullSavings=100)
    estimated = "Fast savings estimate skipped"
    disabled, _ = worker.encode(jpeg, **profile)
    expected = candidate(disabled, "resized")["file"].read_bytes()
    skipped, stage = worker.encode(jpeg, fastSavingsEstimate=True, **profile)
    assert [it["kind"] for it in skipped["candidates"]] == ["reversible"], skipped
    assert len(list(stage.iterdir())) == 1 and any(estimated in warning for warning in skipped["warnings"]), skipped
    for options in ({"jxlEffort": 5}, {"requireLimits": True}):
        complete, _ = worker.encode(jpeg, **(profile | options | {"fastSavingsEstimate": True}))
        assert candidate(complete, "resized") and all(estimated not in warning for warning in complete["warnings"]), complete

    trial, _ = worker.encode(jpeg, **(profile | {"jxlEffort": 4}))
    target = candidate(trial, "resized")["bytes"] * .90
    assert target < jpeg.stat().st_size
    margin_profile = profile | {"fastSavingsEstimate": True, "fullSavings": None,
                                "originalSavings": 100 * (1 - target / jpeg.stat().st_size)}
    narrow, _ = worker.encode(jpeg, savingsEstimateMargin=0, **margin_profile)
    default_margin, _ = worker.encode(jpeg, **margin_profile)
    assert not candidate(narrow, "resized") and any(estimated in warning for warning in narrow["warnings"]), narrow
    assert candidate(default_margin, "resized")["file"].read_bytes() == expected, default_margin

    only_resize = profile | {"fastSavingsEstimate": True, "originalSavings": 100}
    unavailable, _ = worker.encode(jxl, **only_resize)
    allowed, _ = worker.encode(jxl, savings_context={"originalAvailable": True}, **only_resize)
    assert candidate(unavailable, "resized") and all(estimated not in warning for warning in unavailable["warnings"]), unavailable
    assert not candidate(allowed, "resized") and any(estimated in warning for warning in allowed["warnings"]), allowed


def thumbnail_exif(thumbnail):
    entries = [(256,4,64),(257,4,36),(259,3,6),(274,3,6)]
    root_directory = struct.pack("<H",1) + struct.pack("<HHII",274,3,1,6) + struct.pack("<I",26)
    thumbnail_offset = 26 + 2 + (len(entries)+2)*12 + 4
    entries += [(513,4,thumbnail_offset),(514,4,len(thumbnail))]
    thumbnail_directory = struct.pack("<H",len(entries)) + b"".join(struct.pack("<HHII",tag,code,1,val) for tag,code,val in entries) + b"\0"*4
    return b"Exif\0\0II" + struct.pack("<HI",42,8) + root_directory + thumbnail_directory + thumbnail


def embedded_thumbnail(exif):
    if exif.startswith(b"Exif\0\0"):
        exif = exif[6:]
    main = struct.unpack_from("<I",exif,4)[0]
    count = struct.unpack_from("<H",exif,main)[0]
    next_ifd = struct.unpack_from("<I",exif,main+2+count*12)[0]
    if not next_ifd:
        return None
    count = struct.unpack_from("<H",exif,next_ifd)[0]
    values = {tag: value for tag, _type, _length, value in
              (struct.unpack_from("<HHII",exif,next_ifd+2+i*12) for i in range(count))}
    location, length = values[513], values[514]
    return values, exif[location:location+length]


def check_png(worker, root):
    size = (256, 192)
    randomizer = random.Random(570)
    rgb = Image.new("RGB", size)
    rgb.putdata([tuple(max(0, min(255, base + randomizer.randint(-9, 9)))
                      for base in (x, y + 32, (x + y) // 2))
                 for y in range(size[1]) for x in range(size[0])])
    disguised = root / "photo-named-jpeg.jpg"
    rgb.save(disguised, format="PNG")
    settings = dict(outputFormat="jxl", allowLossyPngJxl=True, jxlEffort=3)
    info = worker.request("inspect", source=disguised)
    assert info["format"] == "png" and info["headerLimited"] and not info["pngLosslessOnly"], info
    result, stage = worker.encode(disguised, preview=True, **settings)
    lossless, lossy = candidate(result, "pixelLossless"), candidate(result, "fullLossy")
    assert lossless and lossy and lossy["bytes"] * 100 < lossless["bytes"] * 30, result
    with Image.open(stage / lossless["preview"]) as preview:
        assert preview.tobytes() == rgb.tobytes()
    opt_out, _ = worker.encode(disguised, outputFormat="jxl", jxlEffort=3, allowLossyFullJxl=True)
    assert {c["kind"] for c in opt_out["candidates"]} == {"pixelLossless"}, opt_out

    palette = rgb.quantize(16)
    alpha = rgb.convert("RGBA")
    alpha.putpixel((0, 0), (12, 34, 56, 0))
    gray16 = Image.frombytes("I;16", (64, 32), struct.pack("<2048H", *(19 * i for i in range(2048))))
    for label, image, extra in (("palette", palette, {"bits": 4}), ("alpha", alpha, {}),
                                ("color-key", rgb, {"transparency": rgb.getpixel((0, 0))}), ("gray16", gray16, {})):
        source = root / f"protected-{label}.png"
        image.save(source, **extra)
        protected, _ = worker.encode(source, resolution="resize", widthLimit=20, **settings)
        assert protected["sourceInfo"]["pngLosslessOnly"] and [c["kind"] for c in protected["candidates"]] == ["pixelLossless"], protected
        if label == "gray16":
            verified = worker.request("inspect", source=protected["candidates"][0]["file"])
            assert verified["bits"] == 16, verified

    animated = root / "animation.png"
    rgb.save(animated, save_all=True, append_images=[Image.new("RGB", size, "white")], duration=100, loop=0)
    assert worker.request("inspect", source=animated)["animated"]
    unchanged, _ = worker.encode(animated, **settings)
    assert unchanged["sourceInfo"]["animated"] and not unchanged["candidates"], unchanged

    tagged = root / "tagged.png"
    exif = Image.Exif()
    exif[274] = 6
    xmp = PngImagePlugin.PngInfo()
    xmp.add_itxt("XML:com.adobe.xmp", '<x:xmpmeta xmlns:x="adobe:ns:meta/"/>', zip=True)
    rgb.save(tagged, exif=exif, pnginfo=xmp, icc_profile=ImageCms.ImageCmsProfile(ImageCms.createProfile("sRGB")).tobytes())
    oriented = worker.request("inspect", source=tagged)
    assert (oriented["orientation"], oriented["width"], oriented["height"]) == (6, 192, 256), oriented
    encoded, _ = worker.encode(tagged, **settings)
    tagged_output = candidate(encoded,"pixelLossless")
    assert tagged_output and not tagged_output["metadataLoss"], encoded


def check_legacy_grayscale(worker, legacy_binary, root):
    legacy_root = root / "legacy"
    legacy_root.mkdir()
    pixels = random.Random(463183).randbytes(192 * 128 * 3)
    image = Image.frombytes("RGB", (192, 128), pixels).convert("L")
    with Worker(legacy_binary, legacy_root) as legacy:
        for progressive in (False, True):
            jpeg = root / f"legacy-gray-{progressive}.jpg"
            image.save(jpeg, quality=91, progressive=progressive)
            for encoder, decoder in ((legacy, worker), (worker, legacy)):
                archive, _ = encoder.encode(jpeg, outputFormat="jxl", resolution="keep", jxlEffort=7)
                reversible = candidate(archive, "reversible")
                assert reversible, archive
                restore, _ = decoder.encode(reversible["file"], outputFormat="jpeg", forceFormat=True, resolution="keep")
                restored = candidate(restore, "restored")
                assert restored and restored["file"].read_bytes() == jpeg.read_bytes(), restore


def run(binary, root, ffmpeg=None, cmyk_icc=None, legacy_worker=None):
    image = Image.new("RGB", (640, 360))
    draw = ImageDraw.Draw(image)
    for i in range(640):
        draw.line((i, 0, i, 360), fill=(i % 256, i // 3, (i * 3) % 256))
    profile = ImageCms.ImageCmsProfile(ImageCms.createProfile("sRGB")).tobytes()
    jpeg = root / "tükör–árvíz.jpg"
    exif = Image.Exif()
    exif[274] = 6
    exif[256] = 640
    exif[257] = 360
    exif[34853] = {1: "N", 2: (TiffImagePlugin.IFDRational(47), TiffImagePlugin.IFDRational(30), TiffImagePlugin.IFDRational(0))}
    xmp = b'<x:xmpmeta xmlns:x="adobe:ns:meta/" xmlns:tiff="http://ns.adobe.com/tiff/1.0/" tiff:Orientation="6" tiff:ImageWidth="640" tiff:ImageLength="360"/>'
    image.save(jpeg, quality=96, optimize=True, exif=exif, xmp=xmp, icc_profile=profile)
    first = jpeg.read_bytes()
    with Worker(binary, root) as worker:
        hello = worker.request("hello")
        assert hello["ok"] and abs(hello["jxlDistanceAt90"] - 1.0) < 1e-5, hello
        check_png(worker, root)
        info = worker.request("inspect", source=jpeg, profile={"privacy": "all"})
        assert (info["width"], info["height"], info["orientation"]) == (360, 640, 6), info
        assert not info["privacyClear"] and info["metadataPresent"], info

        large_prefix = root / "jpeg-with-long-metadata.jpg"
        padding = bytes(24 * 1024)
        large_prefix.write_bytes(first[:2] + b"\xff\xef" + struct.pack(">H", len(padding)+2) + padding + first[2:])
        expanded = worker.request("inspect", source=large_prefix)
        assert (expanded["width"], expanded["height"], expanded["orientation"]) == (360, 640, 6), expanded

        out, stage = worker.encode(jpeg, preview=True, codec_threads=3, outputFormat="jxl", jxlEffort=3)
        reversible = candidate(out, "reversible")
        assert reversible, out
        assert reversible.get("preview") and reversible["preview"] != out["sourcePreview"], out
        for name in (out["sourcePreview"],reversible["preview"]):
            with Image.open(stage / name) as preview:
                assert preview.size == (360, 640) and ("srgb" in preview.info or "icc_profile" in preview.info), preview.info
        original_only = worker.request("validateOriginal", source=jpeg, profile={"outputFormat": "jxl"})
        assert original_only["ok"] and original_only["sourceInfo"] == out["sourceInfo"] and original_only["candidates"] == [], original_only
        preview_dir = root / "unchanged-preview"
        preview_dir.mkdir()
        original_preview = worker.request("validateOriginal", source=jpeg, stage=preview_dir, renderPreview=True,
                                          profile={"outputFormat": "jxl"})
        assert original_preview["ok"] and original_preview["candidates"] == [], original_preview
        assert list(preview_dir.iterdir()) == [preview_dir / original_preview["sourcePreview"]]
        assert (preview_dir / original_preview["sourcePreview"]).read_bytes() == (stage / out["sourcePreview"]).read_bytes()
        truncated = root / "incomplete-scan.jpg"
        truncated.write_bytes(first[:-16])
        assert worker.request("inspect", source=truncated)["ok"]
        assert not worker.request("validateOriginal", source=truncated)["ok"]
        gray_jpeg = root / "gray.jpg"
        image.convert("L").save(gray_jpeg, quality=91)
        gray_result, gray_stage = worker.encode(gray_jpeg, preview=True, outputFormat="original")
        with Image.open(gray_jpeg) as gray_source, Image.open(gray_stage / gray_result["sourcePreview"]) as gray_preview:
            assert gray_preview.convert("RGB").tobytes() == gray_source.convert("RGB").tobytes()
        restore, _ = worker.encode(reversible["file"], codec_threads=3, outputFormat="jpeg", forceFormat=True)
        restored = candidate(restore, "restored")
        assert restored and restored["file"].read_bytes() == first, restore
        check_fast_savings(worker, jpeg, reversible["file"])
        if legacy_worker is not None:
            check_legacy_grayscale(worker, legacy_worker, root)

        unprofiled = root / "mandatory-unprofiled.jpg"
        image.save(unprofiled, quality=96)
        for source, target in ((unprofiled, "jxl"), (reversible["file"], "jpeg")):
            mandatory, stage = worker.encode(source, codec_threads=3, outputFormat=target, forceFormat=True,
                resolution="resize", widthLimit=200, heightLimit=200, requireLimits=True, jxlEffort=3)
            assert mandatory["sourceInfo"]["mandatoryResizeOnly"], mandatory
            assert [c["kind"] for c in mandatory["candidates"]] == ["resized"], mandatory
            assert [file.stem for file in stage.iterdir()] == ["resized"], list(stage.iterdir())

        shrunk, _ = worker.encode(jpeg, outputFormat="jpeg", resolution="resize", widthLimit=200, heightLimit=200,
            jpegQuality=95, progressive=True, subsampling="420")
        resized = candidate(shrunk, "resized")
        assert resized and not resized["metadataLoss"], shrunk
        with Image.open(resized["file"]) as output:
            assert output.size == (113, 200), output.size
            assert output.getexif().get(274) == 1 and output.getexif().get(256) == 113 and output.getexif().get(257) == 200
            assert output.getexif().get_ifd(34853)[1] == "N" and output.info["icc_profile"] == profile
            assert b'tiff:Orientation="1"' in output.info["xmp"] and b'tiff:ImageWidth="113"' in output.info["xmp"], output.info["xmp"]
            assert output.info["progressive"] == 1 and output.layer[0][1:3] == (2, 2), output.info

        thumb_jpeg = root / "embedded-thumbnail.jpg"
        thumb_buffer = io.BytesIO()
        image.resize((64,36)).save(thumb_buffer, format="JPEG",quality=80)
        image.save(thumb_jpeg,exif=thumbnail_exif(thumb_buffer.getvalue()),quality=93)
        for retain in (True,False):
            result, _ = worker.encode(thumb_jpeg,outputFormat="jpeg",resolution="resize",widthLimit=120,heightLimit=120,
                                       preserveThumbnail=retain)
            updated = candidate(result,"resized")
            assert updated and not updated["metadataLoss"], result
            with Image.open(updated["file"]) as output:
                actual = embedded_thumbnail(output.info["exif"])
                assert (actual is not None) == retain, actual
                if retain:
                    tags, payload = actual
                    with Image.open(io.BytesIO(payload)) as thumb:
                        assert tags[274] == 1 and thumb.size == (tags[256],tags[257]) == output.size

        shared, _ = worker.encode(jpeg, outputFormat="jpeg", forceFormat=True, privacy="all", preserveMetadata=False)
        filtered = candidate(shared, "fullLossy")
        assert filtered and filtered["privacyClear"], shared
        with Image.open(filtered["file"]) as output:
            assert output.size == (360, 640) and not output.getexif() and "xmp" not in output.info, output.info

        gps_jpeg = root / "gps-comment.jpg"
        gps_only = Image.Exif()
        gps_only[34853] = {1: "N", 2: (TiffImagePlugin.IFDRational(47), TiffImagePlugin.IFDRational(30), TiffImagePlugin.IFDRational(0))}
        image.save(gps_jpeg,exif=gps_only,quality=94,progressive=True)
        comment = b"Private GPS test cell 47.500 N"
        original = gps_jpeg.read_bytes()
        gps_jpeg.write_bytes(original[:2] + struct.pack(">BBH",255,254,len(comment)+2) + comment + original[2:])
        assert comment in gps_jpeg.read_bytes()
        for privacy in ("gps","all"):
            scrubbed, _ = worker.encode(gps_jpeg, outputFormat="original", privacy=privacy, preserveMetadata=False)
            assert not scrubbed["sourceInfo"]["privacyClear"], scrubbed
            output = candidate(scrubbed,"pixelLossless")
            assert output and output["privacyClear"] and comment not in output["file"].read_bytes(), scrubbed
            with Image.open(gps_jpeg) as original, Image.open(output["file"]) as filtered:
                assert not filtered.getexif() and "comment" not in filtered.info
                assert original.size == filtered.size and original.tobytes() == filtered.tobytes()

        sharing_profile = dict(outputFormat="jpeg", forceFormat=True, privacy="all", preserveMetadata=False,
                               resolution="resize", widthLimit=320)
        mandatory, stage = worker.encode(gps_jpeg, preview=True, requireLimits=True, **sharing_profile)
        assert [c["kind"] for c in mandatory["candidates"]] == ["resized"], mandatory
        resized = candidate(mandatory, "resized")
        assert resized["privacyClear"] and resized.get("preview"), mandatory
        assert sorted(file.name for file in stage.iterdir()) == ["resized-preview.png", "resized.jpg", "source-preview.png"]
        optional, _ = worker.encode(gps_jpeg, **sharing_profile)
        assert not optional["sourceInfo"]["mandatoryResizeOnly"], optional
        assert {c["kind"] for c in optional["candidates"]} == {"resized", "fullLossy", "pixelLossless"}, optional
        assert candidate(optional, "resized")["file"].read_bytes() == resized["file"].read_bytes()
        fits, _ = worker.encode(gps_jpeg, requireLimits=True, **(sharing_profile | {"widthLimit": 640}))
        assert {c["kind"] for c in fits["candidates"]} == {"fullLossy", "pixelLossless"}, fits

        transparent = root / "transparency.webp"
        rgba = Image.new("RGBA", (40, 40), (12, 170, 90, 255))
        rgba.putpixel((0, 0), (150, 32, 220, 1))
        rgba.save(transparent, lossless=True)
        opaque = root / "opaque.webp"
        rgba.putpixel((0, 0), (150, 32, 220, 255))
        rgba.save(opaque, lossless=True)
        for source in (opaque, transparent):
            sample, directory = worker.encode(source, preview=True, outputFormat="original")
            with Image.open(source) as before, Image.open(directory / sample["sourcePreview"]) as preview:
                assert preview.size == before.size and "srgb" in preview.info
                assert preview.convert("RGBA").tobytes() == before.convert("RGBA").tobytes()
                row_bytes = 1 + preview.width * len(preview.getbands())
            png = (directory / sample["sourcePreview"]).read_bytes()
            offset = 8
            image_data = bytearray()
            while offset < len(png):
                length, kind = struct.unpack_from(">I4s", png, offset)
                if kind == b"IDAT":
                    image_data.extend(png[offset + 8:offset + 8 + length])
                offset += 12 + length
            assert (image_data[2] >> 1) & 3 == 0  # Stored DEFLATE block after the zlib header.
            assert not any(zlib.decompress(image_data)[::row_bytes])  # PNG filter 0 on every row.
        refused, _ = worker.encode(transparent, outputFormat="jpeg", forceFormat=True)
        assert not refused["candidates"] and "transparency" in " ".join(refused["warnings"]), refused
        accepted, _ = worker.encode(opaque, outputFormat="jpeg", forceFormat=True)
        assert candidate(accepted, "fullLossy"), accepted
        lossless, _ = worker.encode(transparent, outputFormat="jxl", jxlEffort=3)
        assert candidate(lossless, "pixelLossless"), lossless
        # Container padding and raw trailing data are untrusted even when the still pixels decode.
        raw_jxl = candidate(lossless,"pixelLossless")["file"].read_bytes()
        assert raw_jxl.startswith(b"\xff\x0a"), raw_jxl[:12]
        payload = b"GPS privacy regression sample latitude 47.500 north"
        def jxl_box(kind, body):
            return struct.pack(">I4s",len(body)+8,kind) + body
        signature = jxl_box(b"JXL ",b"\r\n\x87\n")
        filetype = jxl_box(b"ftyp",b"jxl \0\0\0\0jxl ")
        for name, carrier in (("free",signature+filetype+jxl_box(b"free",payload)+jxl_box(b"jxlc",raw_jxl)),
                              ("trailing",raw_jxl+payload)):
            path = root / f"private-{name}.jxl"
            path.write_bytes(carrier)
            for privacy in ("gps","all"):
                review = worker.request("inspect",source=path,profile={"privacy":privacy})
                assert not review.get("privacyClear",False) and (name != "free" or review["ok"]), review
                stage = root / f"privacy-{name}-{privacy}"
                stage.mkdir()
                result = worker.request("process",source=path,stage=stage,
                    profile={"outputFormat":"jxl","privacy":privacy,"preserveMetadata":False,"jxlEffort":3})
                if result["ok"]:
                    assert not result["sourceInfo"]["privacyClear"], result
                    for output in result["candidates"]:
                        assert output["verified"] and output["privacyClear"], output
                        assert payload not in (stage / output["path"]).read_bytes(), output
                else:
                    assert "candidates" not in result, result

        same_webp, _ = worker.encode(transparent, outputFormat="original", resolution="resize", widthLimit=12, webpQuality=85)
        assert candidate(same_webp, "resized")["format"] == "webp", same_webp
        alternative, _ = worker.encode(opaque, outputFormat="jxl", jxlEffort=3, allowLossyFullJxl=True)
        assert candidate(alternative, "fullLossy") and candidate(alternative, "pixelLossless"), alternative
        shared_jxl, _ = worker.encode(jpeg, outputFormat="jxl", jxlEffort=3, privacy="all", preserveMetadata=False)
        assert candidate(shared_jxl, "pixelLossless")["privacyClear"], shared_jxl

        animated = root / "animation.webp"
        rgba.save(animated, save_all=True, append_images=[rgba.rotate(90)], duration=120, loop=0, lossless=True)
        assert worker.request("inspect", source=animated)["animated"]
        passed, _ = worker.encode(animated, outputFormat="jxl")
        assert not passed["candidates"], passed

        linear = root / "linear.webp"
        lin = Image.new("RGB", (2, 1), "black")
        lin.putpixel((1, 0), (255, 255, 255))
        lin.save(linear, lossless=True)
        resampled, stage = worker.encode(linear, preview=True, outputFormat="jxl", resolution="resize", widthLimit=1,
            jxlEffort=3, jxlQuality=100, filter="box")
        pixel = candidate(resampled, "resized")
        assert pixel, resampled
        with Image.open(stage / pixel["preview"]) as output:
            assert all(186 <= c <= 190 for c in output.getpixel((0, 0))[:3]), output.getpixel((0, 0))

        vendor = root / "vendor.jpg"
        vendor.write_bytes(first[:2] + b"\xff\xe9\x00\x0bIR Vendor" + first[2:])
        strict, _ = worker.encode(vendor, outputFormat="jpeg", resolution="resize", widthLimit=100)
        standard, _ = worker.encode(vendor, outputFormat="jpeg", resolution="resize", widthLimit=100, coverage="standard")
        assert candidate(strict, "resized")["metadataLoss"] and not candidate(standard, "resized")["metadataLoss"]

        # The trailer mimics the framing of a short JPEG-associated MP4. Its entire payload must round trip.
        motion = root / "motion-photo.jpg"
        tail = struct.pack(">I4s4sI4s", 20, b"ftyp", b"isom", 0, b"isom") + b"MotionPhoto trailer data" * 512
        motion.write_bytes(first + tail)
        motion_review = worker.request("inspect", source=motion)
        assert motion_review["headerLimited"] and not motion_review["motion"], motion_review
        direct, _ = worker.encode(motion, outputFormat="jxl", jxlEffort=3)
        assert direct["sourceInfo"]["motion"] and not direct["candidates"], direct
        archived, _ = worker.encode(motion, outputFormat="jxl", jxlEffort=3, archiveMotion=True)
        archive = candidate(archived, "reversible")
        assert archive and archive["secondarySafe"], archived
        restored_motion, _ = worker.encode(archive["file"], outputFormat="jpeg", forceFormat=True)
        assert restored_motion["sourceInfo"]["motion"] and restored_motion["sourceInfo"]["secondary"], restored_motion
        assert candidate(restored_motion, "restored")["file"].read_bytes() == motion.read_bytes()
        mandatory_motion, _ = worker.encode(archive["file"], outputFormat="jpeg", forceFormat=True,
            resolution="resize", widthLimit=100, requireLimits=True)
        assert mandatory_motion["sourceInfo"]["motion"] and not mandatory_motion["candidates"], mandatory_motion

        raw = random.Random(9123).randbytes(1440 * 960 * 3)
        noise = Image.frombytes("RGB", (1440,960),raw)
        large_jpeg = root / "bounded.jpg"
        noise.save(large_jpeg,quality=100,subsampling=0)
        large_webp = root / "bounded.webp"
        noise.save(large_webp,lossless=True,method=0)
        rotated_webp = root / "webp-with-late-exif.webp"
        rotated_exif = Image.Exif()
        rotated_exif[274] = 6
        noise.save(rotated_webp,lossless=True,method=0,exif=rotated_exif)
        assert rotated_webp.read_bytes().find(b"EXIF", 30) > 1024 * 1024
        oriented = worker.request("inspect", source=rotated_webp)
        assert (oriented["width"], oriented["height"], oriented["orientation"]) == (960, 1440, 6), oriented
        for path in (large_jpeg,large_webp):
            assert path.stat().st_size > 1024 * 1024
            header = worker.request("inspect", source=path, profile={"privacy":"all"})
            assert header["ok"] and header["headerLimited"] and not header["privacyClear"], header
            complete, _ = worker.encode(path, outputFormat="original", privacy="all")
            assert not complete["sourceInfo"]["privacyClear"] and not complete["sourceInfo"]["headerLimited"], complete

        # A short output buffer must grow rather than retry the same JPEG reconstruction indefinitely.
        original_large_jpeg = large_jpeg.read_bytes()
        assert len(original_large_jpeg) > 2 * 1024 * 1024
        timeout = Timer(30, worker.process.kill)
        timeout.start()
        try:
            archive, _ = worker.encode(large_jpeg, outputFormat="jxl", jxlEffort=1, codec_threads=3)
            archived = candidate(archive, "reversible")
            assert archived, archive
            restored, _ = worker.encode(archived["file"], outputFormat="jpeg", forceFormat=True, codec_threads=3)
            assert candidate(restored, "restored")["file"].read_bytes() == original_large_jpeg, restored
        finally:
            timeout.cancel()

        sample, stage = worker.encode(large_jpeg, preview=True, outputFormat="original")
        with Image.open(stage / sample["sourcePreview"]) as preview:
            assert preview.size == (1440,960) and "srgb" in preview.info, preview.info

        large_jxl_request, _ = worker.encode(large_webp, outputFormat="jxl", jxlEffort=1)
        large_jxl = candidate(large_jxl_request,"pixelLossless")
        assert large_jxl and large_jxl["bytes"] > 1024 * 1024, large_jxl_request
        assert worker.request("inspect", source=large_jxl["file"])["headerLimited"]

        cancel_stage = root / "cancel-stage"
        cancel_stage.mkdir()
        cancel_id = "cancel-large"
        processing = dict(v=1,id=cancel_id,op="process",source=str(large_jxl["file"]),stage=str(cancel_stage))
        cancel = dict(v=1,id=cancel_id,op="cancel")
        worker.process.stdin.write(json.dumps(processing) + "\n" + json.dumps(cancel) + "\n")
        worker.process.stdin.flush()
        canceled = json.loads(worker.process.stdout.readline())
        assert canceled["id"] == cancel_id and not canceled["ok"] and canceled["error"] == "Canceled", canceled
        assert not list(cancel_stage.iterdir())

        profiled_webp = root / "profiled.webp"
        rgba.save(profiled_webp,lossless=True,exif=exif)
        private_webp, _ = worker.encode(profiled_webp, outputFormat="original", privacy="all", preserveMetadata=False)
        clean_webp = candidate(private_webp,"pixelLossless")
        assert clean_webp and clean_webp["privacyClear"], private_webp
        with Image.open(clean_webp["file"]) as output:
            assert not output.getexif() and output.size == (40,40)

        blocked = root / "occupied-stage"
        blocked.mkdir()
        existing = blocked / "resized.jpg"
        existing.write_bytes(b"Existing independent staging path")
        collision = worker.request("process", source=jpeg, stage=blocked,
            profile={"outputFormat":"jpeg","resolution":"resize","widthLimit":100})
        assert collision["ok"] and not collision["candidates"] and existing.read_bytes() == b"Existing independent staging path", collision

        regular = root / "jpeg-padding-baseline.jpg"
        image.save(regular, quality=95)
        regular_bytes = regular.read_bytes()
        dqt = regular_bytes.index(b"\xff\xdb")
        padded = root / "one-extra-byte-before-dqt.jpg"
        padded_bytes = regular_bytes[:dqt] + b"\x00" + regular_bytes[dqt:]
        padded.write_bytes(padded_bytes)
        padding_info = worker.request("inspect", source=padded)
        assert padding_info["ok"] and padding_info["jpegReversibleOnly"], padding_info
        archived, _ = worker.encode(padded, outputFormat="jxl", resolution="resize", widthLimit=100, jxlEffort=3)
        assert [c["kind"] for c in archived["candidates"]] == ["reversible"], archived
        restored, _ = worker.encode(archived["candidates"][0]["file"], outputFormat="jpeg", forceFormat=True)
        assert candidate(restored, "restored")["file"].read_bytes() == padded_bytes, restored
        thumbnail_stage = root / "review-thumbnail"
        thumbnail_stage.mkdir()
        thumbnail = worker.request("thumbnail", source=archived["candidates"][0]["file"], stage=thumbnail_stage)
        assert thumbnail["ok"] and thumbnail["candidates"] == [], thumbnail
        with Image.open(thumbnail_stage / thumbnail["sourcePreview"]) as preview:
            assert preview.width == 320 and preview.height <= 240, preview.size
        mandatory, _ = worker.encode(padded, outputFormat="jxl", resolution="resize", widthLimit=100, requireLimits=True, jxlEffort=3)
        assert not mandatory["candidates"], mandatory
        padded.write_bytes(padded_bytes[:len(padded_bytes)//2] + b"\xff\xd9")
        bad_padding = root / "truncated-with-padding-stage"
        bad_padding.mkdir()
        assert not worker.request("process", source=padded, stage=bad_padding)["ok"]

        late_header = root / "header-outside-review-budget.jpg"
        app = b"\xff\xef\xff\xff" + bytes(65533)
        late_header.write_bytes(regular_bytes[:2] + app * 17 + regular_bytes[2:])
        bounded_header = worker.request("inspect", source=late_header)
        assert not bounded_header["ok"] and "Review read limit" in str(bounded_header), bounded_header

        broken = root / "truncated.jpg"
        broken.write_bytes(first[:len(first)//2] + b"\xff\xd9")
        failed_stage = root / "bad-stage"
        failed_stage.mkdir()
        bad = worker.request("process", source=broken, stage=failed_stage)
        assert not bad["ok"], bad
        if os.name == "nt":
            long_dir = root.joinpath(*(["Путь-codex-" + "d" * 40] * 5))
            native_dir = Path("\\\\?\\" + str(long_dir))
            native_dir.mkdir(parents=True)
            (native_dir / jpeg.name).write_bytes(first)
            long_stage = native_dir / "worker-stage"
            long_stage.mkdir()
            response = worker.request("process", source=long_dir / jpeg.name,stage=long_dir / "worker-stage",
                profile={"outputFormat":"jxl","jxlEffort":3})
            assert candidate(response,"reversible"), response

        cmyk = Image.new("CMYK", (80,60), (24,185,100,42))
        missing_icc = root / "cmyk-untagged.jpg"
        cmyk.save(missing_icc)
        unsupported, _ = worker.encode(missing_icc,outputFormat="jpeg",resolution="resize",widthLimit=40)
        assert not unsupported["candidates"] and "CMYK" in " ".join(unsupported["warnings"]), unsupported
        if cmyk_icc:
            tagged = root / "cmyk-tagged.jpg"
            cmyk.save(tagged,icc_profile=cmyk_icc.read_bytes())
            converted, _ = worker.encode(tagged,outputFormat="jpeg",resolution="resize",widthLimit=40,jpegQuality=100)
            rgb = candidate(converted,"resized")
            assert rgb and not rgb["metadataLoss"], converted
            with Image.open(tagged) as original, Image.open(rgb["file"]) as output:
                expected = ImageCms.profileToProfile(original, str(cmyk_icc), ImageCms.createProfile("sRGB"),
                    renderingIntent=ImageCms.Intent.RELATIVE_COLORIMETRIC, outputMode="RGB").getpixel((0,0))
                assert output.mode == "RGB" and "icc_profile" in output.info and output.size == (40,30)
                assert max(abs(a-b) for a,b in zip(expected, output.getpixel((20,15)))) <= 4

        if ffmpeg:
            wide_gamut = root / "display-p3.jxl"
            patch = root / "color-patch.png"
            Image.new("RGB", (96, 64), (180, 110, 90)).save(patch)
            subprocess.run([ffmpeg,"-hide_banner","-loglevel","error","-i",str(patch),"-frames:v","1",
                "-vf","format=rgb24,setparams=colorspace=gbr:color_primaries=smpte432:color_trc=iec61966-2-1",
                "-c:v","libjxl","-effort","3","-distance","0","-threads","1","-y",str(wide_gamut)],check=True)
            wide_sample, wide_stage = worker.encode(wide_gamut, preview=True, outputFormat="original")
            with Image.open(wide_stage / wide_sample["sourcePreview"]) as preview:
                pixel = preview.getpixel((48, 32))
                assert all(abs(actual - expected) <= 1 for actual, expected in zip(pixel, (191, 106, 85))), pixel

            for name, transfer in (("sdr16","iec61966-2-1"),("pq16","smpte2084")):
                src = root / f"{name}.jxl"
                primaries = "bt2020" if transfer == "smpte2084" else "bt709"
                subprocess.run([ffmpeg,"-hide_banner","-loglevel","error","-f","lavfi","-i","gradients=s=96x64:r=1:c0=black:c1=white",
                    "-frames:v","1","-vf",f"format=rgb48le,setparams=colorspace=gbr:color_primaries={primaries}:color_trc={transfer}",
                    "-c:v","libjxl","-effort","3","-distance","0","-threads","1","-y",str(src)],check=True)
                result, _ = worker.encode(src,outputFormat="original",resolution="resize",widthLimit=32,jxlQuality=100,jxlEffort=3)
                assert result["sourceInfo"]["bits"] == 16, result
                if name == "sdr16":
                    resized16 = candidate(result,"resized")
                    report = worker.request("inspect",source=resized16["file"])
                    assert report["bits"] == 16 and (report["width"], report["height"]) == (32,21), report
                else:
                    assert not result["candidates"] and "HDR" in " ".join(result["warnings"]), result
                    jpeg_forced, _ = worker.encode(src, outputFormat="jpeg",forceFormat=True)
                    assert not jpeg_forced["candidates"], jpeg_forced

        assert jpeg.read_bytes() == first

    print("Native codec regression tests passed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("worker", type=Path)
    parser.add_argument("scratch", type=Path, nargs="?")
    parser.add_argument("--ffmpeg", help="Run the independent 16-bit SDR and HDR JXL cases with this FFmpeg executable")
    parser.add_argument("--cmyk-icc", type=Path, help="Also test the tagged CMYK route with this optional ICC profile")
    parser.add_argument("--legacy-worker", type=Path, help="Check reversible grayscale JPEGs against the 1.0.22 worker")
    args = parser.parse_args()
    parent = args.scratch.resolve() if args.scratch else None
    with tempfile.TemporaryDirectory(prefix="imagereducer-codecs-", dir=parent) as directory:
        run(args.worker.resolve(), Path(directory), args.ffmpeg, args.cmyk_icc,
            args.legacy_worker.resolve() if args.legacy_worker else None)
