# Image Reducer Architecture

Image Reducer ships as a Windows x64 desktop application. The C# desktop app and batch coordinator own approval and all changes to user files. Separate C++ worker processes perform image inspection, encoding, resizing and codec verification. The worker has a portable core and a Windows entry point for the packaged build. The [application specification](Specification.md) describes the user-facing rules and defaults.

## Components and source layout

| Component | Responsibilities |
|---|---|
| [`src/ImageReducer.App`](../src/ImageReducer.App) | .NET 10 and Avalonia workspace, Review changes, Compare output quality, progress and results, English UI resources, themes, preferences, profiles and installed updates. |
| [`src/ImageReducer.Batch`](../src/ImageReducer.Batch) | UI-independent planning, file selection and classification, candidate ranking, worker supervision, resource scheduling, destination conflicts, publication, source disposition and recovery. Windows filesystem, Shell and process integration live in this project. |
| [`native/worker`](../native/worker) | Container inspection, decode and encode, metadata inventory and writing, resize and color management, output verification and preview rendering. The worker reads source files and writes only to staging paths assigned by the coordinator. |
| [`native/setup`](../native/setup) and [`scripts`](../scripts) | CMake and pinned vcpkg build, self-contained Windows publish, Velopack packaging and an installer guard for running applications and workers. |
| [`tests`](../tests) and [`native/tests`](../native/tests) | Managed batch, decision and file-safety tests, native codec and installer tests, independent metadata checks and resampling benchmarks. |

The desktop app saves settings and custom profiles in versioned JSON at `%LOCALAPPDATA%\ImageReducer\settings.json` using a temporary file and replacement. It stores recovery journals under `%LOCALAPPDATA%\ImageReducer\Recovery`. Profile rules are independent of run paths and mode.

## Discovery, review and scheduling

1. Adding sources lists filesystem paths and sizes. The Sources filters and checkboxes determine the selection. The destination tree is excluded from discovery, and the inventory guards against overlapping roots, repeated directory identities and linked paths.
2. With files checked, **Review and convert…** opens Review changes and starts background inspection. The coordinator captures the checked selection and settings, reads basic file stamps, classifies signatures and asks the worker for image facts. Both review and source lists use virtualized controls. Sources requests dimensions and bounded thumbnails for the focused image and visible still-image rows through a background worker. Inspection does not write into the source or destination. Known videos that the rules skip need only a filename and size. Possible Live Photo pairs use bounded content-identifier checks. Known image types, suspected images and unreadable files are protected from miscellaneous-file recycling.
3. Native Review inspection starts with a 4 KiB prefix and expands it only as needed, up to 1 MiB for ordinary headers. WebP can seek to late EXIF. The HEIF/AVIF reader has a 2 MiB Review read budget. JPEG trailer inspection is part of processing. The normal scan uses identity, size and timestamps instead of content digests. A potential removal target without an adequate filesystem stamp receives a full digest as a safety fallback. Last access is excluded from identity checks.
4. The planner associates XMP, AAE and possible MOV companions and reserves possible destination names for each result. It tracks unchecked neighbors whose names or companion associations must be protected. It applies the destination directory’s case rules and disambiguates competing converted names using the source extension.
5. Approval is single use and covers the full checked selection. Early approval finishes the current inspection group and gives ready work to the converter. The remaining files are checked in batches of up to 64 and each batch’s unblocked work is processed before the next inspection batch. Related names and companions stay together, even if a group exceeds 64. One publisher, worker pool, journal and set of conflict decisions serve the entire run. The captured selection provides the progress total during both inspection and conversion. An overwrite can wait for source registration to complete so the existing destination cannot be another input.

## Worker protocol and resource limits

The app and worker use protocol v1, one UTF-8 JSON object per line on redirected stdin and stdout. Each request carries `v`, `id` and `op`. Replies echo the version and ID and carry either progress or a terminal `ok` result or error. Stderr is drained separately for diagnostics. Pixel buffers stay in the worker. On Windows the worker uses the GUI subsystem with redirected standard handles, so it runs without a Console Window Host.

| Operation | Purpose |
|---|---|
| `hello` | Reports the build, minor version, required codec capabilities, resampler, metadata capabilities and the JPEG XL distance at quality 90. |
| `inspect` | Returns bounded header information for planning, including the detected format, oriented dimensions, animation, alpha, depth and metadata indicators. |
| `processToFiles` | Inspects the full input, verifies encoded candidates and reports their relative staging names, formats, dimensions, byte counts and preservation evidence. Accepts explicit `stageFiles` in the final destination folder and context for the fast savings estimate. |
| `process` | Runs the candidate pipeline in a private staging directory. With `renderPreview`, writes color-managed sRGB PNG previews. With `reportProgress`, `sourcePreviewReady` exposes the original as soon as its PNG is complete. |
| `validateOriginal` | Performs definitive inspection and applicable decode checks for an unchanged transfer without staging encoded candidates. A private source preview can also be requested. |
| `thumbnail` | Renders a bounded source thumbnail for a Review row. |
| `cancel` | Signals the active request’s cancellation flag. The coordinator closes stdin and waits up to two seconds before terminating an unresponsive worker and waiting for exit. |

Each worker handles one active source at a time. In the foreground, the coordinator admits files and companion groups within shared memory and CPU budgets. It can assign spare codec threads to JPEG XL through `codecThreads`, which defaults to one. Windows foreground scheduling uses the lesser of available physical memory and available commit, with 1 GiB of reserve and a cap of 8 GiB. It also caps the budget at one third of the memory available to .NET, subject to a 192 MiB floor. The conservative ceiling is 4 GiB when the Windows memory reading is unavailable or Background mode is active. Large groups may run alone within the worker’s file and pixel limits.

Background mode uses one worker and one codec thread and requests below-normal priority. The optional CPU cap binds image workers and their replacements to a shared set of logical processors in one Windows processor group using a Job Object. The UI and file coordinator stay outside that job. **Prevent idle sleep during conversion** uses a scoped Windows execution-state request that clears when the run finishes.

An unexpected exit invalidates that attempt’s output. The coordinator discards its temporary files once the worker exits and allows at most one isolated retry per source across the batch. A repeat failure is reported for that source. Cancellation stops new requests and retries. The managed publisher independently completes or reconciles any commit already in progress.

## Image pipeline and candidate selection

- The worker uses libjpeg-turbo, libjxl, libwebp, libpng and libheif for image formats. libheif uses libde265 for HEVC and dav1d for AV1. Little CMS 2 handles ICC transforms. The default worker uses its own container inventory and metadata writer. Exiv2 is available for an optional audit build, and the independent metadata harness uses Exiv2 and ExifTool. Neither is required by the shipped worker. See [Third-party components](ThirdParty.md).
- Resize works from an oriented, decoded image in high-precision linear light, with premultiplied color and alpha coverage. zimg handles Lanczos3 and Bilinear using planar row buffers. Box uses an exact-area filter in the worker. Decoding generally materializes a full image before resampling. The [native worker guide](../native/README.md) lists the read and image limits.
- The worker inventories regular metadata, vendor blocks and secondary media. It writes and checks the metadata for each candidate and reports loss or uncertainty. Standard and Strict define coverage independently of the loss response. Protected secondary media must survive any eligible transformation. HDR and floating-point inputs use an eligible unchanged or reversible route. Explicit privacy filters rule out unverified passthrough and JPEG reconstruction. Eligible JPEG privacy filtering can preserve the original quantized coefficients.
- Reversible JPEG → JXL reads the saved candidate back, reconstructs the complete source JPEG and compares its bytes. Pixel-lossless routes verify decoded samples. Re-encoded outputs are read back for format, geometry, orientation, precision and applicable metadata or alpha checks. Full output verification enables decode checks for other re-encodes and digest verification for unchanged copies. Each file captures the current run's setting when it starts and uses it through retries and publication.
- The worker returns candidates. C# ranks eligible outcomes using mandatory limits, format, protection rules and the measured file sizes. The optional fast savings estimate runs inside the worker for nonmandatory JPEG XL resizing at effort 6–9, with an eligible full-resolution fallback. The memory-only Effort 4 trial uses the same resized pixels and quality and can skip the configured-effort resize when its size exceeds the active cap plus margin.
- Compare output quality runs the same policy with the currently focused image in a private temporary directory. The preview coordinator selects the output and an eligible full-resolution comparison from the worker’s results. It publishes only to the dialog and cleans up the private files after cancellation or close.

## Publication and recovery

For encoded batch outputs, C# reserves and pins unique `.ImgReduce-<32 hex digits>.tmp` files in the exact destination folder. For In place, that folder is the source folder. The worker writes and verifies its candidates there. C# takes ownership of the winner, journals and renames it to the final name, and discards the others. Unchanged transfers use the C# staging and copy path. With full verification, SHA-256 is calculated while copying and compared against the staged primary data. Windows named data streams are excluded from new outputs and verification. A recovery hard link or copy can retain those streams as part of the original file.

| Operation | Publication behavior |
|---|---|
| New output or unchanged transfer | Revalidate the source and stage. Install the output using a no-overwrite rename. An unchanged In place result stays at its source path. An eligible in-place extension correction renames the original. |
| Destination conflict | Check before encoding when the final name is known. When candidate selection determines the name, check at publication. Explicit Skip or Overwrite applies to one conflict or the rest of the run. Pending conflicts release worker slots, so unblocked groups can continue. Revalidate the approved destination before touching it. |
| Destination overwrite | Keep a verified recovery path for the old destination. Recycle the old file when available. If Windows reports the Bin is disabled, separate one-time consent permits permanent overwrite for that run. |
| Move or in-place extension change | Publish and verify the output before source disposition, within the same file or companion-group transaction. Confirmed groups transfer intact. Report an output with its source retained if removal is unsafe or cannot be confirmed. |
| Same-path in-place replacement | Back up the verified original with a hard link under a read guard or a verified copy. Let Windows remove the original, then install the verified winner. |
| Same-path permanent replacement | Journal the original, move it by handle to a recovery path, and install the staged replacement with a no-overwrite rename. The old name can be briefly absent between renames. |

The app and worker declare `longPathAware` in their Windows manifests. Move and In place use Windows Shell `IFileOperation` for source removal after verification. Windows chooses recycling or permanent deletion for each item. The publisher checks per-item completion, the abort status and the source path, and counts recycling only when the Shell reports a Recycle Bin item. If deletion fails or is unconfirmed, the publisher keeps or recovers the original. Explicit recycle-only operations still require a confirmed Recycle Bin item.

The journal records the staged and recovery identities and the commit phase. On restart, the coordinator reconciles recorded operations with actual files. If the original name is free it can restore a verified original. If another file has claimed the name, it keeps recovery material and reports its location. On an ordinary abort it waits for active writers to close before cleaning attempt-owned files. A forced application exit before a candidate enters the journal can leave an uncommitted codec temporary file.

The coordinator prunes affected empty source subfolders only when enabled and restores affected folder timestamps deepest first. The results and CSV use confirmed publications and dispositions. The storage summary reports logical savings separately from estimated free-space change and confirmed Recycle Bin bytes.

## Distribution and verification

CMake and the pinned vcpkg manifest build the worker. The self-contained .NET publish includes the matching worker, replaceable libheif and libde265 DLLs, and license notices. Velopack packages the Windows installer and update feed. The app checks for updates on request in Preferences and asks before restarting to install. The installer guard protects a running app or worker.

See [Build from source](../README.md#build-from-source) and [verification and operating limits](Verification.md).
