# Image Reducer Application Specification

Image Reducer resizes and converts image batches. Its default profile keeps a full-resolution result when resizing saves too little additional space. Users can require an output format and enforce resolution limits independently. Every run opens a review for approval before it writes to source or destination folders.

## Inputs and outputs

| Input | Extensions | Eligible encoded output |
|---|---|---|
| JPEG | `.jpg`, `.jpeg`, `.jpe`, `.jfif` | JPEG or JPEG XL |
| JPEG XL | `.jxl` | JPEG XL or JPEG |
| WebP | `.webp` | WebP with **Source format**, or JPEG or JPEG XL |
| PNG and APNG | `.png`, `.apng` | JPEG XL for eligible still images |
| HEIC/HEIF | `.heic`, `.heif`, `.hif` | JPEG XL for eligible still images, or JPEG for eligible opaque 8-bit still images |
| AVIF | `.avif` | Same as HEIC/HEIF |

Select files or folders and optionally include subfolders. Copy and Move preserve the relative folder structure. Other recognized image formats, including TIFF, BMP, GIF, PSD and camera RAW, can be transferred unchanged under their own file handling rule.

**Resolution** offers **Keep original** and **Limit size**. **Output format** offers **Source format**, **JPEG** and **JPEG XL**. The selected format is a preference unless **Force output format** is enabled. Otherwise the original can win and keep its existing format. **Source format** can resize an eligible JPEG, JPEG XL or WebP in the original format. PNG, HEIC/HEIF and AVIF are transferred unchanged with **Source format**, subject to the applicable requirements.

Animated WebP, JPEG XL, APNG and HEIF/AVIF sequences remain eligible only for unchanged transfer. The app skips the file if a mandatory resolution limit or required output format rules that out. JPEG encoding requires opaque pixels and supported precision. An alpha channel that is fully opaque can qualify when the input route supports its conversion. HEIF/AVIF with alpha is eligible for JPEG XL.

### Format-specific preservation

- **JPEG and JPEG XL.** JPEG → JXL first tries an archive that restores the complete original JPEG byte for byte. If that is unavailable for an otherwise valid JPEG, the app can consider a JXL that preserves decoded pixels, color interpretation and orientation losslessly. That route can produce a larger file. JPEG XL → JPEG restores the JPEG bitstream when eligible reconstruction data is present. Required JPEG can use a lossy full-resolution encode when an eligible lossless JPEG is unavailable.
- **Motion Photo JPEG.** **Keep direct playback** keeps the original JPEG eligible and preserves its direct playback. **Allow reversible JPEG XL archive** permits a smaller full-resolution JXL after the worker verifies that reconstruction restores the complete JPEG, including its video and trailing data. The JPEG must be restored before playback. Other protected embedded media, such as gain maps and depth images, also require a verified preservation route. Mandatory constraints can cause an unchanged-only image to be skipped.
- **PNG.** Verified pixel-lossless JPEG XL is the full-resolution conversion route. With metadata preservation enabled, PNG pixels-per-metre values are written exactly as JPEG XL EXIF resolution and verified after encoding. Conflicting EXIF density and PNG pixel aspect ratios without a physical unit still trigger metadata protection. The separate **Allow lossy PNG → JXL below** control permits a trial at the selected JXL quality. A full-resolution lossy result must be strictly smaller than the configured share of the verified lossless JXL and meet the active savings goals. **Photo Library Optimization** sets the share to 30%. **Lossless JXL Archive** leaves the trial off. Indexed, transparent and 16-bit PNGs qualify only for unchanged transfer or eligible full-resolution lossless JXL. APNG remains unchanged. An eligible ordinary PNG that exceeds the resolution limits can also have a resized candidate.
- **HEIC/HEIF and AVIF.** Eligible static SDR images use the image pipeline with recognized EXIF, XMP and ICC under the active metadata policy. JPEG XL can preserve straight alpha and the supported source precision. When the source lacks an ICC profile, supported NCLX color descriptions can be translated to ICC. HDR, sequences, multiple top-level images and containers with protected auxiliary depth or gain map data use unchanged transfer if eligible.

## Resolution, encoding and file-size decisions

A profile can set a bounding box, a maximum pixel count, or both. The app calculates the largest fitting whole-pixel dimensions from the displayed orientation. It retains the aspect ratio within pixel rounding, with at least one pixel on each axis. It does not crop or upscale. The resampling choices are **Lanczos3**, **Bilinear** and **Box**. Resizing uses linear light and filters premultiplied color and alpha coverage. Pixel output from CMYK or YCCK JPEG requires a usable input ICC profile and is converted to tagged sRGB. Supported integer SDR output to JXL keeps the source precision up to 16 bits. HDR and floating-point inputs use an eligible unchanged or reversible route.

JPEG, JPEG XL and WebP have separate quality settings. Newly encoded JPEGs use optimized Huffman tables and expose progressive encoding and `4:4:4` or `4:2:0` chroma sampling. The JPEG XL slider shows quality on a 0–100 scale and the corresponding encoder distance, for example **90 · distance 1.0**. At 100, JPEG XL encodes the supplied pixels losslessly. Any resizing or color transformation still applies. JPEG XL **encoding effort** ranges from 1 to 9, with a timing note at 8–9.

1. **Find the best full-resolution result.** Rank the eligible original and lossless outcomes by complete file size. Ties favor the original and then an eligible reversible route. When required JPEG has no eligible original or lossless JPEG, a verified full-resolution lossy JPEG can be the fallback.
2. **Compare the resize.** With **Only if pixel count drops by more than** enabled, the rounded target dimensions must reduce the total pixel count by more than the entered percentage before an optional resize is encoded. The control is off by default and starts at 20%. For an eligible resize, apply each enabled savings goal against the original or the best eligible full-resolution result. Both goals start at 10% in the default profile. With the original savings goal off, an optional resize can match the original file size. Each comparison uses complete bytes including embedded metadata, and equality at the threshold qualifies. If the resized file misses an active goal, keep the eligible full-resolution result.
3. **Apply mandatory limits.** **Require these resolution limits** disables the pixel count threshold. The output must fit even if it is larger than the original. A full-resolution result that exceeds a limit is ineligible. If further format or preservation requirements rule out every result, skip the file and retain the source. This option is off in the default profile.
4. **Consider authorized loss at full resolution.** **Allow lossy full-resolution JPEG XL** adds a candidate with **Keep original** and JXL quality below 100. It applies to JPEG XL output, including an original-format JPEG XL input. A lossy candidate must meet the active savings goals and be smaller than any eligible lossless fallback. Forcing JPEG XL does not by itself authorize a lossy full-resolution encode. PNG uses its separate control.
5. **Estimate optional JXL savings.** **Fast estimate margin** is off by default. For optional resizing to JXL at Effort 6–9, with an eligible full-resolution fallback, the app tries Effort 4 in memory at the same dimensions and quality. It skips the configured-effort resize only if the trial exceeds the more restrictive active byte limit plus the margin, which defaults to 15% of that limit. The estimate can miss a potential winner. The result records when it skips the encode. Mandatory resizing always uses the configured effort.

### Decision examples

| Input and settings | Selected result |
|---|---|
| 1,000,000-byte original with a 10% goal and no stricter second goal | A 900,000-byte resize qualifies. A 900,001-byte resize misses the goal. |
| 1 MB original, 850 kB resize, 780 kB reversible JXL | 780 kB full-resolution JXL. |
| 1 MB original, 800 kB resize, 820 kB reversible JXL with both goals at 10% | 820 kB full-resolution JXL. The resize saves only about 2.4% against it. |
| Full-resolution comparison, 840 kB lossless JXL and 800 kB lossy JXL from a 1 MB JPEG | At a 10% second goal, the 840 kB lossless file wins. With that goal disabled and full-resolution lossy JXL authorized, the 800 kB file wins. |
| 1 MB original JPEG and 1.1 MB lossless JXL | Original with JXL preferred. The 1.1 MB JXL can win when JXL is required. |
| 5 MB original, 4 MB reversible JXL and 500 kB resize with protected metadata loss, In place | **Protect originals** excludes the resize. The 4 MB JXL wins if it fits all mandatory conditions. Otherwise the original stays. |
| 8 MB Motion Photo JPEG and 6 MB JXL that verifies complete JPEG reconstruction | Direct-playback profile keeps the JPEG. The archival profile selects the JXL. |
| Transparent WebP with required JPEG, or oversized animated WebP with a mandatory resize | Skip and retain the source. |

## File handling and verification

| Mode | Supported images | Other image formats | Other files |
|---|---|---|---|
| In place | Replace with the selected eligible output or keep the original | Keep | Keep or recycle |
| Copy | Write to the destination and retain the original | Copy or skip | Copy or skip |
| Move | Write and verify at the destination before removing the source | Move or skip | Move or skip |

**Other image formats** is independent of **Other files**. Before treating a file as miscellaneous, the app can inspect a bounded signature so a mislabeled image stays protected. Unreadable or ambiguous image suspects stay at source. Videos that the file handling policy skips are listed by name and size without opening their contents, except for a possible Live Photo association. Damaged images are reported per file. A JPEG with the supported single stray byte before a quantization-table marker can qualify for a verified reversible JXL that restores the stray byte.

**Fix mismatched file extensions** sits next to the file handling choices in Destination and is off by default. **Preferences → Workspace → Remember Destination state** restores both the expanded or collapsed panel and the extension correction setting. When a supported image stays in its detected format, Copy and Move use the corrected name at the destination. In place renames the original in its own folder. The standard collision rules apply. Connected or uncertain companion groups keep their associated names.

**Sidecars and Live Photos.** The app recognizes both `IMG_001.jpg.xmp` and `IMG_001.xmp`, plus `.aae` sidecars. It checks matching MOV candidates for Live Photo content identifiers. Review shows associated or uncertain companions, including a sibling discovered outside the selection when it is relevant to the plan. Confirmed groups transfer intact under the approved names, with all members verified before source removal. Changes that could break an association favor an eligible unchanged transfer. Ambiguous groups and unmatched XMP or AAE files are protected from miscellaneous recycling. A privacy-filtered copy can omit the companion when the review discloses that omission.

**Original file handling.** Move handles each file or companion group after verified publication. In place handles its original during replacement. Windows decides whether the original goes to the Recycle Bin or is permanently deleted. Move is also available on network shares. If Windows cannot confirm removal, Image Reducer keeps or recovers the source and reports any delivered output separately. **Remove folders emptied by the run** is off by default and applies to affected empty subfolders.

**Destination conflicts.** When two inputs would convert to the same name, the app can retain the source extension, for example `photo.jpg.jxl` and `photo.webp.jxl`. It protects existing source names and uses the destination folder’s case rules. For an existing destination, the conflict dialog offers **Skip this**, **Skip all**, **Overwrite this**, **Overwrite all** and **Abort conversion**. All applies only to the current run. Known output names can be checked before encoding. When the winning candidate determines the name, the app checks after evaluation unless Skip all already covers every possible target. Unblocked files continue during a prompt. Approved overwrites recycle the old destination when available. If Windows reports the destination Bin disabled, permanent overwrite requires a separate confirmation once per run.

**Full output verification** is on by default and configurable per profile. An unchanged copy hashes source bytes while streaming and checks the staged copy. Ordinary re-encodes are decoded to verify their output properties. Required lossless, reconstruction, alpha, privacy, publication and source-disposition checks still apply where relevant with the full verification switch off. Invalid outputs leave the source protected.

## Metadata and timestamps

**Preserve metadata** is on by default. **Standard coverage** checks recognized image metadata, including EXIF/GPS, XMP, IPTC and color profiles. **Strict coverage** also protects identifiable opaque MakerNote and vendor blocks. Matching block bytes alone cannot verify references that a pixel transformation may invalidate. The default profile uses Strict and **Protect originals**. Secondary image and video payloads have their own preservation rules in both coverage modes.

| If metadata would be lost | Behavior |
|---|---|
| **Protect originals** | Copy can deliver the output and warn. Move can deliver the output while keeping the source. In place excludes the candidate and considers another eligible outcome. |
| **Warn before replacement** | Review discloses the loss policy and the operation can proceed with a warning in the result. |
| **Allow and log only** | The operation can proceed and the per-file result records the loss. Review still shows the policy. |

The default keeps embedded thumbnails. Re-encoding can update or intentionally omit them according to the profile. Pixel transforms apply the source rotation and mirror orientation and normalize retained geometry and orientation tags to match the output.

**Privacy** can require GPS removal or removal of descriptive metadata. The finished output must meet that requirement. This excludes original copies, JPEG reconstruction and companion transfer where they would reintroduce the excluded data. Eligible JPEG filtering can preserve quantized coefficients. Otherwise an eligible re-encode can include only permitted metadata. The app skips an output if required removal cannot be verified.

File and folder timestamp preservation are independent and on by default. Creation and last-modified timestamps are restored as the filesystem allows. Last access is best effort and excluded from identity and loss checks. Folder timestamps are restored deepest first. New outputs use the primary file data stream. Windows named streams such as `Zone.Identifier` are outside the metadata preservation and verification policy.

## Workspace, profiles and preferences

Image Reducer ships for Windows 10 22H2 x64 and Windows 11 x64. The interface is English. In **Preferences → Workspace**, **Appearance mode** controls light or dark appearance. **Accent color** offers Orange (default), Green, Blue, Teal, Purple, Rose, Gray and System. Gray uses neutral interface colors. System follows the Windows accent color independently of the appearance mode. **Color intensity** offers High, Mid (default) and Low. Appearance changes preview immediately in Preferences and the workspace. **OK** saves them. Closing Preferences without **OK** restores the saved appearance. Intensity applies to interface colors. Photos and status indicators keep their own colors. The main window title shows the app version. **Preferences → About** shows the installed version, links to the source repository and lets users read the bundled license and third-party notices. The **Third-party overview** displays its headings, notice list and source URLs as plain text. See [verification](Verification.md) for the platform coverage.

- **Sources** uses a virtualized list sized to the window. **Include subfolders** sits next to the file count in the panel header. The bottom status bar shows the count and size of visible files alongside the count and size of selected files. Filename and format filters control the list. **Formats** starts at **All files** and includes **All supported formats** and **Clear**. Format filters use filename extensions. Under **Listed**, **Select all** and **Deselect all** apply to every match, including rows outside the viewport. Under **Not listed**, the same actions apply to the remaining source files. Each action preserves the selection in the other group.
- **Destination** shows the output folder picker and Explorer shortcut in its header for Copy and Move. The mode selector sits below it, followed by compact selectors for other image formats and other files. Sources and Destination remember their expanded state independently.
- **Processing rules** contains the profile selector, profile actions and **Output format** above the **Resolution**, **Encoding**, **Size savings goals** and **Metadata** sections. Sections expand independently and show summaries of the active rules. The resolution box places width and height together and puts the megapixel limit on a separate row. The resampling filter uses a compact selector. Metadata aligns its labels and compact selectors in two columns. Size savings goals aligns its checkboxes on the left and its compact numeric fields on the right, with the percent sign after each field. **Source format** exposes a selector for which encoder’s settings to edit. With **Source format** and **Limit size** active, the bottom of **Resolution** warns when the selection includes image formats that cannot be resized. The **Source format** tooltip explains which formats support resizing. The warning uses filename extensions until a preview identifies the actual format.
- **Preferences** sets input and output folders independently. Each defaults to remembering its last location or can use a fixed folder. Browsing falls back to Pictures when the preferred location is unavailable. An explicitly chosen destination takes precedence for that session. Preferences also controls sleep prevention, Background mode, the CPU cap and installed updates.

Profiles save processing rules, including recursion and the applicable handling of other image formats and files. Source, destination and run mode are session choices. The yellow **Modified** badge marks rules with unsaved edits. **Save as…** prefills the active name and asks before replacing an edited custom profile. **Duplicate** opens **Duplicate as…** for a clean profile with an unused numbered name. Saving the copy selects it. Custom profiles can be renamed or deleted, and **Reset changes** restores saved rules after confirmation.

| Built-in profile | Rules |
|---|---|
| **Photo Library Optimization** | Default. Prefers JPEG XL, uses optional 1920 × 1920 and 2 MP limits and both 10% thresholds, keeps direct Motion Photo playback, and allows eligible PNG trials below 30% of lossless JXL. |
| **Lossless JXL Archive** | Keeps full resolution, prefers lossless JPEG XL, and permits verified reversible Motion Photo archives. |
| **Web Sharing** | Requires JPEG within 1920 × 1920 and 2 MP, removes descriptive metadata, and skips unsanitized companions and passthrough files. |
| **Reduced JXL** | Three **Standard** presets at 1920 px / 3 MP, 2880 px / 6.3 MP and 3840 px / 12 MP, plus a **Strict** preset at 3840 px / 12 MP. Each requires 20% savings vs. the original and 10% vs. the full-resolution result. Standard logs metadata loss and permits lossy full-resolution JXL when switched to **Keep original**. Strict warns and retains thumbnail preservation and full verification. |

Built-ins are read-only and can be copied into editable profiles. The installed app checks for updates in Preferences and asks before restart. The app and its worker update together. The Windows installer waits for a running app or worker to close.

## Compare output quality

Double-click a source file that can be previewed, or choose **Compare output quality** for the focused image. Both actions work whether or not the file is checked for the batch. The comparison uses the active profile and shows the original as soon as its preview is ready, with placeholders for work in progress. The preview frames and zoom controls follow the selected accent and intensity. The image backdrop stays neutral. It shows the dimensions, formats, measured sizes and decision reason. The right pane labels verified lossless conversions, including the unresized encoded alternative when it is on screen. The reason wraps in the footer and can be scrolled when it needs more space. If no output can be selected, the right pane shows the specific scan or conversion rejection and scrolls long messages. It uses private temporary files and does not change sources, destinations or batch approval.

The original opens centered at native pixel size. The **Zoom** slider and wheel control the original from 1× to 20×, with matching framing in the output pane. The output can exceed 20× and both panes show their own percentages. Dragging with the open-hand cursor pans both panes. At native size or above, the previews render without interpolation. **Fit** displays both full images, the toolbar **1x** centers the panes and resets the zoom, and each pane has its own **1:1** control. The **Hold to inspect unresized encoded alternative** button shows an available full-resolution encode while pressed. Releasing it restores the selected output.

## Review, run and results

**Review and convert…** opens **Review changes** immediately. The scan inspects checked files in the background. The plan includes relevant companions and issues. Unchecked files stay out of planned-operation counts. Review lists the potential consequences, including resizing, lossy encoding, data removal, changes to originals or other files, and files expected to be skipped. Right-click a planned row or use its file actions button to open the Sources file menu. A supported still can have a bounded hover thumbnail.

Only **Accept and start conversion** authorizes writes. Early approval covers the full checked selection. Prepared files can start converting while the remainder is still pending. The app checks the remaining files just before conversion in batches of up to 64 and keeps related files together. Move and In place require explicit acknowledgement of source changes where applicable. Canceling Review ends the pending run.

**Running conversion** shows progress, planned and processed input bytes, current output bytes and average relative output size. The average uses each completed image’s output-to-input ratio. The **Size %** column shows each delivered output as a percentage of its input size, with 100% for unchanged files. Right-click a file activity row or use its file actions button to open the Sources file menu. The menu stays open in the same position as activity rows refresh and follows the selected file to its published replacement after a move or rename. Right-click a results row to open the same menu for the published output, or for the source if no output was published. Delete is disabled in these workflow windows. **Pause** holds pending work while current work finishes. **Resume** continues the batch. **Abort** and closing the progress window ask for confirmation, stop new work and keep completed results. The progress window minimizes and restores with its owner.

**Background mode** requests below-normal worker priority and runs one file at a time. **Limit max usable CPU cores** independently sets the total logical processors available to image workers. **Prevent idle sleep during conversion** applies during the run. The display can still turn off.

**Conversion complete** lists confirmed results and per-file reasons with **Export CSV** and **Reveal results in File Explorer**. **Size %** shows the final file size as a percentage of the input size. An unchanged file kept in place shows 100%. Rows without a measured result show a dash. It distinguishes logical file-size savings, written bytes, retained originals and bytes confirmed in the Recycle Bin. Recycled bytes continue to occupy space until the Bin is emptied, including when moving within one drive.

See [Architecture](Architecture.md) for the process boundary, worker protocol, staging and recovery.
