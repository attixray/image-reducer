using System.Text.Json;

namespace ImageReducer.Batch.Files;

internal enum JournalPhase { Preparing, Verified, Published, PendingDisposition, Complete, Recovered, FinalizedFolders }

internal sealed record JournalMember(string SourcePath, FileSnapshot Source, string? DestinationPath, string? StagePath,
    FileSnapshot? Staged, string? RecoveryPath, FileSnapshot? Recovery, bool MayRemoveSource, bool SamePath, bool Published)
{
    public JournalDestination? ReplacedDestination { get; init; }
    public bool DirectStage { get; init; }
}

internal sealed record JournalDestination(FileSnapshot Previous, string BackupPath, FileSnapshot? Backup = null, bool Recycled = false,
    bool Detached = false);

internal sealed record JournalRecord(Guid Id, JournalPhase Phase, JournalMember[] Members, DirectorySnapshot[] FolderTimes);

internal sealed class FileJournal : IDisposable
{
    private readonly string path;
    private readonly FileStream lease;
    private FileIdentity? journalIdentity;

    internal FileJournal(string path)
    {
        this.path = FilePaths.Normalize(path);
        using var guard = FilePaths.GuardDirectory(Path.GetDirectoryName(this.path)!, create: true);
        lease = OpenLease(this.path);
    }

    internal void Append(JournalRecord entry) => journalIdentity = Append(path, entry, journalIdentity);

    internal void MarkFoldersFinalized() => Append(new JournalRecord(Guid.Empty, JournalPhase.FinalizedFolders, [], []));

    internal void Retire() => Retire(path, journalIdentity);

    public void Dispose() => lease.Dispose();

    private static FileIdentity? Append(string path, JournalRecord entry, FileIdentity? expected = null)
    {
        using var guard = FilePaths.GuardParent(path);
        if (FilePaths.Attributes(path) is not null) FilePaths.CheckRegular(path);
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.WriteThrough);
        var identity = FilePaths.ReadStamp(stream, path).Identity;
        if (expected is not null && identity != expected) throw new IOException("The run's recovery journal was replaced.");
        if (stream.Length > 0)
        {
            stream.Position = stream.Length - 1;
            if (stream.ReadByte() != (byte)'\n') stream.WriteByte((byte)'\n');
        }
        JsonSerializer.Serialize(stream, entry);
        stream.WriteByte((byte)'\n');
        stream.Flush(flushToDisk: true);
        return identity;
    }

    internal static async Task<IReadOnlyList<InventoryIssue>> RecoverAsync(string directory, CancellationToken ct)
    {
        if (!Directory.Exists(directory)) return [];
        using var guard = FilePaths.GuardDirectory(directory);
        var issues = new List<InventoryIssue>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.jsonl"))
        {
            ct.ThrowIfCancellationRequested();
            FileStream? lease = null;
            try { lease = OpenLease(path); }
            catch (Exception ex) when (FilePaths.Recoverable(ex)) { continue; }
            using (lease)
            {
                try { await RecoverJournalAsync(path, issues, ct).ConfigureAwait(false); }
                catch (Exception ex) when (FilePaths.Recoverable(ex) || ex is JsonException) { issues.Add(new InventoryIssue(path, ex.Message)); }
            }
        }
        return issues;
    }

    private static FileStream OpenLease(string path)
    {
        var lockPath = path + ".lock";
        if (FilePaths.Attributes(lockPath) is not null) FilePaths.CheckRegular(lockPath);
        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
    }

    private static async Task RecoverJournalAsync(string path, List<InventoryIssue> issues, CancellationToken ct)
    {
        FilePaths.CheckRegular(path);
        var latest = new Dictionary<Guid, JournalRecord>();
        FileIdentity? journalIdentity;
        await using (var journal = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var reader = new StreamReader(journal))
        {
            journalIdentity = FilePaths.ReadStamp(journal, path).Identity;
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                try
                {
                    var entry = JsonSerializer.Deserialize<JournalRecord>(line);
                    if (entry is not null) latest[entry.Id] = entry;
                }
                catch (JsonException) { issues.Add(new InventoryIssue(path, "A partial journal record was ignored.")); }
            }
        }

        var folders = new Dictionary<string, DirectorySnapshot>(StringComparer.Ordinal);
        var recoveredEntries = new List<JournalRecord>();
        var foldersAlreadyFinalized = latest.Remove(Guid.Empty, out var marker) && marker.Phase == JournalPhase.FinalizedFolders;
        var unresolved = false;
        foreach (var entry in latest.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Phase == JournalPhase.Recovered) continue;
            var before = issues.Count;
            if (!foldersAlreadyFinalized)
                foreach (var folder in entry.FolderTimes) folders.TryAdd(folder.Path, folder);
            foreach (var member in entry.Members)
            {
                try
                {
                    if (entry.Phase != JournalPhase.Complete && member.MayRemoveSource && entry.Phase >= JournalPhase.PendingDisposition)
                    {
                        var restore = await RestoreOriginalAsync(entry.Id, member).ConfigureAwait(false);
                        if (restore is not null) issues.Add(new InventoryIssue(member.SourcePath, restore));
                    }
                    if (entry.Phase != JournalPhase.Complete && entry.Phase >= JournalPhase.Verified && member.ReplacedDestination is not null)
                    {
                        var restore = await RestoreDestinationAsync(entry.Id, member).ConfigureAwait(false);
                        if (restore is not null) issues.Add(new InventoryIssue(member.DestinationPath!, restore));
                    }
                    await CleanupStageAsync(entry.Id, member).ConfigureAwait(false);
                    if (entry.Phase == JournalPhase.Complete || issues.Count == before)
                    {
                        await CleanupOwnedAsync(entry.Id, member.RecoveryPath, member.Recovery, "original").ConfigureAwait(false);
                        await CleanupDestinationAsync(entry.Id, member).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (FilePaths.Recoverable(ex)) { issues.Add(new InventoryIssue(member.SourcePath, ex.Message)); }
            }
            if (issues.Count == before) recoveredEntries.Add(entry);
            else unresolved = true;
        }
        RestoreFolders(folders.Values, issues);
        if (!unresolved) Retire(path, journalIdentity);
        else
        {
            foreach (var entry in recoveredEntries) Append(path, entry with { Phase = JournalPhase.Recovered }, journalIdentity);
            if (!foldersAlreadyFinalized) Append(path, new JournalRecord(Guid.Empty, JournalPhase.FinalizedFolders, [], []), journalIdentity);
        }
    }

    private static void Retire(string path, FileIdentity? identity)
    {
        using var guard = FilePaths.GuardParent(path);
        if (FilePaths.Attributes(path) is null) return;
        if (!OperatingSystem.IsWindows()) { FilePaths.CheckRegular(path); File.Delete(path); return; }
        using var file = FilePaths.OpenRead(path, allowDeleteByHandle: true);
        if (identity is null || FilePaths.ReadStamp(file, path).Identity != identity) throw new IOException("The run's journal could not be identified for cleanup.");
        FilePaths.DeleteHandle(file.SafeFileHandle);
    }

    internal static async Task<string?> RestoreOriginalAsync(Guid id, JournalMember member)
    {
        using var guard = FilePaths.GuardParent(member.SourcePath);
        if (member.RecoveryPath is null || member.Recovery is null || !IsOwned(id, member.RecoveryPath, "original"))
            return "The recovery journal has no verified original for this source.";
        var recoveryParent = Path.GetDirectoryName(member.RecoveryPath)!;
        using var recoveryGuard = FilePaths.GuardDirectory(recoveryParent);
        if (!FilePaths.SamePath(Path.GetDirectoryName(member.SourcePath)!, recoveryParent) &&
            (member.SamePath || member.DestinationPath is null || member.Source.Identity is not { } sourceId ||
             !FilePaths.SamePath(Path.GetDirectoryName(member.DestinationPath)!, recoveryParent) ||
             FilePaths.ReadDirectory(recoveryParent, "", false).Identity?.Volume != sourceId.Volume))
            return "The recovery path is not beside the original or its same-volume destination.";
        var sourceExists = FilePaths.Attributes(member.SourcePath) is not null;
        if (sourceExists)
        {
            var current = await FileSnapshot.CaptureAsync(member.SourcePath, CancellationToken.None).ConfigureAwait(false);
            if (member.Source.SameContent(current) &&
                (member.Source.Identity is null || member.Source.Identity == current.Identity
                || member.Recovery.Identity == current.Identity)) return null;
            if (member.SamePath && member.Staged is { } staged && ProvenFile(staged, current))
            {
                // The approved replacement is usable. Preserve the recoverable original until the user can review both.
                return $"The verified replacement occupies the original path. The original remains at {member.RecoveryPath}";
            }
            return $"A different file occupies the source path. The original remains at {member.RecoveryPath}";
        }
        if (FilePaths.Attributes(member.RecoveryPath) is null) return "The original and its recovery copy are missing.";
        await CommitRenameAsync(member.RecoveryPath, member.SourcePath, member.Recovery).ConfigureAwait(false);
        return null;
    }

    internal static async Task<FileSnapshot> CommitRenameAsync(string from, string to, FileSnapshot approved, bool reuseVerifiedStamp = false)
    {
        using var fromParent = FilePaths.GuardParent(from);
        using var toParent = FilePaths.GuardParent(to);
        if (OperatingSystem.IsWindows())
        {
            using var file = FilePaths.OpenRead(from, allowDeleteByHandle: true);
            if (approved.Sha256 is null || reuseVerifiedStamp && approved.HasStableStamp)
            {
                if (!approved.HasStableStamp || !approved.MatchesStamp(FilePaths.ReadStamp(file, from)))
                    throw new IOException("The staged file changed before publication.");
            }
            else
            {
                var current = await FileSnapshot.CaptureAsync(file, from, true, CancellationToken.None, fingerprint: false).ConfigureAwait(false);
                if (!ProvenFile(approved, current)) throw new IOException("The staged file changed after verification.");
            }
            FilePaths.RenameHandle(file.SafeFileHandle, to);
            return FilePaths.ReadStamp(file, to);
        }
        var snapshot = await FileSnapshot.CaptureAsync(from, CancellationToken.None).ConfigureAwait(false);
        if (!ProvenFile(approved, snapshot)) throw new IOException("The staged file changed after verification.");
        File.Move(from, to, overwrite: false);
        return snapshot;
    }

    internal static async Task<string?> RestoreDestinationAsync(Guid id, JournalMember member)
    {
        var target = member.DestinationPath!;
        var previous = member.ReplacedDestination!;
        using var guard = FilePaths.GuardParent(target);
        if (previous.Backup is null || !IsOwned(id, previous.BackupPath, "destination") ||
            !FilePaths.SamePath(Path.GetDirectoryName(target)!, Path.GetDirectoryName(previous.BackupPath)!))
            return "The recovery journal has no verified backup for this destination.";
        if (FilePaths.Attributes(target) is not null)
        {
            var current = await FileSnapshot.CaptureAsync(target, CancellationToken.None).ConfigureAwait(false);
            if (ProvenFile(previous.Previous, current) || ProvenFile(previous.Backup, current) ||
                (previous.Recycled || previous.Detached) && member.Staged is { } staged && ProvenFile(staged, current)) return null;
            return $"A different file occupies the destination. The old destination remains at {previous.BackupPath}.";
        }
        if (FilePaths.Attributes(previous.BackupPath) is null) return "The old destination and its recovery backup are missing.";
        await CommitRenameAsync(previous.BackupPath, target, previous.Backup).ConfigureAwait(false);
        return null;
    }

    internal static Task CleanupDestinationAsync(Guid id, JournalMember member) => member.ReplacedDestination is { } previous
        ? CleanupOwnedAsync(id, previous.BackupPath, previous.Backup, "destination") : Task.CompletedTask;

    internal static bool ProvenFile(FileSnapshot approved, FileSnapshot current) => approved.SameContent(current)
        && (approved.Identity is null || approved.Identity == current.Identity);

    internal static Task CleanupStageAsync(Guid id, JournalMember member) => member.DirectStage
        ? CleanupVerifiedAsync(member.StagePath, member.Staged,
            member.StagePath is { } stage && member.DestinationPath is { } target && CodecTempFiles.IsStageName(Path.GetFileName(stage.AsSpan())) &&
            FilePaths.SamePath(Path.GetDirectoryName(stage)!, Path.GetDirectoryName(target)!))
        : CleanupOwnedAsync(id, member.StagePath, member.Staged, "stage");

    internal static Task CleanupOwnedAsync(Guid id, string? path, FileSnapshot? approved, string category) =>
        CleanupVerifiedAsync(path, approved, path is not null && IsOwned(id, path, category));

    private static async Task CleanupVerifiedAsync(string? path, FileSnapshot? approved, bool owned)
    {
        if (path is null || FilePaths.Attributes(path) is null) return;
        if (approved is null || !owned) throw new IOException($"A temporary path requires manual review: {path}");
        using var guard = FilePaths.GuardParent(path);
        if (OperatingSystem.IsWindows())
        {
            using var file = FilePaths.OpenRead(path, allowDeleteByHandle: true);
            var current = await FileSnapshot.CaptureAsync(file, path, approved.Sha256 is not null, CancellationToken.None).ConfigureAwait(false);
            if (!AcceptOwned(approved, current)) throw new IOException($"A temporary path was replaced or modified: {path}");
            FilePaths.DeleteHandle(file.SafeFileHandle);
        }
        else
        {
            var current = await FileSnapshot.CaptureAsync(path, CancellationToken.None).ConfigureAwait(false);
            if (!AcceptOwned(approved, current)) throw new IOException($"A temporary path was replaced or modified: {path}");
            File.Delete(path);
        }
    }

    private static bool AcceptOwned(FileSnapshot approved, FileSnapshot actual) => approved.Sha256 is not null
        ? ProvenFile(approved, actual) : approved.Identity is not null && approved.Identity == actual.Identity;

    internal static string NewOwnedPath(string folder, Guid id, int index, string category) =>
        Path.Combine(folder, $".image-reducer-{id:N}-{index}.{category}");

    private static bool IsOwned(Guid id, string path, string category) =>
        Path.GetFileName(path).StartsWith($".image-reducer-{id:N}-", StringComparison.Ordinal) && Path.GetExtension(path) == "." + category;

    internal static void RestoreFolders(IEnumerable<DirectorySnapshot> snapshots, List<InventoryIssue> issues)
    {
        foreach (var folder in snapshots.OrderByDescending(x => x.Path.Count(x => x == Path.DirectorySeparatorChar)).ThenByDescending(x => x.Path.Length))
        {
            try
            {
                if (!Directory.Exists(folder.Path)) continue;
                using var guard = FilePaths.GuardDirectory(folder.Path);
                var current = FilePaths.ReadDirectory(folder.Path, folder.RelativePath, folder.IsSelectedRoot);
                if (folder.Identity is not null && current.Identity != folder.Identity)
                {
                    issues.Add(new InventoryIssue(folder.Path, "Directory identity changed, so its times were preserved as found."));
                    continue;
                }
                FilePaths.SetTimes(folder.Path, folder.Times, directory: true, note => issues.Add(new InventoryIssue(folder.Path, note)));
            }
            catch (Exception ex) when (FilePaths.Recoverable(ex)) { issues.Add(new InventoryIssue(folder.Path, ex.Message)); }
        }
    }
}
