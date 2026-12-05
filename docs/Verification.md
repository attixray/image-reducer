# Windows x64 verification

The first portable build was exercised on Windows 10 Enterprise 22H2, build 19045.6456. The C# application and C++ worker run as separate processes. The checks below use actual codecs and temporary files, except for the injected worker-failure tests and exact byte-count decision cases.

| Check | Observed result |
|---|---|
| Portable desktop | The ZIP was extracted to a new directory. The application opened its main window on Windows 10. Windows UI Automation found 106 elements, including File handling, Processing rules, Quick Sample and Review changes. The extracted worker passed the managed integration test. |
| File handling | All 45 default filesystem checks passed, including named NTFS streams, source directory timestamps, and a sidecar that appeared after review. Two additional assertions exercised the Windows Shell's rejection of a recycle operation on this host. |
| Decisions | Exact savings equality, independent thresholds, mandatory resolution, format eligibility, loss policies, animation, Motion Photo and independent consent for full-resolution lossy JXL passed. |
| End to end | The managed coordinator inspected a Unicode filename, previewed without writing the destination, encoded a real JXL, and restored the entire original JPEG byte for byte. A 64 × 48 source produced 32 × 24 under a mandatory bound. |
| Approval and identity | Missing or reused approval was rejected. A source changed after review was retained. Mixed batches produced results for healthy and damaged inputs. |
| Worker failure | One isolated retry recovered a failed input. A repeatedly failing input stayed failed while the next file succeeded. An unresponsive worker exited after the two-second cancellation grace period. |
| Metadata | A tagged, rotated test JPEG retained its artist, GPS and XMP title under preservation, produced corrected orientation and dimensions, and omitted the requested fields with privacy enabled. Both Exiv2 0.28.7 and ExifTool 13.30 read the results independently. The optional in-worker Exiv2 build was also exercised. |
| Codec fidelity | The native suite covers opacity, animation, pixel-lossless JXL, embedded JPEG reconstruction, orientation, thumbnails, private metadata, supported 16-bit SDR, profiled CMYK and protected HDR. It verifies that an archival Motion Photo JXL restores the complete synthetic JPEG and video trailer. |
| Scale | Two read-only scans of 50,000 real test files in 100 folders took 15.7 and 18.9 seconds on the development host. The set included 100 JPEGs, 100 associated XMPs, 100 disguised images and 49,700 other files. The destination stayed absent during review. These measurements are for this fixture and local storage. |
| Resampling | Matched decoded linear float inputs and separate 100 MP command-line pipelines were measured. zimg was selected for the worker's decoded-row interface. The worker's full 100 MP JPEG → 1920 × 480 JPEG run took 7.43 seconds and peaked at approximately 1,174 MiB private committed memory. |

[Native regression suite](../native/tests/worker_regression.py) · [Resampling evidence](../tests/Resampling/README.md) · [Windows filesystem test results and design choices](../tests/FileSafety/README.md)

Subsequent desktop checks on the same Windows 10 build covered native title bars and progress windows. Switching between light and dark updated the rendered captions of the main window and two open modal dialogs while preserving keyboard focus. Minimizing progress during work minimized the main window as well. Restoring it brought back the active progress dialog and preserved a maximized main window. When work finished in the background, Review changes, Conversion complete, and Quick Sample results each waited for the user to restore the application.

Worker affinity checks on Windows 10 22H2 confirmed that scanning, Quick Sample, and conversion shared a two-processor limit among active workers and their replacements. The checks also passed when Windows restricted the parent process to logical processors 0, 2, and 4. The native codec integration suite passed with the two-processor limit enabled and disabled. The test machine had six logical processors in one processor group.

The 0.1.1 Preferences dialog was exercised in isolation on Windows 10. Light and dark renders showed a readable, editable CPU count at the default dialog size. At 390 × 350 the scroll bar left the maximum count visible and the footer accessible. The checks covered Save and Cancel, conversion of the old combined folder preference, independent picker locations, and retaining a destination explicitly chosen for the session. Picker responses came from a test storage provider.

The Processing rules accordion was checked at window widths of 940, 1100 and 1256 pixels in light and dark themes. Both bounding-box dimensions fit on one line even at 100000 pixels. The megapixel limit toggled independently, and opening another section with the keyboard preserved the entered values. The numeric fields in Resolution, Size savings goals and Preferences were checked for vertical centering.

In the 0.1.12 portable build, Windows dialog checks verified right alignment for the resolution, savings and CPU core edit boxes. The four Reduced JXL built-in profiles matched the saved custom entries field for field. Loading a case-insensitive name collision preserved the edited profile and selected the next free numbered name. Dialog tests covered Save as name selection, confirmation and cancellation of an overwrite, creating a copy from a modified draft, and Duplicate numbering, collision rejection and switching to the saved copy. Renaming a profile preserved its unsaved changes.

In the 0.1.13 portable build, Windows checks verified the yellow Modified badge at the right edge of the Processing rules header in light and dark themes. The Preferences title appeared in the window caption, with Color theme as the first row. The default client height was 410 DIPs, with 16 DIPs between the CPU core field and the footer. A smaller dialog retained scrolling, CPU input validation and access to its footer. Compare output quality opened the selected file and displayed the results under the same name.

In the 0.1.14 portable build, the running dialog displayed all four size fields and updated them after publication. A seven-photo Copy run paused and resumed, then stopped on confirmation from the title bar Close button. Three verified outputs and all seven originals remained. Declining either abort prompt kept the paused batch, and completing another batch while its prompt was open closed the prompt and showed the results. The fixed dialog had no maximize control, and minimizing and restoring progress also minimized and restored its owner. The results footer fit at 390 DIPs. A test launcher received the approved Copy destination and the selected or fallback in-place folder. Worker integration checks verified the per-image average, mixed file accounting, unchanged in-place output size, and abort while paused.

## Quick Sample and button states

In the 0.1.11 portable build, the original on the left started at 1x and reached a hard limit of 20x with wheel input from either pane. The 4160 × 6240 original and 1154 × 1732 output showed matching framing at both limits. The output read 360.3% at the original’s 100%. Both 1:1 buttons, the centering reset, and drag panning at 1x were checked. Holding the full-resolution alternative at 10x kept the toolbar and both panes at 10x. Releasing restored the selected output and its matching magnification.

On Windows 10 22H2, two runs of the 0.1.10 portable build rendered both preview panes in 3.67 and 3.97 seconds after clicking Preview this output for a 4160 × 6240 JPEG with JPEG XL quality 90, effort 7 and full verification. The corresponding 0.1.9 run took 9.83 seconds. Direct runs of the old and new workers took 9.25 and 2.79 seconds. The two encoded JXL candidates matched byte for byte. The preview PNGs differed by at most one 8-bit value per color channel. A Display P3 fixture rendered identically before and after the change. Windows mouse checks covered native 100% startup in both panes, panning at 1x, wheel zoom on both sides, the hard 1x and 20x limits, both 1:1 controls, and restoring the selected output after holding the unresized alternative.

In 0.1.9, native Windows checks measured 20 DIPs between the preview toolbar groups at the default width and 10 DIPs at narrower widths. Close was 5 DIPs below Inspect with their right edges aligned. Tests covered pointer and keyboard comparison, disabled inspection, result cleanup and the error dialog. Separate checks confirmed the version in the Windows caption, theme selection in Preferences, and that controls in both the main and Preferences footers remained clickable while scrolling at their minimum sizes.

Windows UI checks for 0.1.8 covered the single-row preview toolbar at widths of 994, 500 and 390 DIPs. At the narrowest width, scrolling the toolbar exposed the full zoom track and reset button. Dragging to 100x updated both panes, and 1x fitted and centered both images. Close dismissed results and error messages. Separate workflow checks confirmed that Start conversion opens Review changes, canceling leaves the sources untouched, and an in-place run requires the approval checkbox before Accept and start conversion is enabled. Accepting a Copy plan delivered outputs and preserved all source hashes.

The 0.1.7 Windows x64 build passed 43 UI checks using a native window and the release worker. Preview this output opened the selected source directly, supported cancel and reopen, and released its temporary files on close. Holding the comparison button changed only the output pane and preserved the current framing. Releasing the mouse beyond the dialog restored the selected output. Pointer capture loss, window deactivation, keyboard release and focus loss also restored it. Native worker tests checked the alternative's full-resolution dimensions, rendered pixels and byte count. The button stayed disabled when the profile produced no eligible alternative.

The 0.1.6 workspace was checked at 1256 × 865, 1200 × 610, 760 × 610 and 560 × 460 DIPs. The bottom actions stayed reachable while the settings scrolled. Windows UI checks exercised the profile selector, discarding or retaining unsaved edits, saving, renaming and deleting a custom profile, and switching themes. Quick Sample ran the native worker for manual, automatic and single-photo selection. Selection, progress and results used one modal window. Back restored the selection and released the previous temporary previews before another run. Closing the main window during sample encoding cancelled the worker and released the temporary previews before the Windows desktop lifetime ended.

On Windows 10 22H2, the factory Web Sharing profile took 78.85 seconds to prepare five JPEG samples in 0.1.2 and 5.66 seconds in 0.1.3. The second photo took 19.3 and 1.3 seconds respectively. Measurements include inspection and generating full-resolution previews. An intermediate build using fast lossless compression took 10.76 seconds. Its temporary PNGs totaled 177 MB. The release stores the PNG pixel rows unfiltered and uncompressed and required 340 MB for the same five images. Opaque previews use RGB and transparent previews retain alpha.

A separate Windows UI run sampled four images across JPEG, WebP and JPEG XL. The progress window reported the processing phases and gave way to a results dialog with all four entries. At 20×, dragging the original, output or encoded alternative kept the previews aligned, stopped at image boundaries and released pointer capture. In both themes the enabled button labels retained at least 5.37:1 contrast on hover and the disabled buttons kept their fill.

In 0.1.4, Windows wheel events over either pane adjusted the shared zoom between fit and 20×. Rendered pixel checks verified the per-pane percentages for different input and output resolutions and confirmed that zoomed images reached into the former letterbox area with their proportions intact. A native cursor check verified the transparent open-hand bitmap and its palm hotspot.

The packaged 0.1.5 build passed 77 Windows UI checks. These included opening and revisiting photos at original 100%, clicking each pane’s 1:1 button, fitting both images, switching to an alternate, and using the controls at 500 DIP window width. The 1:1 settings also worked below fit and above 20× fit. Rendered pixels matched native size at simulated display scaling of 100%, 125%, 150% and 200%. Separate checks compared fractional Box reduction with independently calculated area weights, including alpha and tile boundaries, and verified nearest-neighbor magnification at 160% and 300%.

## Batch throughput

The 1.0.19 Windows x64 worker was compared with 1.0.18 using the same generated 3000 × 2000, 8-bit RGB JPEG. The table gives median worker request times for five measured runs after warm-up, alternating the two versions. Both used full verification, a 1280 px width limit, Lanczos3 and two codec threads. JPEG used quality 92 and JPEG XL used quality 90 at effort 5.

| Worker request | 1.0.18 | 1.0.19 |
|---|---:|---:|
| Validate a JPEG for unchanged transfer with a companion under a JXL profile | 798 ms | 47 ms |
| Resize and verify JPEG output | 288 ms | 210 ms |
| Resize and verify JPEG XL output | 494 ms | 431 ms |

Both resized outputs matched their counterparts by SHA-256. For an unchanged transfer, 1.0.18 staged 1,476,339 bytes of candidates that the coordinator discarded. The 1.0.19 worker validated the source without creating candidate files.

An end-to-end Copy run used four copies of that JPEG, each paired with an XMP, with a two-core limit and early approval. From starting Review through verified publication of all eight files, the median fell from 3.02 s to 0.99 s over four runs per version after warm-up. All eight delivered files matched their sources by SHA-256.

Six 26 MP JPEGs were processed from local storage on Windows 10 22H2 with six logical processors. Both versions used the factory Web Sharing profile, Copy mode, full verification and an unrestricted foreground run. Elapsed time includes the scan, encoding, verification and publication. CPU time covers the coordinator and all its workers. All six published JPEGs matched byte for byte between releases.

| Version | Elapsed | Images/min | CPU time | Average CPU usage |
|---|---:|---:|---:|---:|
| 0.1.1 | 22.88 s | 15.7 | 22.72 s | 16.6% |
| 0.1.2 | 4.21 s | 85.5 | 8.02 s | 31.7% |

On a 76-image run with the same settings (74 at 26 MP and two smaller images), 0.1.2 published all 76 JPEGs in 26.98 seconds, including 1.24 seconds to scan. Throughput was 169 images/min and average CPU usage was 48%. The inputs were read-only copies and their SHA-256 digests matched after the run. At peak, six workers were active and their combined sampled working set reached 1,672 MiB.

The JPEG XL regression suite also exercises a reversible JPEG larger than 2 MiB. It verifies the exact JPEG while creating the archive, then opens the JXL as a new input and compares the restored file with the source bytes. This covers both the known-size verification buffer and the growing buffer used when restoring an external JXL. The 0.1.1 worker repeatedly offered a 64 KiB buffer when libjxl requested more space.

For one 26 MP JPEG, the 0.1.2 worker produced and verified both the reversible and resized JXL candidates in 3.24 seconds with one codec thread and 1.94 seconds with six. Both runs used quality 90 and effort 7. Each candidate matched its counterpart byte for byte.

With the factory Photo Library Optimization profile and the fixed JPEG XL worker, six 26 MP JPEGs took 13.16 seconds under the previous 4 GiB memory ceiling. With the Windows foreground memory budget, two workers finished the batch in 7.86 seconds (45.8 images/min). Average CPU usage rose from 30.8% to 50.6%. All six published JXL files matched across runs. The lowest sampled available physical memory was 4,773 MiB and the lowest available commit was 7,237 MiB.

## Current operating limits

- The release worker applies a 160 million pixel limit and a 768 MiB compressed input limit. It protects unsupported floating-point/HDR transforms by choosing a qualifying unchanged or reversible output, or by retaining the source when a mandatory condition excludes it.
- The application requires affirmative Windows Shell evidence before reporting a successful recycle. Recycling was disabled for the test account's fixed volumes. The rejection and source-retention path was observed. Restoring a successfully recycled original from an enabled Bin remains to be qualified.
- Permanent same-name replacement uses a journaled, identity-checked rename followed by no-overwrite publication. The previous name can be restored if publication fails. See the filesystem notes for hard-link recovery and its verified-copy fallback.
- Explicit privacy uses freshly produced candidates. JPEGs without required color or orientation transforms can retain their quantized coefficients while removing metadata. The GPS policy can also omit descriptive fields that the worker cannot independently sanitize. Color-managed previews contain rendered pixels and a known output color space.
- Windows 11, a clean Windows installation, UNC/network volumes and non-NTFS recovery require separate qualification. The bundled package is a locally verified Windows x64 build. The headless automation CLI belongs to the later roadmap.
