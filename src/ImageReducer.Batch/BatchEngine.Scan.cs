using System.Text.Json;
using ImageReducer.Batch.Files;

namespace ImageReducer.Batch;

public sealed partial class BatchEngine
{
    private readonly string _journalFolder;
    private readonly DestinationRecycler _destinationRecycler;

    public BatchEngine() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ImageReducer", "Recovery")) { }
    public BatchEngine(string journalFolder) : this(journalFolder, DestinationRecycler.WindowsShell) { }
    internal BatchEngine(string journalFolder, DestinationRecycler destinationRecycler)
    {
        _journalFolder = Path.GetFullPath(journalFolder);
        _destinationRecycler = destinationRecycler;
    }

    public static int AvailableCpuCores => WorkerCpuLimit.AvailableCpuCores;

    public async Task<IReadOnlyList<string>> RecoverAsync(CancellationToken ct)
    {
        var issues = await SafeFilePublisher.RecoverAsync(_journalFolder, ct);
        return issues.Select(x => x.Path + " — " + x.Reason).ToArray();
    }

    public async Task<BatchPlan> ScanForSampleAsync(BatchSettings settings, ProcessingProfile profile, IProgress<BatchProgress>? progress, CancellationToken ct)
    {
        if (settings.Mode != "inplace" && string.IsNullOrWhiteSpace(settings.OutputFolder))
            settings = settings with { OutputFolder = Path.Combine(Path.GetTempPath(), "ImageReducer-Sample-" + Guid.NewGuid().ToString("N")) };
        var plan = await CreatePlanAsync(settings, profile, progress, ct, forSample: true);
        plan.SampleOnly = true;
        return plan;
    }

    public Task<BatchPlan> ScanAsync(BatchSettings settings, ProcessingProfile profile, IProgress<BatchProgress>? progress, CancellationToken ct) =>
        CreatePlanAsync(settings, profile, progress, ct, forSample: false);

    public BatchReview BeginReview(BatchSettings settings, ProcessingProfile profile, IProgress<BatchProgress>? progress, CancellationToken ct)
    {
        var snapshot = SnapshotSettings(settings, profile);
        if (snapshot.IncludedPaths is null) throw new ArgumentException("Review needs a captured file selection.", nameof(settings));
        return new(snapshot, profile, (review, token) => ScanCoreAsync(snapshot, profile, progress, token, false, review), ct);
    }

    private static Task<BatchPlan> CreatePlanAsync(BatchSettings settings, ProcessingProfile profile, IProgress<BatchProgress>? progress,
        CancellationToken ct, bool forSample)
    {
        var snapshot = SnapshotSettings(settings, profile);
        return Task.Run(() => ScanCoreAsync(snapshot, profile, progress, ct, forSample), ct);
    }

    private static BatchSettings SnapshotSettings(BatchSettings settings, ProcessingProfile profile)
    {
        profile.Validate();
        if (settings.Mode is not ("copy" or "move" or "inplace")) throw new ArgumentException("Choose a valid processing mode.");
        if (settings.Sources.Count == 0) throw new ArgumentException("Add at least one file or folder.");
        if (settings.Mode != "inplace" && string.IsNullOrWhiteSpace(settings.OutputFolder))
            throw new ArgumentException("Choose an output folder.");
        return settings with {
            Sources = Array.AsReadOnly(settings.Sources.Select(Path.GetFullPath).ToArray()),
            ExcludedPaths = Array.AsReadOnly(settings.ExcludedPaths.Select(Path.GetFullPath).ToArray()),
            IncludedPaths = settings.IncludedPaths is { } included ? Array.AsReadOnly(included.Select(FilePaths.Normalize).ToArray()) : null,
            OutputFolder = settings.Mode == "inplace" ? null : Path.GetFullPath(settings.OutputFolder!)
        };
    }

    private static async Task<BatchPlan> ScanCoreAsync(BatchSettings settings, ProcessingProfile profile, IProgress<BatchProgress>? progress,
        CancellationToken ct, bool forSample, BatchReview? review = null)
    {
        using var cpuLimit = WorkerCpuLimit.Create(settings.MaxCpuCores);
        string folder = "";
        int discovered = 0;
        bool skipVideos = !forSample && (settings.Mode == "inplace" ? !settings.RecycleOtherFiles :
            !profile.TransferOtherFiles || profile.Privacy != "none");
        var recycleBlocks = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string? MoveRecycleBlock(string path)
        {
            if (forSample || settings.Mode != "move" || settings.PermanentDelete) return null;
            var directory = Path.GetDirectoryName(path) ?? path;
            if (!recycleBlocks.TryGetValue(directory, out var reason))
                recycleBlocks[directory] = reason = WindowsRecycle.MoveUnavailableReason(path);
            return reason;
        }
        var excluded = settings.ExcludedPaths.ToHashSet(StringComparer.Ordinal);
        var approvedPaths = settings.IncludedPaths?.ToHashSet(StringComparer.Ordinal);
        bool PathExcluded(string file)
        {
            if (excluded.Count == 0) return false;
            for (var path = file; path != null; path = Path.GetDirectoryName(path))
                if (excluded.Contains(path)) return true;
            return false;
        }
        var discoveredProgress = new InlineProgress<int>(n => { discovered = n; progress?.Report(new("Discovering", n, 0, folder)); });
        var folderProgress = new InlineProgress<string>(path => { folder = path; progress?.Report(new("Discovering", discovered, 0, folder)); });
        bool MayRemoveSource(string path) => !forSample && settings.Mode != "copy" && MoveRecycleBlock(path) is null;
        Func<string, bool>? excludePath = excluded.Count == 0 ? null : PathExcluded;
        bool Excluded(InventoryItem item) => (approvedPaths is not null && !approvedPaths.Contains(item.FilePath)) || PathExcluded(item.FilePath);
        await using var worker = new WorkerClient(settings.Background, cpuLimit: cpuLimit);
        var destinationPaths = new FileInventory.DestinationPaths(settings.OutputFolder);
        if (review is null)
        {
            var inventory = await FileInventory.ScanForReviewAsync(settings.Sources, settings.OutputFolder, settings.Recursive,
                discoveredProgress, ct, folderProgress, MayRemoveSource, skipVideos, approvedPaths, excludePath);
            var (complete, _) = await PlanInventoryAsync(settings, profile, inventory, worker, destinationPaths, Excluded, MoveRecycleBlock,
                progress, 0, inventory.Items.Count, ct);
            progress?.Report(new("Review ready", complete.Rows.Count, complete.Rows.Count, ""));
            return complete;
        }

        var items = new List<InventoryItem>();
        var rows = new List<PlanRow>();
        var images = new Dictionary<string, ImageInspection>(StringComparer.Ordinal);
        var issues = new List<InventoryIssue>();
        InventorySnapshot? first = null;
        int moveBlocked = 0;
        await FileInventory.ScanCheckedBatchesAsync(settings.Sources, settings.OutputFolder, settings.Recursive, discoveredProgress,
            folderProgress, MayRemoveSource, skipVideos, approvedPaths!, excludePath, review.BeforeInspectionAsync, async inventory =>
            {
                var (part, blocked) = await PlanInventoryAsync(settings, profile, inventory, worker, destinationPaths, Excluded, MoveRecycleBlock,
                    progress, items.Count, Math.Max(approvedPaths!.Count, items.Count + inventory.Items.Count), ct, buildReviewDetails: false);
                first ??= part.Inventory;
                items.AddRange(part.Inventory.Items);
                rows.AddRange(part.Rows.Take(part.Inventory.Items.Count));
                foreach (var image in part.Images) images.Add(image.Key, image.Value);
                issues.AddRange(part.Inventory.Issues);
                moveBlocked += blocked;
                review.Deliver(part);
            }, ct);
        rows.AddRange(issues.Select(i => new PlanRow(i.Path, i.Path, "uncertain", "Skip", i.Reason, 0)));
        progress?.Report(new("Review ready", rows.Count, rows.Count, ""));
        var merged = first! with { Items = items.AsReadOnly(), Issues = issues.AsReadOnly(), UninspectedNameOwners = [] };
        return new(settings, profile, merged, images, rows, Risks(settings, profile, rows, images, moveBlocked)) { OwnedByReview = true };
    }

    private static async Task<(BatchPlan Plan, int MoveBlocked)> PlanInventoryAsync(BatchSettings settings, ProcessingProfile profile,
        InventorySnapshot inventory, WorkerClient worker, FileInventory.DestinationPaths paths, Func<InventoryItem, bool> excluded,
        Func<string, string?> moveRecycleBlock,
        IProgress<BatchProgress>? progress, int inspected, int total, CancellationToken ct, bool buildReviewDetails = true)
    {
        var scanned = inventory.Items;
        var included = scanned.Where(i => i.IsSelected && !excluded(i)).Select(i => i.FilePath).ToHashSet(StringComparer.Ordinal);
        var includedGroups = scanned.Where(i => i.GroupId is not null && included.Contains(i.FilePath)).Select(i => i.GroupId!).ToHashSet(StringComparer.Ordinal);
        var excludedGroups = scanned.Where(i => i.GroupId is not null && excluded(i)).Select(i => i.GroupId!).ToHashSet(StringComparer.Ordinal);
        inventory = inventory with { Items = scanned.Where(i => included.Contains(i.FilePath) ||
            !i.IsSelected && i.GroupId is not null && includedGroups.Contains(i.GroupId) && !excluded(i)).ToArray() };
        var nameOwners = settings.Mode == "inplace" ? [.. scanned, .. inventory.UninspectedNameOwners] : inventory.Items;
        var destinationCandidates = inventory.Items.Where(item => item.UninspectedVideoBytes is null).ToArray();
        var originalReservations = FileInventory.ReserveDestinations(inventory, destinationCandidates.Select(item => {
            var corrected = settings.FixMismatchedExtensions ? item.CorrectExtensionName : null;
            return new DestinationRequest(item.FilePath, corrected ?? item.RelativePath, corrected is null);
        }).ToArray(), nameOwners, paths: paths);
        var originalNames = originalReservations.ToDictionary(x => x.FilePath);
        var convertedNames = FileInventory.ReserveDestinations(inventory, destinationCandidates
            .Select(item => (Item: item, Format: TargetFormat(item.Kind, profile)))
            .Where(x => x.Format is not null && (x.Item.Kind != ImageKind.Png || x.Format == "jxl"))
            .Select(x => new DestinationRequest(x.Item.FilePath,
                Path.ChangeExtension(x.Item.RelativePath, x.Format == "jpeg" ? ".jpg" : "." + x.Format), false))
            .ToArray(), nameOwners, settings.FixMismatchedExtensions ? originalReservations : null, paths).ToDictionary(x => x.FilePath);
        var images = new Dictionary<string, ImageInspection>(StringComparer.Ordinal);
        var rows = new List<PlanRow>(inventory.Items.Count);
        int index = 0, moveBlocked = 0;
        foreach (var item in inventory.Items)
        {
            ct.ThrowIfCancellationRequested();
            if (index % 32 == 0 || FileInventory.IsConvertible(item.Kind)) progress?.Report(new("Inspecting", inspected + index, total, item.FilePath));
            index++;
            var original = originalNames.GetValueOrDefault(item.FilePath)?.RelativePath;
            var converted = convertedNames.GetValueOrDefault(item.FilePath)?.RelativePath;
            string action = "Skip", reason;
            int width = 0, height = 0, plannedWidth = 0, plannedHeight = 0;
            bool transferUnchanged = original != null && profile.Privacy == "none" && (item.Kind switch
            {
                ImageKind.Companion => item.CompanionStatus == CompanionStatus.Confirmed && item.GroupId != null,
                ImageKind.OtherImage => profile.TransferOtherImages,
                ImageKind.OtherFile => profile.TransferOtherFiles,
                _ => false
            });
            if (item.Snapshot == null || item.Kind == ImageKind.Uncertain)
                reason = item.Reason ?? "The file could not be identified safely.";
            else if (item.CompanionStatus == CompanionStatus.Ambiguous)
                reason = "The companion association is ambiguous. Retain the group.";
            else if ((transferUnchanged || FileInventory.IsConvertible(item.Kind) && (original != null || converted != null)) &&
                moveRecycleBlock(item.FilePath) is { } blocked)
            {
                reason = blocked;
                moveBlocked++;
            }
            else if (FileInventory.IsConvertible(item.Kind))
            {
                try
                {
                    var inspection = await worker.RequestAsync("inspect", item.FilePath, profile, null, false,
                        (json, _) => json.Deserialize<ImageInspection>(WorkerClient.Json) ?? throw new InvalidDataException("Empty inspection."), ct);
                    if (inspection.Width <= 0 || inspection.Height <= 0 || inspection.Format != Kind(item.Kind))
                        throw new InvalidDataException("Image header and detected file type disagree.");
                    images.Add(item.FilePath, inspection);
                    width = inspection.Width; height = inspection.Height;
                    (plannedWidth, plannedHeight) = Decisions.Target(inspection, profile);
                    bool png = item.Kind == ImageKind.Png;
                    bool protectedResize = inspection.PngLosslessOnly && (width != plannedWidth || height != plannedHeight);
                    if (protectedResize) (plannedWidth, plannedHeight) = (width, height);
                    bool heif = item.Kind is ImageKind.Heif or ImageKind.Avif;
                    bool heifProtected = heif && (profile.OutputFormat == "original" || inspection.Hdr || inspection.Secondary || inspection.SourceOnly ||
                        profile.OutputFormat == "jpeg" && (inspection.Alpha || inspection.Bits > 8));
                    var jpegUnchanged = inspection.JpegReversibleOnly && (profile.OutputFormat != "jxl" || profile.Privacy != "none" ||
                        profile.RequireLimits && (plannedWidth != width || plannedHeight != height));
                    var byteOnly = jpegUnchanged || heifProtected || inspection.Animated || (inspection.Format == "jpeg" && inspection.Motion && !profile.ArchiveMotion) ||
                        (png && (profile.OutputFormat != "jxl" || inspection.Hdr || inspection.Secondary)) ||
                        (item.GroupId != null && !(settings.Mode == "copy" && profile.Privacy != "none"));
                    var canKeep = Decisions.Select(inspection, item.Snapshot.Bytes, profile, settings.Mode,
                        [Decisions.Original(item.FilePath, item.Snapshot.Bytes, inspection)]).Winner != null;
                    if (protectedResize && profile.RequireLimits)
                        reason = "This PNG cannot be resized under the lossless protection rules and exceeds a mandatory resolution limit.";
                    else if (jpegUnchanged && !canKeep)
                        reason = "The JPEG header has one extra byte. The profile rules exclude a byte-for-byte output.";
                    else if (byteOnly && !canKeep && (png || heif || !inspection.HeaderLimited || profile.Privacy == "none"))
                        reason = png ? "The PNG must stay in its original format and conflicts with a mandatory requirement." :
                            heif ? "The HEIF or AVIF must stay unchanged and conflicts with a mandatory requirement." :
                            "The unchanged group, animation or Motion Photo conflicts with a mandatory requirement.";
                    else if (byteOnly && original == null) reason = "The unchanged destination name is unavailable.";
                    else if (!byteOnly && original == null && converted == null) reason = "Every possible destination name conflicts.";
                    else
                    {
                        action = byteOnly ? (settings.Mode == "inplace" ? "Keep" : "Transfer") : "Process";
                        reason = byteOnly ? "Preserve the original file and associated media unchanged." :
                            "Compare verified candidates using the profile's size thresholds.";
                        if (heif && profile.OutputFormat == "original") reason += " Select JPEG XL or JPEG to convert this input.";
                        if (png && profile.OutputFormat != "jxl") reason += " Select JPEG XL to convert a PNG.";
                        if (!byteOnly && converted != null && profile.CanCompareLossyPng(inspection))
                            reason += $" Full-resolution lossy JPEG XL is eligible below {profile.PngLossyJxlPercent}% of the lossless JPEG XL size.";
                        if (inspection.Alpha && profile.OutputFormat == "jpeg") reason += " JPEG requires fully opaque pixels.";
                        if (inspection.Motion && profile.ArchiveMotion) reason += " Motion playback from JXL requires JPEG reconstruction.";
                        if (inspection.Warnings.Length > 0) reason += " " + string.Join(" ", inspection.Warnings);
                        if (converted == null && !byteOnly) reason += " The converted destination name is unavailable.";
                    }
                }
                catch (Exception ex) when (FileError(ex)) { reason = ex.Message; }
            }
            else if (item.Kind == ImageKind.Companion)
            {
                if (profile.Privacy != "none") reason = "Omit the unsanitized companion under the privacy policy.";
                else if (item.CompanionStatus == CompanionStatus.Confirmed && item.GroupId != null && (original != null || settings.Mode == "inplace"))
                {
                    action = settings.Mode == "inplace" ? "Keep" : "Transfer";
                    reason = item.IsSelected ? "Protect the confirmed companion with its source." : "A sibling outside the selection belongs to this group.";
                }
                else reason = "Retain the unmatched or uncertain companion.";
            }
            else if (settings.Mode == "inplace")
            {
                bool recycle = item.Kind == ImageKind.OtherFile && settings.RecycleOtherFiles;
                action = recycle ? "Recycle" : "Keep";
                reason = recycle ? "This unrelated file is scheduled for the Recycle Bin." : "Leave the source unchanged.";
            }
            else if (profile.Privacy != "none") reason = "Metadata removal cannot be verified for this passthrough file.";
            else if (transferUnchanged)
            {
                action = "Transfer"; reason = "Transfer byte for byte according to the file handling rule.";
            }
            else reason = original == null ? "The destination name is unavailable." : "Excluded by the file handling rule.";
            var correctedOutput = original is not null && original != item.RelativePath && action is "Process" or "Transfer" or "Keep"
                ? original : null;
            if (correctedOutput is not null && action == "Keep")
            {
                action = "Rename";
                reason = "Correct the file extension by renaming the original in place.";
            }
            rows.Add(new(item.FilePath, item.RelativePath, Kind(item.Kind), action, reason, item.Bytes, width, height)
            { ProposedOutput = action == "Process" ? converted ?? original : action is "Transfer" or "Rename" ? original : null,
                CorrectedOutput = correctedOutput,
                OriginalName = original, ConvertedName = converted, PlannedWidth = plannedWidth, PlannedHeight = plannedHeight });
        }
        var positions = rows.Select((r, n) => (r.Path, n)).ToDictionary(x => x.Path, x => x.n);
        foreach (var group in inventory.Items.Where(i => i.GroupId != null).GroupBy(i => i.GroupId))
        {
            if (settings.Mode == "copy" && profile.Privacy != "none") continue;
            if (excludedGroups.Contains(group.Key!) || group.Any(i => rows[positions[i.FilePath]].Action == "Skip"))
                foreach (var member in group)
                {
                    int n = positions[member.FilePath];
                    rows[n] = rows[n] with { Action = "Skip", Reason = "An excluded or unavailable group member must be retained. " + rows[n].Reason, ProposedOutput = null };
                }
        }
        rows.AddRange(inventory.Issues.Select(i => new PlanRow(i.Path, i.Path, "uncertain", "Skip", i.Reason, 0)));
        var risks = buildReviewDetails ? Risks(settings, profile, rows, images, moveBlocked) : [];
        return (new BatchPlan(settings, profile, inventory, images, rows, risks, buildRiskGroups: buildReviewDetails)
            { RetriedSources = images.Keys.Where(worker.Retried).ToArray() }, moveBlocked);
    }

    private static List<string> Risks(BatchSettings s, ProcessingProfile p, List<PlanRow> rows,
        IReadOnlyDictionary<string, ImageInspection> images, int moveBlocked)
    {
        var risks = new List<string>();
        if (moveBlocked > 0)
            risks.Add($"Move will skip {moveBlocked:N0} of the reviewed files because the Recycle Bin is unavailable at their source. " +
                "Under Destination, choose Copy to convert and keep the originals, or choose Permanently delete in Move mode to remove them after verification.");
        var process = rows.Where(r => r.Action == "Process").ToList();
        int lossyPng = process.Count(r => r.ConvertedName is not null && images.TryGetValue(r.Path, out var png) && p.CanCompareLossyPng(png));
        if (lossyPng > 0) risks.Add($"{lossyPng:N0} PNG images may use full-resolution lossy JPEG XL below {p.PngLossyJxlPercent}% of the lossless JPEG XL size.");
        int corrected = rows.Count(r => r.CorrectedOutput is not null);
        if (corrected > 0) risks.Add($"{corrected:N0} image filenames may receive a corrected extension when the original format is kept.");
        int resize = process.Count(r => r.Width != r.PlannedWidth || r.Height != r.PlannedHeight);
        if (resize > 0) risks.Add($"{resize:N0} images may be downscaled. Resolution limits are {(p.RequireLimits ? "mandatory" : "subject to the savings thresholds")}.");
        if (process.Any(r => r.ConvertedName is not null && (r.Width != r.PlannedWidth || r.Height != r.PlannedHeight) &&
            p.CanEstimateResizeSavings(r.Kind)))
            risks.Add($"Fast savings estimate may keep a full-resolution result based on an Effort 4 trial with a {p.SavingsEstimateMargin:0.##}% margin.");
        if (process.Count > 0)
        {
            if (process.Any(row => BatchPlan.MayEncodeLossy(row, p, images)))
                risks.Add($"Pixel encoding may be lossy. JPEG quality {p.JpegQuality}, WebP {p.WebpQuality}, JPEG XL {p.JxlQuality}.");
            if (p.OutputFormat == "jxl") risks.Add("A pixel-lossless JPEG XL may grow in size and may not reconstruct the original JPEG bitstream.");
            if (p.ArchiveMotion) risks.Add("Archiving a Motion Photo as JXL can require restoring its JPEG for video playback.");
            if (process.Any(row => images.TryGetValue(row.Path, out var image) && image.HeaderLimited))
                risks.Add("Processing may discover additional metadata or embedded media after the header inspection.");
            risks.Add(p.PreserveMetadata ? $"Metadata coverage: {p.Coverage}; response to unverified or lost fields: {p.MetadataLoss}." : "Re-encoding may discard original metadata.");
            if (!p.PreserveThumbnail) risks.Add("Embedded thumbnails can be omitted on re-encode.");
        }
        if (p.Privacy != "none") risks.Add($"Required metadata removal: {p.Privacy}. Unverified outputs and unsanitized companions will be skipped.");
        if (!p.PreserveFileTimes || !p.PreserveFolderTimes) risks.Add("The profile disables preservation of some file or folder dates.");
        int removals = rows.Count(r => r.Action == "Process" || (s.Mode == "move" && r.Action == "Transfer"));
        if (s.Mode != "copy" && removals > 0)
            risks.Add($"{removals:N0} originals may be {(s.PermanentDelete ? "permanently deleted" : "recycled, or permanently deleted if recycling is disabled on their drive")} after verified publication.");
        int misc = rows.Count(r => r.Action == "Recycle");
        if (misc > 0) risks.Add($"{misc:N0} unrelated files will be sent to the Recycle Bin.");
        if ((s.Mode != "copy" && !s.PermanentDelete && removals > 0) || misc > 0)
            risks.Add("Recycled files occupy space until you empty the Recycle Bin. You can empty it during conversion.");
        if (s.RemoveEmptyFolders && s.Mode != "copy") risks.Add("Source subfolders left empty by this run may be removed.");
        int skip = rows.Count(r => r.Action == "Skip");
        if (skip > 0) risks.Add($"{skip:N0} items will be skipped. See the file list for reasons.");
        if (rows.Any(r => r.Action is "Process" or "Transfer" or "Rename"))
            risks.Add("If a destination exists, you can skip it, approve sending it to the Recycle Bin before replacement, or abort the conversion.");
        if (risks.Count == 0) risks.Add("The selected files will be transferred unchanged.");
        return risks;
    }

    private static string Kind(ImageKind kind) => kind switch { ImageKind.Jpeg => "jpeg", ImageKind.WebP => "webp", ImageKind.Jxl => "jxl", ImageKind.Png => "png",
        ImageKind.Heif => "heif", ImageKind.Avif => "avif", ImageKind.OtherImage => "otherImage", ImageKind.OtherFile => "otherFile", ImageKind.Companion => "companion", _ => "uncertain" };
    private static string? TargetFormat(ImageKind kind, ProcessingProfile profile) =>
        !FileInventory.IsConvertible(kind) || (kind is ImageKind.Heif or ImageKind.Avif && profile.OutputFormat == "original")
            ? null : profile.OutputFormat == "original" ? Kind(kind) : profile.OutputFormat;
    private static bool FileError(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException or
        ArgumentException or NotSupportedException or InvalidDataException or JsonException or System.ComponentModel.Win32Exception;

    private sealed class InlineProgress<T>(Action<T> notify) : IProgress<T> { public void Report(T value) => notify(value); }
}
