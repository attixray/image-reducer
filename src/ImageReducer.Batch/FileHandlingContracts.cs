namespace ImageReducer.Batch.Files;

public enum ImageKind { Jpeg, WebP, Jxl, OtherImage, OtherFile, Companion, Uncertain, Png, Heif, Avif }
public enum CompanionStatus { None, Confirmed, Ambiguous, Unmatched }
public enum PublicationMode { CopyOriginal, MoveOriginal, EncodedCopy, EncodedMove, InPlace, RecycleOnly, RenameOriginal }
public enum SourceDisposition { Keep, Recycle, DeletePermanently }
public enum PublicationStatus { Published, PublishedSourceRetained, Recycled, Skipped, Failed, RecoveryRequired }
public enum DestinationCollisionChoice { SkipThis, SkipAll, OverwriteThis, OverwriteAll, AbortConversion }
internal enum DestinationReplacement { Recycle, PermanentlyDelete }

public sealed record FileTimes(DateTime CreationUtc, DateTime ModifiedUtc, DateTime AccessUtc);
public sealed record FileIdentity(ulong Volume, ulong High, ulong Low);
public sealed partial record FileSnapshot(long Bytes, FileTimes Times, FileIdentity? Identity, long? ChangeTime, string? Sha256, string? SampleSha256 = null);
public sealed record DirectorySnapshot(string Path, string RelativePath, FileTimes Times, FileIdentity? Identity, bool IsSelectedRoot);
public sealed record InventoryIssue(string Path, string Reason);

public sealed record ListedSourceFile(string Path, string RelativePath, long Bytes, bool HasPreviewExtension)
{
    public ImageKind? ExtensionKind { get; init; }
}
public sealed record SourceListing(IReadOnlyList<ListedSourceFile> Files, IReadOnlyList<InventoryIssue> Issues);

public sealed record InventoryItem(
    string RelativePath, string FilePath, ImageKind Kind, FileSnapshot? Snapshot, string? Reason = null,
    string? GroupId = null, CompanionStatus CompanionStatus = CompanionStatus.None, bool IsSelected = true)
{
    internal long? UninspectedVideoBytes { get; init; }
    internal long Bytes => Snapshot?.Bytes ?? UninspectedVideoBytes ?? 0;
    internal string? CorrectExtensionName => GroupId is null ? FileInventory.CorrectExtension(Kind, RelativePath) : null;

    internal bool IsExtensionCorrection(string relative) => CorrectExtensionName is { } corrected &&
        (relative == corrected || relative == RelativePath + Path.GetExtension(corrected));
}

public sealed record InventorySnapshot(
    IReadOnlyList<string> Sources, string? OutputRoot, IReadOnlyList<InventoryItem> Items,
    IReadOnlyList<DirectorySnapshot> Directories, IReadOnlyList<InventoryIssue> Issues)
{
    internal bool MetadataOnlyReview { get; init; }
    internal IReadOnlyList<InventoryItem> UninspectedNameOwners { get; init; } = [];
}

public sealed record DestinationRequest(string FilePath, string RelativePath, bool IsUnchanged);
public sealed record DestinationReservation(string FilePath, string? RelativePath, string? Reason);
public sealed record DestinationCollision(string SourcePath, FileSnapshot Source, string DestinationPath,
    FileSnapshot? Existing, long OutputBytes, string? OverwriteUnavailable)
{
    public bool CanOverwrite => Existing is not null && OverwriteUnavailable is null;
    public bool OutputSizePending { get; internal init; }
    public bool RequiresPermanentOverwrite => Replacement == DestinationReplacement.PermanentlyDelete;
    internal DestinationReplacement Replacement { get; init; }
}

internal sealed record DestinationApproval(FileSnapshot Existing, DestinationReplacement Replacement);

public sealed record PublicationRequest(
    InventoryItem Item, string? CandidatePath, PublicationMode Mode, string DestinationRelativePath,
    SourceDisposition Disposition = SourceDisposition.Keep, FileSnapshot? CandidateSnapshot = null,
    bool AllowExplicitCompanionOmission = false, FileSnapshot? VerifiedSource = null)
{
    internal DestinationApproval? ApprovedDestination { get; init; }
    internal bool VerifyCopyContents { get; init; } = true;
    internal bool CorrectExtension { get; init; }
    internal bool RequireDisabledSourceBin { get; init; }
    internal bool DirectStage { get; init; }
}

public sealed record PublicationResult(
    InventoryItem Item, PublicationStatus Status, string? DestinationPath, string Reason,
    long OutputBytes = 0, long RecycledBytes = 0, string? RecoveryPath = null)
{
    public long DestinationRecycledBytes { get; init; }
    public long DestinationDeletedBytes { get; init; }
}

public sealed record FinalizeResult(int RemovedDirectories, IReadOnlyList<InventoryIssue> Issues);
