"""Exercise metadata readback with the native worker, Exiv2 and an independent ExifTool."""
import argparse
import json
import subprocess
import tempfile
import uuid
from pathlib import Path

from PIL import Image


def command(args):
    return subprocess.run([str(x) for x in args], check=True, encoding="utf-8", stdout=subprocess.PIPE).stdout


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--worker", required=True, type=Path)
    parser.add_argument("--exiv-probe", required=True, type=Path)
    parser.add_argument("--exiftool", required=True, type=Path)
    parser.add_argument("--perl", type=Path)
    args = parser.parse_args()
    et = [args.perl, args.exiftool] if args.perl else [args.exiftool]
    with tempfile.TemporaryDirectory(prefix="ImageReducer-metadata-") as temp:
        root = Path(temp)
        photo = root / "fixture.jpg"
        Image.new("RGB", (72, 48), color="#5888a0").save(photo, quality=92)
        command([*et, "-overwrite_original", "-EXIF:Orientation#=6", "-EXIF:Artist=Fixture Author",
                 "-EXIF:GPSLatitude=47", "-EXIF:GPSLatitudeRef=N", "-EXIF:GPSLongitude=19",
                 "-EXIF:GPSLongitudeRef=E", "-XMP-dc:Title=Fixture title", photo])
        original = photo.read_bytes()
        assert "Exif.Image.Artist\tFixture Author" in command([args.exiv_probe, photo])
        worker = subprocess.Popen([str(args.worker)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  text=True, encoding="utf-8")
        def rpc(op, **payload):
            message = dict(v=1, id=uuid.uuid4().hex, op=op, **payload)
            worker.stdin.write(json.dumps(message) + "\n")
            worker.stdin.flush()
            reply = json.loads(worker.stdout.readline())
            assert reply["ok"] and reply["id"] == message["id"], reply
            return reply
        try:
            for policy in ("none", "all"):
                stage = root / policy
                stage.mkdir()
                profile = dict(outputFormat="jpeg", resolution="resize", widthLimit=24, heightLimit=24,
                               requireLimits=True, forceFormat=True, privacy=policy, preserveMetadata=policy == "none",
                               coverage="strict", preserveThumbnail=True, jxlEffort=3)
                reply = rpc("process", source=str(photo), stage=str(stage), profile=profile)
                resized = next(c for c in reply["candidates"] if c["kind"] == "resized")
                output = stage / resized["path"]
                assert output.is_file() and resized["verified"]
                assert (resized["width"], resized["height"]) == (16, 24)
                exif = json.loads(command([*et, "-j", "-n", "-G1", output]))[0]
                tags = command([args.exiv_probe, output])
                if policy == "none":
                    assert exif["IFD0:Orientation"] == 1 and exif["IFD0:Artist"] == "Fixture Author", exif
                    assert exif["GPS:GPSLatitude"] == 47 and exif["XMP-dc:Title"] == "Fixture title", exif
                    assert "Exif.Image.Orientation\t1" in tags and "Exif.Image.Artist\tFixture Author" in tags
                else:
                    assert resized["privacyClear"]
                    assert not any(key.startswith(("IFD0:", "ExifIFD:", "GPS:", "XMP-")) for key in exif), exif
                    assert "Fixture Author" not in tags and "GPS" not in tags and b"Fixture title" not in output.read_bytes()
            assert photo.read_bytes() == original
        finally:
            worker.stdin.close()
            worker.wait(timeout=10)
    print("Exiv2 and ExifTool confirmed normal orientation, resized geometry, recognized metadata preservation and privacy stripping.")


if __name__ == "__main__":
    main()
