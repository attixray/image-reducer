# Build verification and operating limits

The release target is Windows 10 22H2 x64 and Windows 11 x64. The desktop and installer checks have been exercised on Windows 10 22H2 x64. Clean Windows 11 installations, non-NTFS recovery fallback and the full Windows Shell recycling and restore path need separate qualification. A Move can process UNC sources. The Windows Shell and share permissions determine whether verified originals can be removed.

## Test coverage

| Check | Coverage |
|---|---|
| Managed decisions | Exact savings boundaries, independently enabled savings goals, the strict pixel count threshold, required limits overriding that threshold, older profiles, required formats, metadata loss policy, Motion Photo archives, and separate full-resolution JPEG XL and PNG lossy permissions. |
| Windows desktop UI | Light and dark themes, accent controls, source selection under filtering, double-click Compare, lossless and rejection labels, pixel threshold control states, resize warnings, compact rule controls and messages, explanations for empty selections and plans, review approval and cancellation, workflow title bars and minimize and restore behavior, collapsible file activity, the live verification checkbox, and the bundled license viewer. |
| Managed worker integration | Real codec candidates, read-only Review and Compare, consistent pixel threshold decisions through publication, exact PNG density readback in JPEG XL EXIF, protection when EXIF and PNG densities conflict, early approval for checked files, selection totals through streamed inspection and conversion, skipped and unavailable files, file status and statistics, worker CPU limits, cancellation and staging cleanup. |
| Worker fault injection | Isolated retry, repeated failure, continuation on healthy files, cancellation of an unresponsive worker and per-file application of live verification to worker requests and publication. |
| File safety | Unchanged copies, source identity changes, collisions and run-wide choices, companion groups, same-path replacement, direct destination staging, NTFS named-stream exclusion and startup recovery. |
| Native codec regression | Supported still formats, animation, byte-for-byte reconstruction, transparency and precision, ICC, orientation, metadata, privacy, corruption and bounded inspection. The HEIF/AVIF suite adds container-specific alpha, metadata and sequence fixtures. |
| Independent metadata checks | Exiv2 and ExifTool read a known fixture and its outputs to check preserved fields, normalized orientation and privacy removal. |
| Installer guard | Active app and worker detection. Interactive setup offers Retry and Cancel and silent setup declines to proceed while either process is running. |
| Scale and resize | The opt-in large scan generates 50,000 scratch files. The resampling harness measures resize fidelity, time and memory. |

See the [build verification commands](../README.md#verify-the-build), [native regression commands](../native/README.md#run-native-regression-tests), [filesystem checks](../tests/FileSafety/README.md) and [resampling benchmark](../tests/Resampling/README.md).

## Operating limits

- Codec processing is limited to 160 million pixels and 768 MiB of compressed input per image. The worker caps header inspection separately. Unsupported HDR, floating-point, animation or secondary-payload transformations can make an input eligible only for unchanged transfer or reversible archival output.
- Windows extended-length filesystem paths and Shell deletion have separate path constraints. A long path can support regular file I/O while the Shell rejects deletion. The app requires per-item Shell evidence to confirm removal or recycling. A failure keeps or recovers the original.
- Permanent same-name replacement uses journaled renames. The original name can be briefly absent during the swap. Recovery preserves a verified copy or detached original if an unrelated file has claimed that name.
- With privacy filtering, the app verifies the finished output. GPS removal may omit the entire descriptive block when the worker cannot safely isolate its location data.
- The free-space summary estimates from confirmed file sizes and dispositions. Recycled bytes occupy storage until the Bin is emptied, and actual disk allocation depends on the filesystem.
