# Windows file safety checks

Run from the repository root.

```powershell
dotnet run -c Release --project tests/FileSafety
dotnet run -c Release --project tests/FileSafety -- --exercise-recycle-bin
```

The opt-in Shell test creates a disposable text file and checks for confirmed recycling or an unchanged original after rejection. It uses the Windows temporary directory by default. Set `IMAGE_REDUCER_TEST_RECYCLE_DIRECTORY` to an existing writable scratch directory to exercise another volume. A successful recycle can leave the disposable file in that volume’s Recycle Bin.

## What the tests cover

- Unchanged copies, relative paths and selected timestamps, including an independently updated folder timestamp.
- Changed or locked sources, destination collisions, unrelated destination preservation and source-name protection.
- Confirmed and ambiguous companion groups, late sidecars and pruning of affected empty source directories.
- In-place renames, same-path replacement, verified NTFS recovery hard links and journal recovery. Direct destination staging is covered by the managed worker integration suite.
- Intentional omission of `Zone.Identifier` and other named data streams in new outputs, including recovery from a legacy journal record.
- Unicode and long paths. The optional Shell test separately checks the recycle adapter’s confirmation or source-retention behavior.

The same-path permanent replacement records disposition in the journal and detaches the verified original by handle before publishing the replacement with a no-overwrite rename. With recycling, the original is protected by a verified NTFS hard link under a read guard when possible, or by a verified recovery copy otherwise. File identity and primary content govern recovery and verification. The local Windows 10 Shell test exercised rejection with recycling disabled. A successful recycle and restore and the non-NTFS recovery fallback require separate qualification. See [publication and recovery](../../docs/Architecture.md#publication-and-recovery).
