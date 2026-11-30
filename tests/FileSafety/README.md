# Windows file safety checks

Run from the repository root.

```powershell
dotnet build tests/FileSafety/FileSafety.csproj --nologo
dotnet run --project tests/FileSafety/FileSafety.csproj
dotnet run --project tests/FileSafety/FileSafety.csproj -- --exercise-recycle-bin
```

The opt-in Shell test creates a disposable text file. It verifies a confirmed recycling result or an unchanged original after rejection. The output shows which path occurred. It uses the Windows temporary directory by default. Set `IMAGE_REDUCER_TEST_RECYCLE_DIRECTORY` to an existing writable scratch directory on another volume to test that volume. The test creates a uniquely named folder within it. A successful recycle can leave the small test file in that volume's Recycle Bin.

## Verified on Windows 10 22H2 x64

Build 19045.6456 passed 45 filesystem assertions, or 47 with the NTFS Shell fixture. The managed build finished with zero warnings and zero errors.

- Copy preserved file bytes, relative names and selected timestamps. An external source folder modification after Review kept its current last-modified time. The Unicode path fixture exceeded 260 characters.
- Changed sources were retained. Collision handling preserved an existing unrelated destination and selected the expected alternate names.
- Confirmed JPEG and XMP groups moved together. Newly added sidecars and competing images invalidated source removal. A locked companion kept both originals accessible even after the first original had been detached. Pruning removed only the affected empty source subfolder.
- An unchanged NTFS move preserved and verified a named data stream. The source stayed accessible when its named stream changed after Review or when an encoded move could not preserve that stream.
- See the same-path permanent replacement, verified NTFS recovery hard link, and interrupted journal fixtures for the individual filesystem states checked. Normal finalization and successful startup recovery retired their journals.
- On the tested C: volume, the current user had recycling disabled. The Shell rejected recycling and the original fixture stayed accessible with identical contents. The fixture used the existing Windows Shell configuration.

## Implementation and qualification limits

- A source removal requires the full SHA-256 fingerprint from Review, plus a fresh match before disposition. Destructive batch scans also capture named data stream names and full digests. Large copy-only files use bounded primary-stream fingerprints during Review. Unchanged transfers verify primary and named data stream contents during staging and publication. Privacy-filtered copies omit named streams. File-size results use primary data stream sizes.
- Permanent same-path replacement records the pending disposition durably, detaches the verified original by Windows file handle, and installs the staged replacement with a no-overwrite rename. The original path can briefly be absent between the two renames. The journal restores a verified original when that name is free and preserves recovery material when another file has claimed it. `ReplaceFileW` remains unqualified.
- Recycling uses a verified NTFS hard link while a read handle excludes writers through publication. When linking is unavailable, a verified `CopyFileExW` recovery copy preserves Windows file streams. The Shell operation also requires a per-item Recycle Bin item and a successful final abort check. A successful recycle and restore, the non-NTFS copy fallback, UNC paths, and Windows 11 still require direct qualification. The test process could not create its scratch directory on the separately configured FAT32 volume.
- Companion detection confirms unique named XMP and AAE associations and compares supported Live Photo identifiers when it can find them. The bounded identifier search treats unknown or ambiguous pairs as protected.
