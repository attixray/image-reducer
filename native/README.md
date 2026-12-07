# Native image worker

The worker reads and writes UTF-8 JSON lines. The desktop client handles winner selection and all final placement or disposition. The worker validates the source and writes verified batch candidates to coordinator-reserved `.tmp` files in the exact destination folder. Preview requests use a separate private staging directory. Candidates carry metadata loss, privacy, and secondary-content verification evidence.

The Windows x64 release build uses the pinned vcpkg manifest. The release depends on libjpeg-turbo, libjxl, libwebp, Little CMS, libpng, libheif with libde265 and dav1d, and zimg. Exiv2 is available in an optional metadata audit build. Default builds use the native container inventory and metadata writer. See [resampler evidence](../tests/Resampling/README.md) for the zimg/libvips comparison.

Review starts with a 4 KiB prefix and expands it up to 1 MiB when it needs more header data. It can seek to late WebP EXIF. HEIF/AVIF uses a seekable container reader with a 2 MiB Review read budget. Processing inspects the full container and decodes eligible stills. Protected HEIF/AVIF containers can be passed through without decoding. Individual sources above the 768 MiB compressed or 160 million pixel limits are reported and retained. Integer SDR JXL can keep up to 16-bit precision. JPEG can be re-encoded from eligible opaque 8-bit pixels. Static PNG inputs use libpng and verified JPEG XL output. With metadata preservation enabled, PNG physical pixel density is written as exact EXIF pixels per centimetre and checked in the staged JPEG XL. The worker skips an optional resize when the rounded target falls short of the active pixel count reduction threshold. Mandatory resolution limits take precedence. Static HEIC/HEIF and AVIF use libheif, with libde265 for HEVC and dav1d for AV1. HDR, floating-point JXL and unverified secondary content use an eligible unchanged or reversible route. GPS privacy can omit the entire descriptive block when an independent removal cannot be verified.

## Run native regression tests

```powershell
python native/tests/worker_regression.py "$Worker" "$Scratch"
```

The HEIF/AVIF regression suite uses Pillow with AVIF support and pillow-heif with a HEVC encoder to generate its fixtures.

```powershell
python native/tests/heif_regression.py "$Worker" "$FreshScratch"
```

The default suite needs Pillow. It exercises a Unicode path, a path above 260 characters on Windows, metadata and ICC preservation, thumbnail replacement and omission, JPEG bitstream reconstruction, exact JPEG trailer preservation, linear-light filtering, WebP transparency and animation, privacy filtering, corruption, bounded inspection, cancellation, and exclusive staging paths. Optional independent fixtures need FFmpeg with libjxl and a CMYK ICC profile supplied separately. Pass `--legacy-worker "$LegacyWorker"` with the worker from Image Reducer 1.0.22 to check that both builds restore each other's reversible grayscale JPEG archives byte for byte.

```powershell
python native/tests/worker_regression.py "$Worker" "$Scratch" --ffmpeg ffmpeg --cmyk-icc "$CmykIcc"
```
