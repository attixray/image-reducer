# Image Reducer

Image Reducer is an open-source Windows app for resizing and converting batches of JPEG, JPEG XL, WebP, PNG, HEIC/HEIF, and AVIF images. It measures the candidate file sizes and can keep a full-resolution version when resizing saves too little extra space. Compare a single image side by side before you approve the batch.

**[Download Image Reducer for Windows x64](https://github.com/attixray/image-reducer/releases/latest)** · [Build from source](#build-from-source)

![The Image Reducer workspace with a photo batch, destination controls, and an optional pixel count threshold](docs/images/batch-setup.png)

## Install

Image Reducer targets Windows 10 22H2 and Windows 11 on x64. The desktop app has been verified on Windows 10 22H2. See the [verification notes](docs/Verification.md) for the test results and outstanding platform checks.

- **Installer.** Run `ImageReducer.Desktop-win-x64-Setup.exe`. If Image Reducer is running, Setup waits for you to finish or abort the conversion and close the app before you choose **Retry**. Use **Preferences → Updates → Check for updates** to download a future release and confirm its installation. The app and its image worker update together.
- **Portable ZIP.** Extract the entire archive and open `ImageReducer.exe`. To update, close the app and extract the newer ZIP into a fresh folder.

Both distributions include the .NET runtime. Public downloads and in-app updates are available without signing in to GitHub. The Windows packages are unsigned.

## Resize your first batch

1. Under **Sources**, use **Add files** or **Add folders** and choose whether to **Include subfolders**. Filter by filename and format. Use **Select all** or **Deselect all** under **Listed** for the matches or under **Not listed** for the remaining files.
2. Pick a profile under **Processing rules**. Select **Copy** and a destination folder to keep the originals while you try the app.
3. Double-click a photo in **Sources** or select it and choose **Compare output quality**. The preview uses the current profile and shows the measured sizes and dimensions for both files. The output pane labels verified lossless conversions and shows the reason when the current rules rule out all outputs. Choose **Fit** for the full images, use **1:1** for pixel inspection, or scroll to zoom and drag to pan. Hold the comparison button beneath the output to see a full-resolution encode when one is available.
4. Choose **Review and convert…** to open **Review changes** while the selected files are scanned. Image Reducer explains an empty selection or a plan with no changes to make. Otherwise, review the possible effects and choose **Accept and start conversion** to approve the full checked selection. Already checked files enter conversion first. The rest are checked just before conversion in batches of up to 64, keeping related files together.
5. **Running conversion** shows how many of the selected files have been processed and how many were skipped. You can pause, resume, collapse **File activity**, or change **Full output verification** for files that are about to start. At the end, use **Reveal results in File Explorer** or export a CSV of per-file outcomes, sizes, and reasons.

### Compare the output

![Compare output quality with linked framing, a verified lossless JPEG XL, and measured savings](docs/images/compare-output.png)

### Review the batch

![Review changes showing the checked files, the destination, the planned operations, and the conditions for approval](docs/images/review-changes.png)

## Choose a profile

| Profile | What it does |
| --- | --- |
| **Photo Library Optimization** | The default. Prefers JPEG XL and tries a resize for images outside a 1920 × 1920 box or above 2 megapixels. A resize needs to clear both savings thresholds. |
| **Lossless JXL Archive** | Keeps the original dimensions and prefers lossless JPEG XL. It can archive a Motion Photo when restoring the JPEG recovers the entire original, including its video, byte for byte. Restore the JPEG to play the video. |
| **Web Sharing** | Requires JPEG output within the resolution limits and removes descriptive metadata, including location data. |
| **Reduced JXL — 1920 px / 3 MP (Standard)** | Tries both resize limits and logs metadata loss. The preset allows lossy JPEG XL if you switch to Keep original with quality below 100. |
| **Reduced JXL — 3840 px / 12 MP (Standard)** | Uses the same rules with a 3840 × 3840 box and a 12-megapixel limit. |
| **Reduced JXL — 3840 px / 12 MP (Strict)** | Uses strict metadata coverage, warns about loss, and fully verifies the output. |
| **Reduced JXL — 2880 px / 6.3 MP (Standard)** | Uses the standard metadata rules with a 2880 × 2880 box and a 6.3-megapixel limit. |

For the default profile, suppose a **1,000 kB JPEG** can become an **820 kB reversible JPEG XL** at full resolution or a **780 kB resized file**. Resizing saves 22% against the original and about 4.9% against the full-resolution option. With both thresholds set to 10%, Image Reducer selects the **820 kB full-resolution file**. The resize would need to be 738 kB or smaller to qualify. If you turn on **Require these resolution limits**, an eligible resize that fits can be selected regardless of savings.

Under **Resolution**, enable **Only if pixel count drops by more than** to gate optional resizing by total pixels. At 20%, the resized image must have fewer than 80% of the original pixels. Required resolution limits override this setting.

You can turn each savings goal on or off, edit its percentage, choose a bounding box or megapixel limit, and save your settings as a profile. **Save as…** starts with the current name and asks before replacing a changed saved profile. For a clean saved or built-in profile, use **… → Duplicate** to start from the first available numbered name. Saving the copy makes it active. Built-in profiles are read-only. Use **… → Reset changes** or reselect the active profile to restore its saved rules after confirmation.

**Fast estimate margin** in **Size savings goals** is off by default. For optional JPEG XL resizing at Effort 6–9, it tries Effort 4 with the same quality and dimensions. If the estimated size exceeds the savings limit plus the margin (15% by default), Image Reducer can keep an eligible full-resolution output. A larger margin gives more candidates a chance at the selected effort. Mandatory resize limits always use the selected effort.

Resolution and output format are independent. With **Force output format** off, an eligible original can keep its existing format. With it on, the app skips files for which it cannot produce an eligible output in the chosen format.

Image Reducer reads **JPEG** (`.jpg`, `.jpeg`, `.jpe`, `.jfif`), **JPEG XL** (`.jxl`), **WebP** (`.webp`), **PNG** (`.png`, `.apng`), **HEIC / HEIF** (`.heic`, `.heif`, `.hif`), and **AVIF** (`.avif`). With **Source format**, eligible JPEG, JPEG XL and WebP files can be resized in their existing format. **Resolution** warns if the selection includes image formats that cannot be resized in this mode. A reversible JPEG XL can restore the original JPEG byte for byte. Recognized formats such as camera RAW can be transferred unchanged.

Select **JPEG XL** to convert static PNGs. With metadata preservation enabled, the app carries valid PNG DPI values into JPEG XL EXIF and verifies them after encoding. **Photo Library Optimization** compares a lossy full-resolution encode with the verified lossless JXL and requires it to be strictly smaller than 30% of that file, as well as meeting the profile's savings goals. Indexed, transparent and 16-bit PNGs qualify only for full-resolution lossless output. APNG remains eligible for unchanged transfer, subject to mandatory constraints.

Static HEIC/HEIF and AVIF can be converted to JPEG XL, with alpha and compatible color profiles preserved. Opaque 8-bit inputs are also eligible for JPEG. Embedded EXIF and XMP follow the active metadata policy. Image sequences, HDR, and files with protected auxiliary images such as depth maps stay in their original format or are skipped when the profile requires an incompatible transformation.

## Handle originals and long runs

| Mode | What happens to the source |
| --- | --- |
| **Copy** | Keeps the original and writes the selected output to the destination. |
| **Move** | Writes and verifies the output in the destination before asking Windows to remove the original using its default delete behavior. |
| **In place** | Replaces the original with a verified output when the rules allow it. If the original wins unchanged, it stays in place. |

Copy and Move preserve the relative folder structure. The review includes protected companions such as XMP sidecars and Live Photo videos. Windows chooses whether to recycle or permanently delete verified originals, including when the source is on a network share. If Windows cannot confirm removal, Image Reducer keeps or recovers the source and records the reason. When the Recycle Bin is disabled on a destination drive, overwriting existing outputs requires a separate confirmation once per run. Results distinguish file-size savings from estimated free space, since files in the Recycle Bin still occupy space.

In **Destination**, enable **Fix mismatched file extensions** beside the file handling choices to use the detected extension when a supported image stays in its original format. Copy and Move use the corrected name at the destination. In place renames the verified original in its folder. Review lists the possible corrections, and companion groups keep their paired names. **Remember Destination state** in Preferences saves this option for the next launch.

Under **Preferences → Workspace**, choose **Appearance mode** (System, Light or Dark) and **Accent color**. Choose **Orange** (the default), Green, Blue, Teal, Purple, Rose, Gray for neutral controls, or **System** to follow the Windows accent color. **Color intensity** offers **High**, **Mid** (the default), and **Low**. Appearance changes preview immediately in Preferences and the workspace. Select **OK** to save them, or close Preferences to restore the saved appearance.

In **Preferences**, set the input and output folders independently. For example, remember the last input folder so you can work through different albums, and select a fixed output folder for your converted copies. You can override the destination for the current session under **Destination**.

Click the **Sources** or **Destination** header to collapse or expand that panel. Both panels remember their last state by default. In **Preferences**, turn off either panel's setting to have it start expanded.

![Preferences showing Orange and Mid selected and separate controls for remembering the Sources and Destination panel states](docs/images/preferences.png)

**Preferences → About** shows the installed version and links to the source repository. Use **Read license** or **Browse licenses** to view the bundled documents.

Select **Limit max usable CPU cores** and type the maximum number of logical processors to share across image workers during scanning, output previews, and conversion. The cap is off by default. During foreground conversion, several photos can run at once when memory allows. JPEG XL can also use multiple threads on one photo. **Background mode** processes one file at a time on a single codec thread at below-normal priority. **Prevent idle sleep during conversion** is also available.

## Build from source

The desktop app uses C#, .NET 10, and Avalonia. A separate C++ worker handles image inspection, encoding, resizing, and output verification. The app owns approval and changes to user files.

On Windows x64, install Git, the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), and Visual Studio or Visual Studio Build Tools with **Desktop development with C++**, the x64 MSVC tools, and a Windows SDK. Use CMake 3.24 or later with support for your Visual Studio version. The build script uses `cmake.exe` on `PATH` or the copy bundled with Visual Studio.

From a fresh checkout, run these commands in PowerShell at the repository root. The first build downloads the pinned vcpkg ports and restores the .NET dependencies.

```powershell
git clone https://github.com/microsoft/vcpkg.git .tools/vcpkg
$vcpkgRevision = (Get-Content -Raw native/vcpkg.json | ConvertFrom-Json).'builtin-baseline'
git -C .tools/vcpkg checkout --detach $vcpkgRevision
& ./.tools/vcpkg/bootstrap-vcpkg.bat -disableMetrics
$env:VCPKG_ROOT = (Resolve-Path .tools/vcpkg).Path
./scripts/Build-Windows.ps1
./artifacts/win-x64/ImageReducer.exe
```

The script publishes a self-contained Windows x64 build under `artifacts/win-x64/`. Keep the contents of that directory together when making a portable ZIP.

For managed development, open [ImageReducer.slnx](ImageReducer.slnx). The app looks for its worker next to the executable. Set `IMAGEREDUCER_WORKER` to the absolute path of the built worker before starting the IDE if you want to run from its build directory. The desktop app stores settings, profiles, and recovery data under `%LOCALAPPDATA%/ImageReducer`.

### Package a Windows release

From the repository root, reuse the Release worker built above to create a Velopack installer and update feed for a version:

```powershell
$version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version
./scripts/Build-Installer.ps1 -Version $version -SkipNativeBuild
```

The output is in `artifacts/velopack/<version>/`. Tag the source commit as `v<version>` and attach the installer, portable ZIP, `releases.win-x64.json` and its referenced full `.nupkg` to the GitHub release. Verify the newest release and full update package before removing superseded releases. Keep their source tags so license notices still point to the matching source. Keep the package ID and channel stable and increment the version for each update. The notice in a published distribution points recipients to that tag. For a local build without a published tag, add `-LocalBuild` to keep the source link at the repository home page.

## Verify the build

Run these checks from the repository root after building the worker and desktop app.

```powershell
$env:IMAGEREDUCER_WORKER = (Resolve-Path artifacts/win-x64/ImageReducer.Worker.exe).Path
dotnet run -c Release --project tests/DecisionTests -- --worker
dotnet run -c Release --project tests/DecisionTests -- --worker --cpu-limit
dotnet run -c Release --project tests/DecisionTests -- --faults
dotnet run -c Release --project tests/FileSafety
```

The optional large-scan test creates 50,000 temporary files.

```powershell
dotnet run -c Release --project tests/DecisionTests -- --large
```

The [native regression suite](native/README.md#run-native-regression-tests) requires Python and Pillow. The [verification notes](docs/Verification.md) cover independent metadata checks with Exiv2 and ExifTool. The vcpkg feature `exiv2-prototype` enables an optional metadata audit in the worker.

```powershell
python -m pip install Pillow
python native/tests/worker_regression.py "$env:IMAGEREDUCER_WORKER"
```

## Project guide

- [Application specification](docs/Specification.md)
- [Architecture](docs/Architecture.md)
- [Build verification and operating limits](docs/Verification.md)
- [Third-party components](docs/ThirdParty.md)

## License

Image Reducer's own source code is licensed under the [Mozilla Public License 2.0](LICENSE). The bundled `NOTICE.txt` links to the [Image Reducer repository](https://github.com/attixray/image-reducer) and identifies the source tag for published releases. Bundled libraries retain their own [licenses and notices](docs/ThirdParty.md).
