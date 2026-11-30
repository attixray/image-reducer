# Native image worker

The worker reads and writes UTF-8 JSON lines. The desktop client handles winner selection and all final placement or disposition. The worker validates the source, creates verified candidate files and uses exclusive creation inside an assigned staging directory. Candidates carry metadata loss, privacy, and secondary-content verification evidence.

The Windows x64 release build uses the pinned vcpkg manifest and static libraries. The release depends on libjpeg-turbo, libjxl, libwebp, Little CMS, libpng and zimg. Exiv2 is available in an optional metadata audit build. Default builds use the native container inventory and metadata writer. See [resampler evidence](../tests/Resampling/README.md) for the zimg/libvips comparison.

Review reads at most 1 MiB from the beginning of a file and 64 KiB from the tail of a large JPEG. The process result includes the definitive source inspection after a full decode. Individual sources above the 768 MiB compressed or 160 million pixel limits are reported and retained. Integer SDR JXL can keep up to 16-bit precision. JPEG can be re-encoded from opaque 8-bit pixels. HDR, floating-point JXL and unverified secondary content use an eligible unchanged or reversible route. GPS privacy can omit the entire descriptive block when an independent removal cannot be verified.

## Run native regression tests

```powershell
python native/tests/worker_regression.py "$Worker" "$Scratch"
```

The default suite needs Pillow. It exercises a Unicode path, a path above 260 characters on Windows, metadata and ICC preservation, thumbnail replacement and omission, JPEG bitstream reconstruction, exact JPEG trailer preservation, linear-light filtering, WebP transparency and animation, privacy filtering, corruption, bounded inspection, cancellation, and exclusive staging paths. Optional independent fixtures need FFmpeg with libjxl and a CMYK ICC profile supplied separately.

```powershell
python native/tests/worker_regression.py "$Worker" "$Scratch" --ffmpeg ffmpeg --cmyk-icc "$CmykIcc"
```
