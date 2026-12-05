using System.Buffers;
using System.Security.Cryptography;

using System.Collections.Concurrent;

namespace ImageReducer.Batch.Files;

public sealed class SafeFilePublisher : IAsyncDisposable
{
    private readonly InventorySnapshot inventory;
    private readonly string journalPath;
    private readonly bool preserveFileTimes;
    private readonly bool preserveFolderTimes;
    private readonly DestinationRecycler destinationRecycler;
    private readonly Dictionary<string, InventoryItem> approvedItems;
    private readonly ConcurrentDictionary<FileIdentity, byte> sourceIdentities = new();
    private readonly Dictionary<string, InventoryItem[]> groups;
    private readonly Dictionary<string, DirectorySnapshot> sourceFolders;
    private readonly Dictionary<string, DirectorySnapshot> sourceRelativeFolders;
    private readonly Dictionary<string, DirectorySnapshot> touched = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DirectorySnapshot> codecParents = new(StringComparer.Ordinal);
    private readonly HashSet<string> pruneCandidates = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1);
    private FileJournal? journal;
    private bool hasPendingRecovery;
    private bool disposed;

    public SafeFilePublisher(InventorySnapshot inventory, string journalPath, bool preserveFileTimes = true, bool preserveFolderTimes = true)
        : this(inventory, journalPath, preserveFileTimes, preserveFolderTimes, DestinationRecycler.WindowsShell) { }

    internal SafeFilePublisher(InventorySnapshot inventory, string journalPath, bool preserveFileTimes, bool preserveFolderTimes,
        DestinationRecycler destinationRecycler)
    {
        this.inventory = inventory;
        this.journalPath = FilePaths.Normalize(journalPath);
        this.preserveFileTimes = preserveFileTimes;
        this.preserveFolderTimes = preserveFolderTimes;
        this.destinationRecycler = destinationRecycler;
        approvedItems = inventory.Items.ToDictionary(x => x.FilePath, StringComparer.Ordinal);
        foreach (var identity in inventory.Items.Select(i => i.Snapshot?.Identity).OfType<FileIdentity>())
            sourceIdentities.TryAdd(identity, 0);
        groups = inventory.Items.Where(x => x.GroupId is not null).GroupBy(x => x.GroupId!, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.ToArray(), StringComparer.Ordinal);
        sourceFolders = inventory.Directories.DistinctBy(x => x.Path).ToDictionary(x => x.Path, StringComparer.Ordinal);
        sourceRelativeFolders = inventory.Directories.GroupBy(x => x.RelativePath, StringComparer.Ordinal).Where(x => x.Count() == 1)
            .ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
    }

    internal async Task RegisterAsync(InventorySnapshot part, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var item in part.Items)
            {
                approvedItems.Add(item.FilePath, item);
                if (item.Snapshot?.Identity is { } identity) sourceIdentities.TryAdd(identity, 0);
            }
            foreach (var group in part.Items.Where(x => x.GroupId is not null).GroupBy(x => x.GroupId!, StringComparer.Ordinal))
                groups.Add(group.Key, group.ToArray());
            foreach (var directory in part.Directories) sourceFolders.TryAdd(directory.Path, directory);
            foreach (var group in part.Directories.GroupBy(x => x.RelativePath, StringComparer.Ordinal).Where(x => x.Count() == 1))
                sourceRelativeFolders.Add(group.Key, group.First());
        }
        finally { gate.Release(); }
    }

    internal DestinationCollision ProtectApprovedSource(DestinationCollision collision) =>
        collision.Existing?.Identity is { } identity && sourceIdentities.ContainsKey(identity)
            ? collision with { OverwriteUnavailable = "The destination shares a file identity with an approved source." }
            : collision;

    public static Task<IReadOnlyList<InventoryIssue>> RecoverAsync(string journalDirectory, CancellationToken ct = default) =>
        FileJournal.RecoverAsync(FilePaths.Normalize(journalDirectory), ct);

    internal async Task<CodecTempFiles> PrepareCodecFilesAsync(InventoryItem item, string outputName, int slots,
        Action<InventoryIssue> reportIssue, CancellationToken ct)
    {
        var target = FileInventory.ResolveDestination(inventory, item, outputName);
        var parent = Path.GetDirectoryName(target)!;
        if (!codecParents.TryGetValue(parent, out var expected))
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!codecParents.TryGetValue(parent, out expected))
                {
                    var folderTimes = new Dictionary<string, DirectorySnapshot>(StringComparer.Ordinal);
                    if (inventory.OutputRoot is not null) RecordDestinationFolders(parent, folderTimes);
                    using var setup = FilePaths.GuardDirectory(parent, create: inventory.OutputRoot is not null);
                    if (inventory.OutputRoot is null)
                    {
                        CheckScannedParent(item.FilePath);
                        RecordSourceFolder(item.FilePath, folderTimes);
                    }
                    else RecordNewDestinationFolders(parent, folderTimes);
                    if (preserveFolderTimes && folderTimes.Count != 0)
                    {
                        journal ??= new FileJournal(journalPath);
                        journal.Append(new JournalRecord(Guid.NewGuid(), JournalPhase.Complete, [], folderTimes.Values.ToArray()));
                    }
                    expected = FilePaths.ReadDirectory(parent, "", false);
                    codecParents[parent] = expected;
                }
            }
            finally { gate.Release(); }
        }
        var guard = FilePaths.GuardDirectory(parent);
        try
        {
            if (FilePaths.ReadDirectory(parent, "", false).Identity != expected.Identity)
                throw new IOException("The output folder changed during the run.");
            return new CodecTempFiles(parent, guard, slots, reportIssue);
        }
        catch { guard.Dispose(); throw; }
    }

    public async Task<PublicationResult> PublishAsync(PublicationRequest request, CancellationToken ct = default) =>
        (await PublishGroupAsync([request], ct).ConfigureAwait(false))[0];

    public Task<IReadOnlyList<PublicationResult>> PublishGroupAsync(IReadOnlyList<PublicationRequest> requests, CancellationToken ct = default,
        Func<DestinationCollision, CancellationToken, Task<bool>>? approveReplacement = null) =>
        PublishWithCollisionApprovalAsync(requests, ct, approveReplacement is null ? null : async (collision, token) =>
            !collision.RequiresPermanentOverwrite && await approveReplacement(collision, token).ConfigureAwait(false) ? DestinationReplacement.Recycle : null);

    internal async Task<IReadOnlyList<PublicationResult>> PublishWithCollisionApprovalAsync(IReadOnlyList<PublicationRequest> requests,
        CancellationToken ct, Func<DestinationCollision, CancellationToken, Task<DestinationReplacement?>>? approveReplacement)
    {
        while (true)
        {
            try { return await PublishAttemptAsync(requests, approveReplacement is not null, ct).ConfigureAwait(false); }
            catch (DestinationApprovalRequired pending)
            {
                // The attempt has unwound its staging and released the publication gate before asking.
                var collision = pending.Collision;
                var replacement = await approveReplacement!(collision, ct).ConfigureAwait(false);
                if (!collision.CanOverwrite || replacement != collision.Replacement)
                    return requests.Select(x => new PublicationResult(x.Item, PublicationStatus.Skipped, null, CollisionSkipped(collision))).ToArray();
                requests = requests.Select(x => x.Item.FilePath == collision.SourcePath
                    ? x with { ApprovedDestination = new(collision.Existing!, collision.Replacement) } : x).ToArray();
            }
        }
    }

    private async Task<IReadOnlyList<PublicationResult>> PublishAttemptAsync(IReadOnlyList<PublicationRequest> requests, bool canAsk,
        CancellationToken ct)
    {
        if (requests.Count == 0) return [];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        var work = new List<Member>(requests.Count);
        var lockedDirectories = new List<IDisposable>();
        var folderTimes = new Dictionary<string, DirectorySnapshot>(StringComparer.Ordinal);
        var id = Guid.NewGuid();
        var phase = JournalPhase.Preparing;
        var checkpointed = false;
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ValidateGroup(requests);
            var targets = new List<string>(requests.Count);
            foreach (var request in requests)
            {
                ct.ThrowIfCancellationRequested();
                var member = await ConfirmMemberAsync(request, lockedDirectories, ct).ConfigureAwait(false);
                if (member.Target is not null && targets.Any(path => FilePaths.SamePath(path, member.Target)))
                    throw new IOException("Two approved group members claim the same final path.");
                if (member.Target is not null) targets.Add(member.Target);
                work.Add(member);
            }

            ConfirmCompanionsUnchanged(work);
            foreach (var member in work)
                if (member.Disposition == SourceDisposition.Recycle && member.Request.Mode is PublicationMode.MoveOriginal or PublicationMode.EncodedMove &&
                    WindowsRecycle.UnavailableReason(member.SourcePath) is { } reason)
                    throw new PublicationSkippedException(reason);
            await ApproveConflictsAsync().ConfigureAwait(false);
            journal ??= new FileJournal(journalPath);
            for (var index = 0; index < work.Count; index++)
            {
                var member = work[index];
                if (inventory.OutputRoot is null && member.Target is not null) RecordSourceFolder(member.SourcePath, folderTimes);
                if (member.Request.Mode == PublicationMode.RenameOriginal) continue;
                if (member.Target is not null)
                {
                    var destinationParent = Path.GetDirectoryName(member.Target)!;
                    RecordDestinationFolders(destinationParent, folderTimes);
                    if (member.Request.DirectStage)
                    {
                        member.Stage = member.InputPath;
                        member.StageSnapshot = member.InputMatches;
                    }
                    else member.Stage = FileJournal.NewOwnedPath(destinationParent, id, index, "stage");
                }
                if (member.Disposition != SourceDisposition.Keep)
                {
                    member.Recovery = FileJournal.NewOwnedPath(Path.GetDirectoryName(member.SourcePath)!, id, index, "original");
                    if (member.Disposition == SourceDisposition.DeletePermanently) member.RecoverySnapshot = member.Source;
                }
            }
            Checkpoint(JournalPhase.Preparing);

            for (var index = 0; index < work.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var member = work[index];
                if (member.Stage is not null && member.Target is not null)
                {
                    var destinationParent = Path.GetDirectoryName(member.Target)!;
                    lockedDirectories.Add(FilePaths.GuardDirectory(destinationParent, create: inventory.OutputRoot is not null));
                    RecordNewDestinationFolders(destinationParent, folderTimes);
                    if (inventory.OutputRoot is not null && member.Recovery is not null && member.Source.Identity is { } sourceId &&
                        FilePaths.ReadDirectory(destinationParent, "", false).Identity?.Volume == sourceId.Volume)
                    {
                        // A rollback rename or hard link must remain on the source volume.
                        member.Recovery = FileJournal.NewOwnedPath(destinationParent, id, index, "original");
                        Checkpoint(JournalPhase.Preparing);
                    }
                    if (member.Request.DirectStage)
                        await ConfirmDirectStageAsync(member, ct).ConfigureAwait(false);
                    else await StageAsync(member, () => Checkpoint(JournalPhase.Preparing), ct).ConfigureAwait(false);
                }
            }

            // An output may have arrived while the new files were being staged.
            await ApproveConflictsAsync().ConfigureAwait(false);
            foreach (var member in work)
            {
                ct.ThrowIfCancellationRequested();
                if (member.Disposition == SourceDisposition.Recycle)
                {
                    if (RecordSourceFolder(member.SourcePath, folderTimes)) Checkpoint(JournalPhase.Preparing);
                    member.RecoveryReadGuard = await BackUpAsync(member.SourcePath, member.Source, member.OriginalTimes, member.Recovery!, snapshot =>
                    {
                        member.RecoverySnapshot = snapshot;
                        Checkpoint(JournalPhase.Preparing);
                    }, member.Notes.Add, ct).ConfigureAwait(false);
                }
                if (member.ReplacedDestination is not { } previous) continue;
                if (member.Request.Mode == PublicationMode.RenameOriginal)
                {
                    // A crash after the rename must be able to identify the original at its new name.
                    await using var source = FilePaths.OpenRead(member.SourcePath);
                    var verified = await FileSnapshot.CaptureAsync(source, member.SourcePath, true, ct).ConfigureAwait(false);
                    if (!member.Source.Matches(verified)) throw ChangedSource();
                    member.StageSnapshot = verified;
                }
                if (member.Request.ApprovedDestination!.Replacement == DestinationReplacement.PermanentlyDelete)
                {
                    // This exact file becomes the backup when its directory entry is detached by handle.
                    member.ReplacedDestination = previous with { Backup = previous.Previous };
                    continue;
                }
                member.DestinationReadGuard = await BackUpAsync(member.Target!, previous.Previous, previous.Previous.Times, previous.BackupPath, snapshot =>
                {
                    member.ReplacedDestination = previous with { Backup = snapshot };
                    Checkpoint(JournalPhase.Preparing);
                }, member.Notes.Add, ct).ConfigureAwait(false);
            }

            Checkpoint(JournalPhase.Verified);
            ConfirmCompanionsUnchanged(work);
            foreach (var member in work) await ConfirmSourceUnchangedAsync(member, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            // Cancellation stops here. Once final names change, finish or reconcile the journal before returning.
            foreach (var member in work.Where(x => x.ReplacedDestination is not null))
            {
                var previous = member.ReplacedDestination!;
                if (member.Request.ApprovedDestination!.Replacement == DestinationReplacement.PermanentlyDelete)
                {
                    if (destinationRecycler.Availability(member.Target!) != RecycleAvailability.Disabled)
                        throw new IOException("The destination's Recycle Bin setting changed before permanent overwrite.");
                    using var target = FilePaths.OpenRead(member.Target!, allowDeleteByHandle: true);
                    var current = await FileSnapshot.CaptureAsync(target, member.Target!, true, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (!previous.Previous.Matches(current))
                        throw new IOException("The existing destination changed after overwrite approval.");
                    FilePaths.RenameHandle(target.SafeFileHandle, previous.BackupPath);
                    member.ReplacedDestination = previous with { Detached = true };
                }
                else
                {
                    var recycled = await destinationRecycler.SendAsync(member.Target!, previous.Previous).ConfigureAwait(false);
                    if (!recycled.Confirmed || FilePaths.Attributes(member.Target!) is not null)
                        throw new IOException(recycled.Reason ?? "The Recycle Bin could not confirm removal of the existing destination.");
                    member.ReplacedDestination = previous with { Recycled = true };
                }
                Checkpoint(JournalPhase.Verified);
            }
            foreach (var member in work.Where(x => x.Target is not null && !x.SamePath))
            {
                if (member.Request.Mode == PublicationMode.RenameOriginal)
                {
                    var installed = await FileJournal.CommitRenameAsync(member.SourcePath, member.Target!, member.Source, reuseVerifiedStamp: true)
                        .ConfigureAwait(false);
                    member.StageSnapshot ??= installed;
                    member.Published = true;
                    if (preserveFileTimes) FilePaths.SetVerifiedFileTimes(member.Target!, installed, member.OriginalTimes, member.Notes.Add);
                }
                else await PublishStageAsync(member).ConfigureAwait(false);
                Checkpoint(JournalPhase.Published);
            }

            if (work.Any(x => x.Disposition != SourceDisposition.Keep))
            {
                Checkpoint(JournalPhase.PendingDisposition);
                foreach (var member in work.Where(x => x.Disposition != SourceDisposition.Keep))
                {
                    if (!OperatingSystem.IsWindows()) throw new IOException("Source disposition requires verified Windows filesystem support.");
                    ConfirmCompanionsUnchanged(work);
                    if (member.Disposition == SourceDisposition.Recycle)
                    {
                        await ConfirmSourceUnchangedAsync(member, CancellationToken.None).ConfigureAwait(false);
                        var recycled = await WindowsRecycle.SendAsync(member.SourcePath, member.Source).ConfigureAwait(false);
                        if (!recycled.Confirmed || FilePaths.Attributes(member.SourcePath) is not null)
                            throw new IOException(recycled.Reason ?? "The Recycle Bin could not confirm removal of the source.");
                        member.RecycledBytes = member.Source.Bytes;
                    }
                    else
                    {
                        // Detaching the verified original by handle avoids overwriting a third party that claims the final name.
                        // Journal recovery can restore this exact file after interruption between detach and no-overwrite install.
                        if (RecordSourceFolder(member.SourcePath, folderTimes)) Checkpoint(JournalPhase.PendingDisposition);
                        using var source = FilePaths.OpenRead(member.SourcePath, allowDeleteByHandle: true);
                        var current = await FileSnapshot.CaptureAsync(source, member.SourcePath, true, CancellationToken.None)
                            .ConfigureAwait(false);
                        if (!member.Source.Matches(current)) throw ChangedSource();
                        if (member.Request.RequireDisabledSourceBin && WindowsRecycle.Availability(member.SourcePath) != RecycleAvailability.Disabled)
                            throw new IOException("The source drive’s Recycle Bin setting changed before removal.");
                        FilePaths.RenameHandle(source.SafeFileHandle, member.Recovery!);
                    }
                    member.DispositionConfirmed = true;
                    if (member.SamePath) await PublishStageAsync(member).ConfigureAwait(false);
                    Checkpoint(JournalPhase.PendingDisposition);
                }
                ConfirmCompanionsUnchanged(work);
            }

            Checkpoint(JournalPhase.Complete);
            foreach (var member in work)
            {
                if (member.DispositionConfirmed && !member.SamePath) MarkPrunable(member.SourcePath);
                try
                {
                    await FileJournal.CleanupOwnedAsync(id, member.Recovery, member.RecoverySnapshot, "original").ConfigureAwait(false);
                    await FileJournal.CleanupStageAsync(id, member.Record()).ConfigureAwait(false);
                    await FileJournal.CleanupDestinationAsync(id, member.Record()).ConfigureAwait(false);
                    member.DestinationBackupRemoved = member.ReplacedDestination is { Detached: true };
                }
                catch (Exception ex) when (FilePaths.Recoverable(ex))
                {
                    hasPendingRecovery = true;
                    member.Notes.Add($"A verified temporary file still needs cleanup: {ex.Message}");
                }
            }
            return work.Select(x => x.Result()).ToArray();
        }
        catch (Exception ex) when (FilePaths.Recoverable(ex) || ex is OperationCanceledException)
        {
            var cancellation = ex is OperationCanceledException && phase < JournalPhase.Published;
            foreach (var member in work)
            {
                if (checkpointed)
                {
                    try
                    {
                        var recovery = phase >= JournalPhase.PendingDisposition && member.Disposition != SourceDisposition.Keep
                            ? await FileJournal.RestoreOriginalAsync(id, member.Record()).ConfigureAwait(false) : null;
                        if (recovery is not null)
                        {
                            member.Notes.Add(recovery);
                            member.NeedsRecovery = true;
                        }
                        else
                        {
                            member.DispositionConfirmed = false;
                            await FileJournal.CleanupOwnedAsync(id, member.Recovery, member.RecoverySnapshot, "original").ConfigureAwait(false);
                        }
                        // A late conflict can retry publication with the same encoded file.
                        if (!member.Request.DirectStage || ex is not DestinationApprovalRequired)
                            await FileJournal.CleanupStageAsync(id, member.Record()).ConfigureAwait(false);
                        var destinationRecovery = phase >= JournalPhase.Verified && member.ReplacedDestination is not null
                            ? await FileJournal.RestoreDestinationAsync(id, member.Record()).ConfigureAwait(false) : null;
                        if (destinationRecovery is null) await FileJournal.CleanupDestinationAsync(id, member.Record()).ConfigureAwait(false);
                        else
                        {
                            member.Notes.Add(destinationRecovery);
                            member.NeedsRecovery = true;
                        }
                    }
                    catch (Exception recoveryError) when (FilePaths.Recoverable(recoveryError))
                    {
                        member.Notes.Add(recoveryError.Message);
                        member.NeedsRecovery = true;
                    }
                }
            }
            if (checkpointed && work.All(x => !x.NeedsRecovery))
            {
                try { Checkpoint(JournalPhase.Complete); }
                catch (Exception checkpointError) when (FilePaths.Recoverable(checkpointError))
                {
                    hasPendingRecovery = true;
                    foreach (var member in work)
                    {
                        member.Notes.Add($"Could not finalize the recovery record: {checkpointError.Message}");
                        member.NeedsRecovery = true;
                    }
                }
            }
            else if (checkpointed) hasPendingRecovery = true;
            if (cancellation) throw;
            if (ex is DestinationApprovalRequired && work.All(x => !x.NeedsRecovery)) throw;
            return requests.Select(x => work.FirstOrDefault(member => member.Request == x)?.Result(ex.Message, ex is PublicationSkippedException)
                ?? new PublicationResult(x.Item, PublicationStatus.Failed, null, ex.Message)).ToArray();
        }
        finally
        {
            foreach (var member in work)
            {
                member.RecoveryReadGuard?.Dispose();
                member.DestinationReadGuard?.Dispose();
            }
            for (var i = lockedDirectories.Count - 1; i >= 0; i--) lockedDirectories[i].Dispose();
            gate.Release();
        }

        async Task ApproveConflictsAsync()
        {
            for (var index = 0; index < work.Count; index++)
            {
                var member = work[index];
                if (member.SamePath || member.ReplacedDestination is not null || member.Target is not { } target || FilePaths.Attributes(target) is null) continue;
                var prior = member.Request.ApprovedDestination;
                if (prior is null && !canAsk) throw DestinationConflict();
                ct.ThrowIfCancellationRequested();
                var collision = await InspectCollisionAsync(member.SourcePath, member.Source, target, member.InputMatches.Bytes, ct).ConfigureAwait(false);
                if (prior is not null && (collision.Existing is not { } current || !prior.Existing.Matches(current)))
                    throw new IOException("The existing destination changed after overwrite approval.");
                if (prior is null) throw new DestinationApprovalRequired(collision);
                if (!collision.CanOverwrite) throw new PublicationSkippedException(CollisionSkipped(collision));
                if (prior.Replacement != collision.Replacement)
                {
                    if (canAsk) throw new DestinationApprovalRequired(collision);
                    throw new PublicationSkippedException("The destination's Recycle Bin setting changed after overwrite approval.");
                }
                member.ReplacedDestination = new(collision.Existing!, FileJournal.NewOwnedPath(Path.GetDirectoryName(target)!, id, index, "destination"));
            }
        }

        void Checkpoint(JournalPhase next)
        {
            journal!.Append(new JournalRecord(id, next, work.Select(x => x.Record()).ToArray(), preserveFolderTimes ? folderTimes.Values.ToArray() : []));
            phase = next;
            checkpointed = true;
        }
    }

    public async Task<FinalizeResult> FinalizeAsync(bool prune, bool preserveFolderTimes, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var issues = new List<InventoryIssue>();
            var removed = 0;
            if (prune)
            {
                foreach (var path in pruneCandidates.OrderByDescending(x => x.Length))
                {
                    try
                    {
                        if (!OperatingSystem.IsWindows() || !sourceFolders.TryGetValue(path, out var scanned) || scanned.IsSelectedRoot || scanned.Identity is null
                            || !Directory.Exists(path) || inventory.OutputRoot is { } output && (FilePaths.SamePath(path, output) || FilePaths.IsUnder(path, output))) continue;
                        using var guard = FilePaths.GuardParent(path);
                        var parent = Path.GetDirectoryName(path)!;
                        var before = sourceFolders.TryGetValue(parent, out var parentScan)
                            ? FilePaths.ReadDirectory(parent, parentScan.RelativePath, parentScan.IsSelectedRoot) : null;
                        if (FilePaths.TryRemoveScannedEmptyDirectory(path, scanned.Identity))
                        {
                            removed++;
                            if (before is not null) touched.TryAdd(parent, before);
                        }
                    }
                    catch (Exception ex) when (FilePaths.Recoverable(ex)) { issues.Add(new InventoryIssue(path, ex.Message)); }
                }
            }
            if (preserveFolderTimes && this.preserveFolderTimes) FileJournal.RestoreFolders(touched.Values, issues);
            if (journal is not null)
            {
                try
                {
                    journal.MarkFoldersFinalized();
                    if (!hasPendingRecovery)
                    {
                        journal.Retire();
                        journal.Dispose();
                        journal = null;
                    }
                }
                catch (Exception ex) when (FilePaths.Recoverable(ex)) { issues.Add(new InventoryIssue(journalPath, ex.Message)); }
            }
            return new FinalizeResult(removed, issues);
        }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            journal?.Dispose();
        }
        finally { gate.Release(); }
    }

    private async Task<Member> ConfirmMemberAsync(PublicationRequest request, List<IDisposable> locks, CancellationToken ct)
    {
        var item = request.Item;
        if (!approvedItems.TryGetValue(item.FilePath, out var approved) || item != approved || item.Snapshot is null)
            throw new IOException("The source has no matching approved snapshot.");
        if (item.Kind == ImageKind.Uncertain) throw new IOException("The inventory classified the source as uncertain.");
        if (request.Disposition != SourceDisposition.Keep && item.Snapshot.Sha256 is null &&
            (!inventory.MetadataOnlyReview || !item.Snapshot.HasStableStamp))
            throw new IOException("Source removal requires a stable filesystem identity and change time or a verified content snapshot.");
        bool rename = request.Mode == PublicationMode.RenameOriginal;
        if (inventory.OutputRoot is null != (request.Mode is PublicationMode.InPlace or PublicationMode.RecycleOnly or PublicationMode.RenameOriginal))
            throw new IOException("The request does not match the approved output mode.");
        if (request.Mode is PublicationMode.CopyOriginal or PublicationMode.EncodedCopy && request.Disposition != SourceDisposition.Keep)
            throw new IOException("Copy mode must retain the source.");
        if (request.Mode == PublicationMode.RecycleOnly && (item.Kind != ImageKind.OtherFile || request.Disposition != SourceDisposition.Recycle))
            throw new IOException("Only a confirmed other file can be recycled without a replacement.");
        if (request.Mode == PublicationMode.InPlace && request.Disposition == SourceDisposition.Keep)
            throw new IOException("In-place replacement requires an explicit source disposition.");
        if (rename || (request.Mode is PublicationMode.CopyOriginal or PublicationMode.MoveOriginal && request.DestinationRelativePath != item.RelativePath))
        {
            if (!request.CorrectExtension || !item.IsExtensionCorrection(request.DestinationRelativePath) ||
                rename && request.Disposition != SourceDisposition.Keep)
                throw new IOException("Only an approved extension correction may change an unchanged file's name.");
        }
        if (item.Kind == ImageKind.Companion && item.GroupId is null && request.Disposition != SourceDisposition.Keep)
            throw new IOException("An unmatched companion must remain at its source path.");

        var encoded = request.Mode is PublicationMode.EncodedCopy or PublicationMode.EncodedMove or PublicationMode.InPlace;
        if (encoded && (!FileInventory.IsConvertible(item.Kind) || request.CandidatePath is null
            || request.CandidateSnapshot?.Sha256 is null || request.CandidateSnapshot.Bytes < 1))
            throw new IOException("A matching verified encoded candidate is required.");
        if (!encoded && (request.CandidatePath is not null || request.CandidateSnapshot is not null))
            throw new IOException("An unchanged transfer cannot use a candidate file.");

        locks.Add(FilePaths.GuardParent(item.FilePath));
        CheckScannedParent(item.FilePath);
        using var sourceFile = FilePaths.OpenRead(item.FilePath);
        var needsRecoveryDigest = request.Disposition != SourceDisposition.Keep && (encoded || request.Mode == PublicationMode.RecycleOnly) ||
            rename && !item.Snapshot.HasStableStamp;
        var source = await FileSnapshot.CaptureAsync(sourceFile, item.FilePath, needsRecoveryDigest || item.Snapshot.Sha256 is not null,
            ct, fingerprint: item.Snapshot.SampleSha256 is not null)
            .ConfigureAwait(false);
        if (!item.Snapshot.Matches(source) || (request.VerifiedSource is { } verified && !verified.MatchesStamp(source))) throw ChangedSource();
        var target = request.Mode == PublicationMode.RecycleOnly ? null : FileInventory.ResolveDestination(inventory, item, request.DestinationRelativePath);
        var samePath = target is not null && FilePaths.SamePath(target, item.FilePath);
        if (samePath && request.Mode != PublicationMode.InPlace) throw DestinationConflict();
        var candidate = encoded ? FilePaths.Normalize(request.CandidatePath!) : item.FilePath;
        var expected = encoded ? request.CandidateSnapshot! : source;
        if (encoded && (FilePaths.SamePath(candidate, item.FilePath) || source.Identity is not null && source.Identity == expected.Identity
            || target is not null && FilePaths.SamePath(candidate, target)))
            throw new IOException("An encoded candidate must have its own temporary identity and name.");
        if (request.DirectStage && (!encoded || target is null || !CodecTempFiles.IsStageName(Path.GetFileName(candidate.AsSpan())) ||
            !FilePaths.SamePath(Path.GetDirectoryName(candidate)!, Path.GetDirectoryName(target)!)))
            throw new IOException("A direct temporary output must be beside its approved destination.");
        return new Member(request, source, candidate, expected, target, samePath);
    }

    internal async Task<DestinationCollision> InspectCollisionAsync(string sourcePath, FileSnapshot source, string target,
        long? outputBytes, CancellationToken ct)
    {
        FileSnapshot? existing = null;
        string? reason = null;
        DestinationReplacement replacement = DestinationReplacement.Recycle;
        try
        {
            existing = await FileSnapshot.CaptureAsync(target, ct).ConfigureAwait(false);
            if (existing.Identity is { } identity && sourceIdentities.ContainsKey(identity))
                reason = "The destination shares a file identity with an approved source.";
            else
            {
                var availability = destinationRecycler.Availability(target);
                if (availability == RecycleAvailability.Disabled && OperatingSystem.IsWindows()) replacement = DestinationReplacement.PermanentlyDelete;
                else reason = WindowsRecycle.UnavailableReason(availability);
            }
        }
        catch (Exception error) when (FilePaths.Recoverable(error))
        {
            reason = "The existing destination could not be safely verified. " + error.Message;
        }
        return new(sourcePath, source, target, existing, outputBytes.GetValueOrDefault(), reason)
            { OutputSizePending = outputBytes is null, Replacement = replacement };
    }

    private void ValidateGroup(IReadOnlyList<PublicationRequest> requests)
    {
        var first = requests[0];
        var groupId = first.Item.GroupId;
        if (groupId is null)
        {
            if (requests.Count != 1) throw new IOException("The approved members do not form a companion group.");
            return;
        }
        if (requests.Count == 1 && first.AllowExplicitCompanionOmission && first.Mode is PublicationMode.CopyOriginal or PublicationMode.EncodedCopy
            && first.Item.Kind != ImageKind.Companion && first.Disposition == SourceDisposition.Keep) return;
        if (!groups.TryGetValue(groupId, out var registered) || requests.Count != registered.Length
            || requests.Select(x => x.Item.FilePath).Distinct(StringComparer.Ordinal).Count() != registered.Length
            || requests.Any(x => x.Item.GroupId != groupId || x.Item.CompanionStatus != CompanionStatus.Confirmed
                || x.Mode != first.Mode || x.Disposition != first.Disposition || x.AllowExplicitCompanionOmission)
            || first.Mode is not (PublicationMode.CopyOriginal or PublicationMode.MoveOriginal))
            throw new IOException("The complete confirmed companion group must be approved for an unchanged transfer.");
    }

    private static async Task ConfirmDirectStageAsync(Member member, CancellationToken ct)
    {
        var expected = member.StageSnapshot!;
        var current = await FileSnapshot.CaptureAsync(member.Stage!, ct, digest: !expected.HasStableStamp, fingerprint: false)
            .ConfigureAwait(false);
        if (expected.HasStableStamp ? !expected.MatchesStamp(current) : !FileJournal.ProvenFile(expected, current))
            throw new IOException("The encoded output changed before publication.");
    }

    private async Task StageAsync(Member member, Action checkpoint, CancellationToken ct)
    {
        using var inputGuard = FilePaths.GuardParent(member.InputPath);
        await using var input = FilePaths.OpenRead(member.InputPath);
        var current = FilePaths.ReadStamp(input, member.InputPath);
        if (!member.InputMatches.MatchesStamp(current))
            throw new IOException("The approved candidate or original changed before staging.");
        var path = member.Stage!;
        string? copiedDigest;
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 256 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough))
        {
            member.StageSnapshot = FilePaths.ReadStamp(output, path);
            checkpoint();
            bool verifyContent = member.Request.VerifyCopyContents || member.Request.Mode != PublicationMode.CopyOriginal ||
                member.ReplacedDestination is not null || !member.StageSnapshot.HasStableStamp;
            if (verifyContent)
                copiedDigest = await CopyWithDigestAsync(input, output, ct).ConfigureAwait(false);
            else
            {
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
                copiedDigest = null;
            }
            await output.FlushAsync(ct).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
        }
        if (member.InputMatches.Sha256 is { } expected && copiedDigest is not null && copiedDigest != expected)
            throw new IOException("The approved candidate or original changed during staging.");
        if (!current.MatchesStamp(FilePaths.ReadStamp(input, member.InputPath)))
            throw new IOException("The approved candidate or original changed during staging.");

        // The data flushed above is owned by this transaction. Apply timestamps before its verification read.
        if (preserveFileTimes)
        {
            FileSnapshot stamp;
            using (var stagedFile = FilePaths.OpenRead(path)) stamp = FilePaths.ReadStamp(stagedFile, path);
            if (member.StageSnapshot.Identity is { } identity && stamp.Identity != identity)
                throw new IOException("The staged file was replaced before restoring timestamps.");
            FilePaths.SetVerifiedFileTimes(path, stamp, member.OriginalTimes, member.Notes.Add);
        }
        var staged = await FileSnapshot.CaptureAsync(path, ct, digest: copiedDigest is not null, fingerprint: false)
            .ConfigureAwait(false);
        if (member.StageSnapshot.Identity is { } stagedIdentity && staged.Identity != stagedIdentity || staged.Bytes != current.Bytes ||
            staged.Sha256 != copiedDigest)
            throw new IOException("The staged file differs from the transferred file.");
        member.StageSnapshot = staged;
        if (member.Request.Mode == PublicationMode.MoveOriginal)
        {
            member.Source = member.Source with { Sha256 = copiedDigest };
            if (member.Disposition == SourceDisposition.DeletePermanently) member.RecoverySnapshot = member.Source;
        }
        checkpoint();
    }

    private static async Task<string> CopyWithDigestAsync(Stream input, Stream output, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            int read;
            while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
            {
                hash.AppendData(buffer.AsSpan(0, read));
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static async Task<FileStream?> BackUpAsync(string sourcePath, FileSnapshot expected, FileTimes times, string path,
        Action<FileSnapshot> checkpoint, Action<string> note, CancellationToken ct)
    {
        await using var source = FilePaths.OpenRead(sourcePath);
        var current = await FileSnapshot.CaptureAsync(source, sourcePath, true, ct).ConfigureAwait(false);
        if (!expected.Matches(current))
            throw new IOException($"The file changed before a recovery backup could be verified: {sourcePath}");
        if (current.Identity is not null && FilePaths.TryLinkRecoveryFile(sourcePath, path))
        {
            // Allow the Shell to remove the approved name while pinning the file against writes through any hard link.
            checkpoint(current);
            var pin = FilePaths.OpenRead(sourcePath, shareDelete: true);
            try
            {
                await using var backup = FilePaths.OpenRead(path);
                var linked = FilePaths.ReadStamp(backup, path);
                if (linked.Identity != current.Identity || FilePaths.ReadStamp(pin, sourcePath).Identity != current.Identity)
                    throw new IOException("The recovery hard link did not address the verified original.");
                return pin;
            }
            catch { pin.Dispose(); throw; }
        }
        FilePaths.CopyRecoveryFile(sourcePath, path, ct);
        await using (var backup = FilePaths.OpenRead(path))
            checkpoint(FilePaths.ReadStamp(backup, path));
        var recovered = await FileSnapshot.CaptureAsync(path, ct).ConfigureAwait(false);
        if (!current.SameContent(recovered))
            throw new IOException("The staged recovery file differs from the original.");
        FilePaths.SetVerifiedFileTimes(path, recovered, times, note);
        checkpoint(recovered);
        return null;
    }

    private async Task PublishStageAsync(Member member)
    {
        var installed = await FileJournal.CommitRenameAsync(member.Stage!, member.Target!, member.StageSnapshot!, reuseVerifiedStamp: true)
            .ConfigureAwait(false);
        var verifyReadback = !installed.HasStableStamp;
        var current = await FileSnapshot.CaptureAsync(member.Target!, CancellationToken.None,
            digest: verifyReadback, fingerprint: false).ConfigureAwait(false);
        if (verifyReadback ? !FileJournal.ProvenFile(member.StageSnapshot!, current) : !installed.MatchesStamp(current))
            throw new IOException("The published file differs from the staged file.");
        member.Published = true;
        if (preserveFileTimes) FilePaths.SetVerifiedFileTimes(member.Target!, current, member.OriginalTimes, member.Notes.Add);
    }

    private async Task ConfirmSourceUnchangedAsync(Member member, CancellationToken ct)
    {
        CheckScannedParent(member.SourcePath);
        var source = await FileSnapshot.CaptureAsync(member.SourcePath, ct,
            digest: member.Source.Sha256 is not null, fingerprint: member.Source.SampleSha256 is not null).ConfigureAwait(false);
        if (!member.Source.Matches(source)) throw ChangedSource();
    }

    private void CheckScannedParent(string path)
    {
        for (var current = Path.GetDirectoryName(path); current is not null; current = Path.GetDirectoryName(current))
        {
            if (!sourceFolders.TryGetValue(current, out var scanned) || scanned.Identity is null) continue;
            if (FilePaths.ReadDirectory(current, scanned.RelativePath, scanned.IsSelectedRoot).Identity != scanned.Identity)
                throw new IOException("A scanned source directory was replaced.");
        }
    }

    private bool RecordSourceFolder(string sourcePath, Dictionary<string, DirectorySnapshot> folderTimes)
    {
        var path = Path.GetDirectoryName(sourcePath)!;
        if (folderTimes.ContainsKey(path) || !sourceFolders.TryGetValue(path, out var snapshot)) return false;
        AddTouched(FilePaths.ReadDirectory(path, snapshot.RelativePath, snapshot.IsSelectedRoot), folderTimes);
        return true;
    }

    private static void ConfirmCompanionsUnchanged(List<Member> work)
    {
        foreach (var member in work)
        {
            if (member.Disposition == SourceDisposition.Keep && !member.Request.CorrectExtension) continue;
            var item = member.Request.Item;
            bool changed = item.Kind == ImageKind.Companion
                ? FileInventory.PossibleCompetingPrimaries(item, work.Select(x => x.Request.Item)).Any()
                : FileInventory.FindPossibleCompanions(item).Any(sibling =>
                    !work.Any(approved => FilePaths.SamePath(approved.SourcePath, sibling)));
            if (changed) throw new IOException("A possible companion association changed after review. The source was retained.");
            if (member.Request.CorrectExtension && !member.DispositionConfirmed && !member.Published && member.Target is { } target &&
                Directory.Exists(Path.GetDirectoryName(target)) && FileInventory.FindPossibleCompanions(item with { FilePath = target }).Any())
                throw new IOException("A companion already refers to the corrected name. The source was retained.");
        }
    }

    private void RecordDestinationFolders(string folder, Dictionary<string, DirectorySnapshot> folderTimes)
    {
        if (inventory.OutputRoot is null) return;
        for (var path = folder; path is not null; path = Path.GetDirectoryName(path))
        {
            if (touched.TryGetValue(path, out var previous))
            {
                folderTimes.TryAdd(path, previous);
                if (!FilePaths.IsUnder(path, inventory.OutputRoot) && !FilePaths.SamePath(path, inventory.OutputRoot)) break;
            }
            else if (Directory.Exists(path))
            {
                using var guard = FilePaths.GuardDirectory(path);
                AddTouched(FilePaths.ReadDirectory(path, Path.GetRelativePath(inventory.OutputRoot, path), false), folderTimes);
                if (!FilePaths.IsUnder(path, inventory.OutputRoot)) break;
            }
        }
    }

    private void RecordNewDestinationFolders(string folder, Dictionary<string, DirectorySnapshot> folderTimes)
    {
        if (inventory.OutputRoot is null) return;
        for (var path = folder; path is not null && (FilePaths.SamePath(path, inventory.OutputRoot) || FilePaths.IsUnder(path, inventory.OutputRoot)); path = Path.GetDirectoryName(path))
        {
            if (touched.TryGetValue(path, out var previous)) { folderTimes.TryAdd(path, previous); continue; }
            var relative = Path.GetRelativePath(inventory.OutputRoot, path);
            var created = FilePaths.ReadDirectory(path, relative, false);
            if (sourceRelativeFolders.TryGetValue(relative, out var scanned)) AddTouched(created with { Times = scanned.Times }, folderTimes);
        }
    }

    private void AddTouched(DirectorySnapshot snapshot, Dictionary<string, DirectorySnapshot> folderTimes)
    {
        touched.TryAdd(snapshot.Path, snapshot);
        folderTimes.TryAdd(snapshot.Path, touched[snapshot.Path]);
    }

    private void MarkPrunable(string sourcePath)
    {
        for (var folder = Path.GetDirectoryName(sourcePath); folder is not null && sourceFolders.TryGetValue(folder, out var snapshot) && !snapshot.IsSelectedRoot;
            folder = Path.GetDirectoryName(folder)) pruneCandidates.Add(folder);
    }

    private static IOException ChangedSource() => new("The source changed after review and was retained.");
    private static IOException DestinationConflict() => new("The destination exists or was claimed after review.");
    private sealed class PublicationSkippedException(string message) : IOException(message);
    private sealed class DestinationApprovalRequired(DestinationCollision collision) : IOException("Destination overwrite approval is required.")
    {
        internal DestinationCollision Collision { get; } = collision;
    }

    private static string CollisionSkipped(DestinationCollision collision) => collision.OverwriteUnavailable is { } reason
        ? $"Destination conflict skipped. {reason}" : "Destination conflict skipped. Existing file and source retained.";

    private sealed class Member(PublicationRequest request, FileSnapshot source, string inputPath, FileSnapshot inputMatches,
        string? target, bool samePath)
    {
        internal PublicationRequest Request { get; } = request;
        internal string SourcePath => Request.Item.FilePath;
        internal FileSnapshot Source { get; set; } = source;
        internal FileTimes OriginalTimes => Request.Item.Snapshot!.Times;
        internal SourceDisposition Disposition => Request.Disposition;
        internal string InputPath { get; } = inputPath;
        internal FileSnapshot InputMatches { get; } = inputMatches;
        internal string? Target { get; } = target;
        internal bool SamePath { get; } = samePath;
        internal string? Stage { get; set; }
        internal FileSnapshot? StageSnapshot { get; set; }
        internal string? Recovery { get; set; }
        internal FileSnapshot? RecoverySnapshot { get; set; }
        internal FileStream? RecoveryReadGuard { get; set; }
        internal JournalDestination? ReplacedDestination { get; set; }
        internal FileStream? DestinationReadGuard { get; set; }
        internal bool DispositionConfirmed { get; set; }
        internal bool Published { get; set; }
        internal bool NeedsRecovery { get; set; }
        internal long RecycledBytes { get; set; }
        internal bool DestinationBackupRemoved { get; set; }
        internal List<string> Notes { get; } = [];

        internal JournalMember Record() => new(SourcePath, Source, Target, Stage, StageSnapshot, Recovery, RecoverySnapshot,
            Disposition != SourceDisposition.Keep, SamePath, Published)
            { ReplacedDestination = ReplacedDestination, DirectStage = Request.DirectStage };

        internal PublicationResult Result(string? failure = null, bool skipped = false)
        {
            var sourceRetained = !DispositionConfirmed;
            var status = NeedsRecovery ? PublicationStatus.RecoveryRequired : skipped ? PublicationStatus.Skipped : Published
                ? (sourceRetained && (Disposition != SourceDisposition.Keep || Request.Mode is PublicationMode.MoveOriginal or PublicationMode.EncodedMove)
                    ? PublicationStatus.PublishedSourceRetained : PublicationStatus.Published)
                : DispositionConfirmed ? PublicationStatus.Recycled : PublicationStatus.Failed;
            var result = failure ?? (status == PublicationStatus.PublishedSourceRetained ? "Output published and source retained."
                : status == PublicationStatus.Recycled ? "Source moved to the Recycle Bin."
                : Request.Mode == PublicationMode.RenameOriginal ? "The verified original was renamed in place."
                : StageSnapshot?.Sha256 is null ? "Output published." : "Output published and verified.");
            if (Published && DispositionConfirmed && failure is null)
                result += Disposition == SourceDisposition.Recycle ? " The original was sent to the Recycle Bin."
                    : " The original was permanently removed from its source path.";
            var recycledDestination = Published && ReplacedDestination is { Recycled: true } previous ? previous.Previous.Bytes : 0;
            if (Published && ReplacedDestination is { Recycled: true }) result += " The previous destination was sent to the Recycle Bin.";
            var deletedDestination = Published && DestinationBackupRemoved ? ReplacedDestination!.Previous.Bytes : 0;
            if (Published && ReplacedDestination is { Detached: true })
                result += DestinationBackupRemoved
                    ? " The previous destination was permanently deleted."
                    : " The previous destination was set aside for recovery.";
            if (Notes.Count > 0) result += " " + string.Join(" ", Notes);
            return new PublicationResult(Request.Item, status, Published ? Target : null, result, Published ? StageSnapshot!.Bytes : 0,
                RecycledBytes, NeedsRecovery ? Recovery : null)
                { DestinationRecycledBytes = recycledDestination, DestinationDeletedBytes = deletedDestination };
        }
    }
}
