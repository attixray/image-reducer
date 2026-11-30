# Resampling comparison

The release worker uses zimg 3.0.6 for Lanczos3 and bilinear. The Box option uses exact area overlap, since zimg does not expose an area filter. Both routes process linear-light, premultiplied RGBA and convert back through the source ICC profile when supported. zimg receives planar row buffers and can stop between callbacks. The worker still decodes the source to a full-size interleaved buffer.

## Identical decoded samples

The direct harness gives both libraries identical linear float rows, Lanczos3, the same dimensions and one execution thread. Little CMS prepares the 16-bit tagged source using a P3-primary ICC profile and a gamma 2.2 curve. The translucent edge uses a half-opaque red region with a hidden green region at zero alpha. Quality metrics use the same clipping and sRGB transfer after resampling. The process counters include allocations for fixtures. Timing covers the resampler and its caller buffers. The two backends can differ at image boundaries.

One run on Windows 10 22H2 x64, build 19045, with an Intel Core i5-9600K, MSVC 19.51, libvips 8.18.7 and zimg 3.0.6 yielded the following values. [Raw measurements](direct/windows-10-results.json)

| Fixture | Output | zimg seconds | libvips seconds | zimg peak commit | libvips peak commit |
|---|---:|---:|---:|---:|---:|
| sRGB checkerboard | 512 × 384 | 0.023 | 0.100 | 58.3 MiB | 69.9 MiB |
| Translucent diagonal | 512 × 128 | 0.009 | 0.038 | 24.3 MiB | 33.8 MiB |
| ICC-tagged 16-bit color gradient | 1024 × 768 | 0.077 | 0.405 | 214.4 MiB | 242.3 MiB |

Both libraries produced an interior checkerboard average of 187.516 on the 8-bit sRGB scale, recovered intermediate alpha coverage with zero green contamination, and yielded more than 65,000 distinct levels per color channel in the 16-bit fixture. Linear sample RMS differences were 0.0000075, 0.0000376, and 0.0000963. The largest single-sample difference was 0.0202 in the 16-bit fixture. This comparison exercises the filtering path used after the worker already has decoded pixels. [zimg buffering API](https://github.com/sekrit-twc/zimg/blob/release-3.0.6/doc/example/api_example.cpp) · [libvips resize API](https://www.libvips.org/API/current/method.Image.resize.html)

## Compressed source pipeline

`compare.py` exercises FFmpeg/zscale and the libvips thumbnail command from the same compressed inputs and reads each PNG result back to measure decoded fidelity. On the synthetic 100 MP JPEG, FFmpeg/zscale took 2.850 s and 2178.9 MiB peak committed memory. libvips took 2.348 s and 333.4 MiB. The commands use their own decoder, border and PNG-writing policies, so file sizes and performance include those choices.

`direct/worker_large.py` measures the shipped architecture with the same 20,000 × 5,000 JPEG, zimg Lanczos3, Little CMS where needed, optimized JPEG output and full readback verification. The worker produced a verified 1920 × 480 output of 723,766 bytes in 7.428 s, with 1174.18 MiB peak working set and 1173.58 MiB peak committed memory. It writes the candidate as its only temporary image for this run. For the current architecture, the identical-pixel results support zimg, and the CLI comparison quantifies the memory advantage of libvips when it controls both decoding and resizing. [Worker measurement](direct/windows-10-worker-100mp.json) · [libvips thumbnail pipeline](https://www.libvips.org/API/current/using-vipsthumbnail.html)

The static zimg import adds no runtime DLLs to the release. The release worker was 8.95 MiB and imported Windows system libraries. The libvips development package used in the comparison includes 38 DLLs totaling 22.25 MiB. Its exact standalone runtime footprint can vary with enabled features and link options.

## Reproduce on Windows

Build the release native worker first to populate `vcpkg_installed/x64-windows-imagereducer` in its build directory. In the following examples, set the PowerShell variables to the appropriate build paths and run from the repository root.

```powershell
cmake -S tests/Resampling/direct -B build/resize-direct -A x64 "-DNATIVE_PREFIX=$NativePrefix" "-DVIPS_ROOT=$VipsRoot"
cmake --build build/resize-direct --config Release
python tests/Resampling/direct/run.py build/resize-direct/Release/resample-direct.exe "$VipsRoot/bin" build/resize-direct/results
python tests/Resampling/compare.py build/resize-source --vips "$VipsRoot/bin/vips.exe" --large
python tests/Resampling/direct/worker_large.py "$Worker" build/resize-source/input-20000.jpg build/resize-worker-results
```

The Python benchmark requires NumPy and Pillow. The compressed-source comparison also needs FFmpeg with zscale. The libvips development archive supplies the headers and import libraries for the direct harness. [libvips Windows builds](https://github.com/libvips/build-win64-mxe/releases)
