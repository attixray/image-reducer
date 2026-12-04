using System.Text.Json;
using ImageReducer.Batch.Files;

namespace ImageReducer.Batch;

public sealed partial class BatchEngine
{
    private sealed record Evaluated(Decision Decision, Candidate? Alternative, string? SourcePreview, IReadOnlyList<string> Warnings,
        FileSnapshot VerifiedSource);
    private sealed record Prepared(PublicationRequest? Request, ResultRow? Result, string Explanation);
    private sealed record EarlyConflict(string Target, DestinationApproval? Approval, string? SkipReason);
    private sealed record ScheduledGroup(int Index, InventoryItem[] Members, long Memory, bool UsesCodec, bool UsesJxl);
    private sealed record CheckedGroup(ScheduledGroup Work, Task<EarlyConflict?> Check);
    private sealed record ActiveGroup(ScheduledGroup Work, WorkerClient Worker, long Memory, int CodecThreads,
        Task WaitingForCollision, Task<List<ResultRow>> Completion);

    private const long ExtraCodecThreadMemory = 8L << 20;

    public Task<BatchReport> RunAsync(BatchPlan plan, bool approved, IProgress<BatchProgress>? progress, CancellationToken ct) =>
        RunAsync(plan, approved, progress, ct, null);

    public Task<BatchReport> RunAsync(BatchPlan plan, bool approved, IProgress<BatchProgress>? progress, CancellationToken ct, BatchRunControl? control,
        Func<DestinationCollision, CancellationToken, Task<DestinationCollisionChoice>>? resolveCollision = null,
        Func<CancellationToken, Task<bool>>? confirmPermanentOverwrite = null)
    {
        if (!approved || plan.SampleOnly) throw new InvalidOperationException("Review and approve the batch before running it.");
        if (Interlocked.Exchange(ref plan.Consumed, 1) != 0) throw new InvalidOperationException("This approval has already been used. Review a new plan.");
        return Task.Run(() => RunCoreAsync(plan, progress, ct, control, resolveCollision, confirmPermanentOverwrite));
    }

    private async Task<BatchReport> RunCoreAsync(BatchPlan plan, IProgress<BatchProgress>? progress, CancellationToken cancellationToken,
        BatchRunControl? control, Func<DestinationCollision, CancellationToken, Task<DestinationCollisionChoice>>? resolveCollision,
        Func<CancellationToken, Task<bool>>? confirmPermanentOverwrite)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = stop.Token;
        DestinationCollisionChoice? remainingCollisions = null;
        bool? permanentOverwriteApproved = null;
        using var collisionGate = new SemaphoreSlim(1);
        using var cpuLimit = WorkerCpuLimit.Create(plan.Settings.MaxCpuCores);
        var results = new List<ResultRow>();
        using var sleep = new SleepRequest(plan.Settings.PreventSleep);
        Directory.CreateDirectory(_journalFolder);
        await using var publisher = new SafeFilePublisher(plan.Inventory, Path.Combine(_journalFolder, Guid.NewGuid().ToString("N") + ".jsonl"),
            plan.Profile.PreserveFileTimes, plan.Profile.PreserveFolderTimes, _destinationRecycler);
        var selected = plan.Rows.Take(plan.Inventory.Items.Count).ToDictionary(x => x.Path);
        long memoryBudget = WorkerMemoryBudget.Get(plan.Settings.Background);
        int cpuBudget = WorkerCpuBudget(plan.Settings, cpuLimit);
        // Reserve room for reused worker processes as the mix of image sizes changes during the run.
        int concurrency = Math.Min(cpuBudget, Math.Max(1, (int)(memoryBudget / (256L << 20))));
        var groups = plan.Inventory.Items.GroupBy(x => (x.GroupId != null, x.GroupId ?? x.FilePath))
            .Select((group, index) => EstimateGroup(index, group.ToArray(), plan, selected, memoryBudget)).ToArray();
        var completedGroups = new List<ResultRow>?[groups.Length];
        var workers = new List<WorkerClient>(concurrency);
        var idleWorkers = new Stack<WorkerClient>(concurrency);
        var active = new List<ActiveGroup>(concurrency);
        var ready = new List<CheckedGroup>(concurrency);
        // Waiting for an overwrite decision does not use a worker slot, before or after encoding.
        var checkingConflicts = new Queue<CheckedGroup>();
        var waitingToPublish = new Queue<(int Index, Task<List<ResultRow>> Completion)>();
        var interruptedDispatch = new Queue<CheckedGroup>();
        var canceledSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var onCancel = ct.Register(() => canceledSignal.TrySetResult());
        CheckedGroup? nextChecked = null;
        int next = 0;
        long freeMemory = memoryBudget;
        int freeCpu = cpuBudget;
        var progressLock = new object();
        string currentPath = "";
        int finished = 0;
        long processedInputBytes = 0, outputBytes = 0;
        double relativeSizeSum = 0;
        int imageCount = 0;
        bool canceled = false;
        void Report(string stage, int done, string path) => progress?.Report(new(stage, done, plan.Rows.Count, path)
        {
            Sizes = new(processedInputBytes, outputBytes, imageCount > 0 ? relativeSizeSum / imageCount : null)
        });

        // A prompt can come from the encoding preflight or the publisher. Both use the same run-local policy.
        async Task<DestinationReplacement?> ChooseReplacementAsync(DestinationCollision collision, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (collision.RequiresPermanentOverwrite && permanentOverwriteApproved == false) return null;
            var choice = remainingCollisions ?? (resolveCollision is null ? DestinationCollisionChoice.SkipThis
                : await resolveCollision(collision, token).WaitAsync(token));
            if (choice == DestinationCollisionChoice.AbortConversion) stop.Cancel();
            token.ThrowIfCancellationRequested();
            if (choice == DestinationCollisionChoice.SkipAll || choice == DestinationCollisionChoice.OverwriteAll && collision.CanOverwrite)
                remainingCollisions = choice;
            if (!collision.CanOverwrite || choice is not (DestinationCollisionChoice.OverwriteThis or DestinationCollisionChoice.OverwriteAll))
                return null;
            if (collision.RequiresPermanentOverwrite)
            {
                permanentOverwriteApproved ??= confirmPermanentOverwrite is not null &&
                    await confirmPermanentOverwrite(token).WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (permanentOverwriteApproved == false) return null;
            }
            return collision.Replacement;
        }

        async Task<DestinationReplacement?> ApproveReplacementAsync(DestinationCollision collision, CancellationToken token)
        {
            await collisionGate.WaitAsync(token);
            try { return await ChooseReplacementAsync(collision, token); }
            finally { collisionGate.Release(); }
        }

        Task<EarlyConflict?> CheckBeforeProcessingAsync(ScheduledGroup group)
        {
            if (plan.Settings.Mode == "move" && !plan.Settings.PermanentDelete)
            {
                foreach (var file in group.Members)
                    if (selected[file.FilePath].Action is "Process" or "Transfer" &&
                        WindowsRecycle.MoveUnavailableReason(file.FilePath) is { } reason)
                        return Task.FromResult<EarlyConflict?>(new(file.FilePath, null, reason + " Nothing was written."));
            }
            return group.Members.Length == 1
                ? CheckBeforeEncodingAsync(group.Members[0], selected[group.Members[0].FilePath])
                : Task.FromResult<EarlyConflict?>(null);
        }

        async Task<EarlyConflict?> CheckBeforeEncodingAsync(InventoryItem item, PlanRow row)
        {
            if (row.Action != "Process" || item.Snapshot is not { } source || !plan.Images.TryGetValue(row.Path, out var image))
                return null;

            var profile = plan.Profile;
            var inPlace = plan.Settings.Mode == "inplace";
            var originalAllowed = (inPlace || row.OriginalName is not null) &&
                (!profile.ForceFormat || TargetFormat(item.Kind, profile) == image.Format) &&
                (!profile.RequireLimits || Decisions.Fits(image.Width, image.Height, profile));
            if (inPlace && originalAllowed && row.CorrectedOutput is null) return null; // Keeping the source uses no destination.

            var encoded = row.ConvertedName is { } encodedName ? FileInventory.ResolveDestination(plan.Inventory, item, encodedName) : null;
            var original = originalAllowed ? FileInventory.ResolveDestination(plan.Inventory, item, row.OriginalName!) : null;
            var first = encoded ?? original;
            if (first is null || FilePaths.SamePath(first, item.FilePath) || FilePaths.Attributes(first) is null) return null;
            bool twoNames = encoded is not null && original is not null && !FilePaths.SamePath(encoded, original);
            if (twoNames && FilePaths.Attributes(original!) is null) return null;

            await collisionGate.WaitAsync(ct);
            try
            {
                if (FilePaths.Attributes(first) is null || twoNames && FilePaths.Attributes(original!) is null) return null;
                const string skipped = "Destination conflict skipped before encoding. Existing file and source retained.";
                if (remainingCollisions == DestinationCollisionChoice.SkipAll || resolveCollision is null) return new(first, null, skipped);
                // When the encoding can change the final name, only a prior Skip all resolves both choices.
                if (twoNames) return null;
                if (remainingCollisions == DestinationCollisionChoice.OverwriteAll &&
                    (permanentOverwriteApproved == true || _destinationRecycler.Availability(first) == RecycleAvailability.Available))
                    return null;
                var collision = await publisher.InspectCollisionAsync(item.FilePath, source, first, null, ct);
                if (FilePaths.Attributes(first) is null) return null;
                var replacement = await ChooseReplacementAsync(collision, ct);
                return replacement is { } approved
                    ? new(first, new(collision.Existing!, approved), null)
                    : new(first, null, collision.OverwriteUnavailable is { } reason ? $"{skipped} {reason}" : skipped);
            }
            finally { collisionGate.Release(); }
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                for (int i = active.Count - 1; i >= 0; i--)
                {
                    var done = active[i];
                    if (!done.Completion.IsCompleted && !done.WaitingForCollision.IsCompleted) continue;
                    active.RemoveAt(i);
                    if (done.Completion.IsCompleted) completedGroups[done.Work.Index] = await done.Completion;
                    else waitingToPublish.Enqueue((done.Work.Index, done.Completion));
                    freeMemory += done.Memory;
                    freeCpu += done.CodecThreads;
                    idleWorkers.Push(done.Worker);
                }
                while (waitingToPublish.TryPeek(out var publication) && publication.Completion.IsCompleted)
                {
                    waitingToPublish.Dequeue();
                    completedGroups[publication.Index] = await publication.Completion;
                }

                if (control?.IsPaused != true)
                {
                    long minimumMemory = 0;
                    int codecGroups = 0;
                    int jxlGroups = 0;
                    // Decide what can run together before distributing the spare codec threads.
                    while (active.Count + ready.Count < concurrency && control?.IsPaused != true && !ct.IsCancellationRequested)
                    {
                        if (nextChecked is null)
                        {
                            if (interruptedDispatch.TryDequeue(out var interrupted)) nextChecked = interrupted;
                            else if (checkingConflicts.TryPeek(out var checking) && checking.Check.IsCompleted)
                                nextChecked = checkingConflicts.Dequeue();
                            else
                            {
                                if (next == groups.Length) break;
                                var group = groups[next++];
                                var check = CheckBeforeProcessingAsync(group);
                                if (!check.IsCompleted)
                                {
                                    checkingConflicts.Enqueue(new(group, check));
                                    continue;
                                }
                                nextChecked = new(group, check);
                            }
                        }
                        var work = nextChecked.Work;
                        if (work.Memory > freeMemory - minimumMemory || work.UsesCodec && codecGroups == freeCpu) break;
                        ready.Add(nextChecked);
                        nextChecked = null;
                        minimumMemory += work.Memory;
                        if (work.UsesCodec) codecGroups++;
                        if (work.UsesJxl) jxlGroups++;
                    }
                    var extraThreads = (freeMemory - minimumMemory) / ExtraCodecThreadMemory;
                    int threadsToShare = (int)Math.Min(freeCpu - (codecGroups - jxlGroups), jxlGroups + extraThreads);
                    for (int i = 0; i < ready.Count; i++)
                    {
                        if (ct.IsCancellationRequested || control?.IsPaused == true)
                        {
                            for (; i < ready.Count; i++) interruptedDispatch.Enqueue(ready[i]);
                            break;
                        }
                        var checkedGroup = ready[i];
                        var work = checkedGroup.Work;
                        int codecThreads = work.UsesCodec ? 1 : 0;
                        if (work.UsesJxl)
                        {
                            codecThreads = (threadsToShare + jxlGroups - 1) / jxlGroups;
                            threadsToShare -= codecThreads;
                            jxlGroups--;
                        }
                        long memory = work.Memory + Math.Max(0, codecThreads - 1) * ExtraCodecThreadMemory;
                        if (!idleWorkers.TryPop(out var worker))
                        {
                            worker = new WorkerClient(plan.Settings.Background, plan.RetriedSources, cpuLimit);
                            workers.Add(worker);
                        }
                        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        active.Add(new(work, worker, memory, codecThreads, parked.Task, ProcessGroupAsync(checkedGroup, worker, codecThreads, parked)));
                        freeMemory -= memory;
                        freeCpu -= codecThreads;
                    }
                    ready.Clear();
                }

                bool moreWork = next < groups.Length || nextChecked is not null || interruptedDispatch.Count > 0 || checkingConflicts.Count > 0;
                if (!moreWork && active.Count == 0 && waitingToPublish.Count == 0) break;
                var pending = new List<Task> { canceledSignal.Task };
                foreach (var running in active)
                {
                    pending.Add(running.Completion);
                    pending.Add(running.WaitingForCollision);
                }
                if (waitingToPublish.TryPeek(out var parkedPublication)) pending.Add(parkedPublication.Completion);
                if (control?.ResumeSignal is { } resume)
                {
                    if (active.Count == 0 && waitingToPublish.Count == 0) Report("Paused", finished, "");
                    pending.Add(resume);
                }
                else if (active.Count == 0 && (next < groups.Length || nextChecked is not null || interruptedDispatch.Count > 0))
                    continue;
                else if (nextChecked is null && active.Count < concurrency && checkingConflicts.TryPeek(out var preflight))
                    pending.Add(preflight.Check);
                await Task.WhenAny(pending);
            }
            canceled = ct.IsCancellationRequested;
        }
        finally
        {
            // Cancel pending prompts on failure and let in-flight publications reconcile before finalizing the journal.
            stop.Cancel();
            var remaining = active.Select(x => (Index: x.Work.Index, x.Completion)).Concat(waitingToPublish).ToArray();
            try
            {
                try { await Task.WhenAll(checkingConflicts.Select(x => x.Check)); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }
            finally
            {
                try { await Task.WhenAll(remaining.Select(x => x.Completion)); }
                finally
                {
                    foreach (var done in remaining)
                        if (done.Completion.IsCompletedSuccessfully) completedGroups[done.Index] = await done.Completion;
                    foreach (var worker in workers) await worker.DisposeAsync();
                    foreach (var group in completedGroups)
                        if (group is not null) results.AddRange(group);
                    var final = await publisher.FinalizeAsync(plan.Settings.RemoveEmptyFolders && plan.Settings.Mode != "copy",
                        plan.Profile.PreserveFolderTimes, CancellationToken.None);
                    results.AddRange(final.Issues.Select(i => new ResultRow(i.Path, null, "Warning", i.Reason, 0, 0, 0)));
                }
            }
        }
        if (canceled)
        {
            var done = results.Select(r => r.Path).ToHashSet(StringComparer.Ordinal);
            results.AddRange(plan.Inventory.Items.Where(i => !done.Contains(i.FilePath)).Select(i =>
                new ResultRow(i.FilePath, null, "Canceled", "Canceled before publication.", i.Bytes, 0, 0)));
        }
        results.AddRange(plan.Inventory.Issues.Select(i => new ResultRow(i.Path, null, "Skipped", i.Reason, 0, 0, 0)));
        Report(canceled ? "Canceled" : "Complete", canceled ? finished : plan.Rows.Count, "");
        return new(results.AsReadOnly(), canceled);

        async Task<List<ResultRow>> ProcessGroupAsync(CheckedGroup group, WorkerClient worker, int codecThreads, TaskCompletionSource parked)
        {
            var members = group.Work.Members;
            var completed = new List<ResultRow>(members.Length);
            using var directory = new TemporaryDirectory();
            var prepared = new List<Prepared>(members.Length);
            try
            {
                var early = await group.Check;
                foreach (var item in members)
                {
                    ct.ThrowIfCancellationRequested();
                    var row = selected[item.FilePath];
                    if (progress is not null)
                    {
                        lock (progressLock)
                        {
                            if (row.Action is not ("Skip" or "Keep") || finished % 64 == 0)
                            {
                                currentPath = row.Path;
                                Report("Processing", finished, currentPath);
                            }
                        }
                    }
                    if (early?.SkipReason is { } skip)
                    {
                        completed.Add(new(row.Path, null, "Skipped", skip, row.Bytes, 0, 0));
                        continue;
                    }
                    var operation = await PrepareAsync(plan, row, item, worker, directory, publisher, codecThreads, ct);
                    if (early?.Approval is { } approval && operation.Request is { } request &&
                        FilePaths.SamePath(early.Target, FileInventory.ResolveDestination(plan.Inventory, item, request.DestinationRelativePath)))
                        operation = operation with { Request = request with { ApprovedDestination = approval } };
                    prepared.Add(operation);
                }
                var requests = prepared.Where(x => x.Request != null).Select(x => x.Request!).ToArray();
                if (requests.Length > 0)
                {
                    bool privacyCopy = plan.Settings.Mode == "copy" && plan.Profile.Privacy != "none";
                    if (members[0].GroupId != null && requests.Length != members.Length && !privacyCopy)
                        throw new InvalidDataException("The complete primary/companion group could not be safely transferred.");
                    ct.ThrowIfCancellationRequested();
                    directory.DiscardUnusedFiles(requests.Select(request => request.CandidatePath));
                    var outcomes = await publisher.PublishWithCollisionApprovalAsync(requests, ct, (collision, token) =>
                    {
                        var decision = ApproveReplacementAsync(collision, token);
                        // Encoding is complete. Another group may reuse its worker while the dialog is open.
                        if (!decision.IsCompleted) parked.TrySetResult();
                        return decision;
                    });
                    var requestsByPath = prepared.Where(x => x.Request != null).ToDictionary(x => x.Request!.Item.FilePath);
                    foreach (var pub in outcomes)
                    {
                        var operation = requestsByPath[pub.Item.FilePath];
                        var reason = operation.Explanation + " " + pub.Reason + (pub.RecoveryPath == null ? "" : " Recovery file: " + pub.RecoveryPath);
                        completed.Add(new(pub.Item.FilePath, pub.DestinationPath, pub.Status.ToString(), reason.Trim(),
                            pub.Item.Snapshot?.Bytes ?? 0, pub.OutputBytes, pub.RecycledBytes)
                            {
                                SourceDisposed = pub.Status == PublicationStatus.Recycled || (pub.Status == PublicationStatus.Published &&
                                    (operation.Request!.Disposition != SourceDisposition.Keep || operation.Request.Mode == PublicationMode.RenameOriginal)),
                                SourceRenamed = pub.Status == PublicationStatus.Published && operation.Request!.Mode == PublicationMode.RenameOriginal,
                                DestinationRecycledBytes = pub.DestinationRecycledBytes,
                                DestinationDeletedBytes = pub.DestinationDeletedBytes
                            });
                    }
                }
                completed.AddRange(prepared.Where(x => x.Result != null).Select(x => x.Result!));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Commit code completes or reconciles a started publication before returning.
                // The final pass marks all remaining members as canceled.
            }
            catch (Exception ex) when (FileError(ex))
            {
                foreach (var item in members)
                    completed.Add(new(item.FilePath, null, "Failed", ex.Message, item.Bytes, 0, 0));
            }
            lock (progressLock)
            {
                finished += completed.Count;
                foreach (var result in completed)
                {
                    long bytes;
                    if (result.Outcome == "Kept" && plan.Settings.Mode == "inplace") bytes = result.SourceBytes;
                    else if (result.Destination is not null && result.Outcome is "Published" or "PublishedSourceRetained") bytes = result.OutputBytes;
                    else continue;

                    processedInputBytes += result.SourceBytes;
                    outputBytes += bytes;
                    if (result.SourceBytes > 0 && selected[result.Path].Kind is "jpeg" or "webp" or "jxl" or "png" or "heif" or "avif" or "otherImage")
                    {
                        relativeSizeSum += (double)bytes / result.SourceBytes;
                        imageCount++;
                    }
                }
                Report("Processing", finished, currentPath);
            }
            return completed;
        }
    }

    private static int WorkerCpuBudget(BatchSettings settings, WorkerCpuLimit? cpuLimit) =>
        settings.Background ? 1 : cpuLimit?.CpuCount ?? Environment.ProcessorCount;

    private static bool UsesJxl(PlanRow row, ProcessingProfile profile) => row.Kind == "jxl" || profile.OutputFormat == "jxl";

    private static long EstimateCodecMemory(PlanRow row, ImageInspection image, ProcessingProfile profile, long budget)
    {
        decimal sourcePixels = (decimal)row.Width * row.Height;
        decimal workingBytes = sourcePixels * 80;
        if (image.MandatoryResizeOnly && row.Kind == "jpeg" && profile.OutputFormat is "jpeg" or "original" &&
            row.PlannedWidth > 0 && row.PlannedHeight > 0 && (row.Width != row.PlannedWidth || row.Height != row.PlannedHeight))
        {
            decimal targetPixels = (decimal)row.PlannedWidth * row.PlannedHeight;
            // Decode holds RGBA16, packed input and any progressive coefficients. Orientation can hold two RGBA16 frames.
            decimal decode = sourcePixels * 24;
            // Retain the source RGBA16 frame with the resized frame and the resampler's buffered rows and scratch space.
            decimal inputRows = Math.Min(row.Height, Math.Ceiling(16m * row.Height / row.PlannedHeight) + 16);
            decimal resize = sourcePixels * 8 + targetPixels * 8 + (row.Width + 16m) * inputRows * 32 + (row.PlannedWidth + 16m) * 64 * 32;
            // Include the resized RGBA16 frame, packed pixels, JPEG coefficient and byte buffers, and a verification decode.
            decimal verify = sourcePixels * 8 + targetPixels * 48;
            workingBytes = Math.Max(decode, Math.Max(resize, verify));
        }
        // Include the original file and metadata copies, plus headroom for the worker and codec libraries.
        // An oversized group runs alone under the codec worker's hard limits.
        return (long)Math.Min(workingBytes + (decimal)row.Bytes * 4 + (64L << 20), budget);
    }

    private static ScheduledGroup EstimateGroup(int index, InventoryItem[] members, BatchPlan plan,
        Dictionary<string, PlanRow> rows, long budget)
    {
        long estimate = 4L << 20;
        bool usesCodec = false, usesJxl = false;
        foreach (var item in members)
        {
            var row = rows[item.FilePath];
            if (row.Action is not ("Process" or "Transfer") || !plan.Images.TryGetValue(row.Path, out var image)) continue;
            estimate = Math.Max(estimate, EstimateCodecMemory(row, image, plan.Profile, budget));
            usesCodec = true;
            usesJxl |= UsesJxl(row, plan.Profile);
        }
        return new(index, members, estimate, usesCodec, usesJxl);
    }

    private static async Task<Prepared> PrepareAsync(BatchPlan plan, PlanRow row, InventoryItem item, WorkerClient worker,
        TemporaryDirectory directory, SafeFilePublisher publisher, int codecThreads, CancellationToken ct)
    {
        Prepared NoWrite(string outcome, string reason) => new(null, new(row.Path, null, outcome, reason, row.Bytes, 0, 0), "");
        if (row.Action is "Skip" or "Keep") return NoWrite(row.Action == "Skip" ? "Skipped" : "Kept", row.Reason);
        if (row.Action == "Recycle") return new(new(item, null, PublicationMode.RecycleOnly, item.RelativePath, SourceDisposition.Recycle), null, row.Reason);
        var settings = plan.Settings;
        var removal = settings.Mode == "copy" ? SourceDisposition.Keep :
            settings.PermanentDelete ? SourceDisposition.DeletePermanently : SourceDisposition.Recycle;
        string? candidate = null;
        string? name = row.OriginalName;
        string reason = row.Reason;
        bool retain = false;
        FileSnapshot? candidateSnapshot = null;
        FileSnapshot? verifiedSource = null;
        if (row.Action == "Process" || (row.Action == "Transfer" && plan.Images.ContainsKey(row.Path)))
        {
            if (!directory.IsCreated) await publisher.CreateCodecWorkspaceAsync(item, directory, ct);
            var evaluated = await EvaluateAsync(plan, row, item, worker, directory, false, codecThreads, ct);
            verifiedSource = evaluated.VerifiedSource;
            var winner = evaluated.Decision.Winner;
            reason = Explain(evaluated, item.Snapshot!.Bytes);
            if (winner == null) return NoWrite("Skipped", reason);
            if (winner.Kind == "original" && settings.Mode == "inplace" && row.CorrectedOutput is null) return NoWrite("Kept", reason);
            if (winner.Kind != "original")
            {
                candidate = winner.Path;
                candidateSnapshot = await FileSnapshot.CaptureAsync(candidate, ct);
                name = row.ConvertedName;
                retain = winner.MetadataLoss && plan.Profile.PreserveMetadata && plan.Profile.MetadataLoss == "protect";
                if (retain) reason += " The original is retained under the metadata protection policy.";
            }
        }
        if (name == null) return NoWrite("Skipped", "No approved destination name is available.");
        bool correctExtension = candidate is null && row.CorrectedOutput == name;
        var mode = settings.Mode switch {
            "inplace" when correctExtension => PublicationMode.RenameOriginal,
            "inplace" => PublicationMode.InPlace,
            "move" when !retain => candidate == null ? PublicationMode.MoveOriginal : PublicationMode.EncodedMove,
            _ => candidate == null ? PublicationMode.CopyOriginal : PublicationMode.EncodedCopy
        };
        if (retain || mode == PublicationMode.RenameOriginal) removal = SourceDisposition.Keep;
        if (correctExtension && row.Action != "Rename") reason += $" Correct the file extension to {Path.GetExtension(name)}.";
        var request = new PublicationRequest(item, candidate, mode, name, removal, candidateSnapshot,
            AllowExplicitCompanionOmission: settings.Mode == "copy" && plan.Profile.Privacy != "none", VerifiedSource: verifiedSource)
        { VerifyCopyContents = plan.Profile.FullVerification, CorrectExtension = correctExtension };
        return new(request, null, reason);
    }

    private static string Explain(Evaluated e, long original, bool preview = false)
    {
        var c = e.Decision.Winner;
        string result = e.Decision.Reason;
        if (c != null)
            result += $" {c.Kind}: {original:N0} → {c.Bytes:N0} bytes ({(original - c.Bytes) * 100d / original:F1}% savings).";
        if (c?.MetadataLoss == true) result += " Metadata loss or unverified preservation was reported.";
        if (e.Alternative != null)
        {
            string label = preview ? "Unresized encoded alternative" : "Alternative";
            result += $" {label} {e.Alternative.Kind}: {e.Alternative.Bytes:N0} bytes.";
        }
        if (e.Warnings.Count > 0) result += " " + string.Join(" ", e.Warnings);
        return result;
    }

    private static async Task<Evaluated> EvaluateAsync(BatchPlan plan, PlanRow row, InventoryItem item, WorkerClient worker,
        TemporaryDirectory temp, bool preview, int codecThreads, CancellationToken ct, Action<string, string?>? reportPhase = null)
    {
        using var parent = FilePaths.GuardParent(row.Path);
        using var input = FilePaths.OpenRead(row.Path);
        var snapshot = item.Snapshot!;
        var current = snapshot.Sha256 is null ? FilePaths.ReadStamp(input, row.Path) :
            await FileSnapshot.CaptureAsync(input, row.Path, true, ct, fingerprint: false);
        if (!snapshot.Matches(current)) throw new IOException("Source changed after review. Scan again.");
        var reviewed = plan.Images[row.Path];
        var evaluated = await worker.RequestAsync("process", row.Path, plan.Profile, temp, preview, (root, directory) =>
        {
            var inspected = root.TryGetProperty("sourceInfo", out var complete)
                ? complete.Deserialize<ImageInspection>(WorkerClient.Json) ?? throw new InvalidDataException("Invalid final source inspection.")
                : reviewed.HeaderLimited ? throw new InvalidDataException("A definitive source inspection is required.") : reviewed;
            if (inspected.HeaderLimited || inspected.Width != reviewed.Width || inspected.Height != reviewed.Height ||
                inspected.Format != reviewed.Format || inspected.Orientation != reviewed.Orientation)
                throw new InvalidDataException("Final image geometry or orientation differs from the approved inspection. Scan again.");
            var sourcePreview = ResolveOptional(root, "sourcePreview", directory!);
            var warnings = root.TryGetProperty("warnings", out var w) ? w.Deserialize<string[]>() ?? [] : Array.Empty<string>();
            var all = new List<Candidate>();
            if (row.OriginalName != null || plan.Settings.Mode == "inplace")
                all.Add(Decisions.Original(row.Path, row.Bytes, inspected, sourcePreview));
            var encoded = new List<Candidate>();
            if (!root.TryGetProperty("candidates", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The worker returned no candidate inventory.");
            foreach (var entry in list.EnumerateArray())
            {
                var c = entry.Deserialize<Candidate>(WorkerClient.Json) ?? throw new InvalidDataException("Invalid worker candidate.");
                if (!c.Verified || c.Kind == "original" || row.ConvertedName == null) continue;
                string path = TemporaryDirectory.ResolveFile(directory!, c.Path);
                c = c with { Path = path, Bytes = new FileInfo(path).Length, Preview = ResolveOptional(entry, "preview", directory!) };
                // Group membership authorizes transfer of the reviewed group only.
                if (row.Action == "Process") { all.Add(c); encoded.Add(c); }
            }
            var decision = Decisions.Select(inspected, row.Bytes, plan.Profile, plan.Settings.Mode, all);
            return (Inspected: inspected, Decision: decision, Encoded: encoded, SourcePreview: sourcePreview, Warnings: warnings);
        }, ct, codecThreads, reportPhase);
        if (!current.MatchesStamp(FilePaths.ReadStamp(input, row.Path))) throw new IOException("Source changed during processing. Scan again.");
        var winner = evaluated.Decision.Winner;
        var alternative = preview
            ? await FindUnresizedAlternativeAsync(Decisions.UnresizedAlternatives(evaluated.Inspected, plan.Profile, plan.Settings.Mode,
                evaluated.Encoded, winner), winner, input, row.Path, current.Bytes, ct)
            : evaluated.Encoded.Where(c => c != winner).OrderBy(c => c.Bytes).FirstOrDefault();
        return new(evaluated.Decision, alternative, evaluated.SourcePreview, evaluated.Warnings, current);
    }

    private static async Task<Candidate?> FindUnresizedAlternativeAsync(IEnumerable<Candidate> candidates, Candidate? winner,
        FileStream input, string sourcePath, long sourceBytes, CancellationToken ct)
    {
        FileSnapshot? source = null;
        FileSnapshot? winnerSnapshot = null;
        foreach (var candidate in candidates)
        {
            bool matchesSourceSize = candidate.Bytes == sourceBytes;
            bool matchesWinnerSize = winner is { Kind: not "original" } && candidate.Bytes == winner.Bytes;
            if (matchesSourceSize || matchesWinnerSize)
            {
                var snapshot = await FileSnapshot.CaptureAsync(candidate.Path, ct);
                if (matchesSourceSize)
                {
                    source ??= await FileSnapshot.CaptureAsync(input, sourcePath, true, ct, fingerprint: false);
                    if (snapshot.SameContent(source)) continue;
                }
                if (matchesWinnerSize)
                {
                    winnerSnapshot ??= await FileSnapshot.CaptureAsync(winner!.Path, ct);
                    if (snapshot.SameContent(winnerSnapshot)) continue;
                }
            }
            return candidate;
        }
        return null;
    }

    private static string? ResolveOptional(JsonElement root, string name, string directory) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(value.GetString())
            ? TemporaryDirectory.ResolveFile(directory, value.GetString()!) : null;

    public static bool CanPreviewReviewFile(PlanRow row) => row.Kind is ("jpeg" or "png" or "webp" or "jxl" or "heif" or "avif") &&
        row.Width > 0 && row.Height > 0 && (long)row.Width * row.Height <= 32_000_000 && row.Bytes is > 0 and <= 24 * 1024 * 1024;

    public Task<byte[]?> ReviewThumbnailAsync(PlanRow row, CancellationToken ct)
    {
        if (!CanPreviewReviewFile(row)) return Task.FromResult<byte[]?>(null);
        return Task.Run(async () =>
        {
            var path = FilePaths.Normalize(row.Path);
            using var guard = FilePaths.GuardParent(path);
            await using var source = FilePaths.OpenRead(path);
            using var temp = new TemporaryDirectory();
            await using var worker = new WorkerClient(background: true);
            var preview = await worker.RequestAsync("thumbnail", path, new ProcessingProfile(), temp, false,
                (result, stage) => ResolveOptional(result, "sourcePreview", stage!), ct).ConfigureAwait(false);
            return preview is not null ? await File.ReadAllBytesAsync(preview, ct).ConfigureAwait(false) : null;
        }, ct);
    }

    public Task<SampleSet> SampleAsync(BatchPlan plan, IReadOnlyList<string> paths, IProgress<BatchProgress>? progress, CancellationToken ct)
    {
        var requested = paths.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal);
        if (requested.Count > 5) throw new ArgumentException("Quick Sample accepts up to five images.");
        return Task.Run(async () =>
        {
            using var cpuLimit = WorkerCpuLimit.Create(plan.Settings.MaxCpuCores);
            int cpuBudget = WorkerCpuBudget(plan.Settings, cpuLimit);
            long memoryBudget = WorkerMemoryBudget.Get(plan.Settings.Background);
            var rows = plan.Rows.Where(x => plan.Images.ContainsKey(x.Path) && x.Action != "Skip"
                && (requested.Count == 0 || requested.Contains(x.Path))).Take(5).ToArray();
            var items = plan.Inventory.Items.ToDictionary(x => x.FilePath);
            var result = new List<SampleItem>();
            var temp = new TemporaryDirectory();
            try
            {
                await using var worker = new WorkerClient(plan.Settings.Background, cpuLimit: cpuLimit);
                foreach (var row in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    int completed = result.Count;
                    progress?.Report(new("Sampling", completed, rows.Length, row.Path));
                    Action<string, string?>? reportPhase = progress is null ? null : (phase, originalPreview) =>
                    {
                        string? stage = phase switch
                        {
                            "readSource" => "Reading and decoding the original",
                            "sourcePreview" => "Rendering the original preview",
                            "sourcePreviewReady" when originalPreview is not null => "Original preview ready",
                            "processCandidates" => "Processing output candidates",
                            "candidatePreview" => "Rendering an output preview",
                            _ => null
                        };
                        if (stage is not null) progress.Report(new(stage, completed, rows.Length, row.Path) { OriginalPreview = originalPreview });
                    };
                    var image = plan.Images[row.Path];
                    var sourceImage = new SampleImageInfo(image.Format, image.Width, image.Height);
                    try
                    {
                        int codecThreads = 1;
                        if (UsesJxl(row, plan.Profile))
                        {
                            long estimate = EstimateCodecMemory(row, image, plan.Profile, memoryBudget);
                            codecThreads = (int)Math.Min(cpuBudget, 1 + (memoryBudget - estimate) / ExtraCodecThreadMemory);
                        }
                        var e = await EvaluateAsync(plan, row, items[row.Path], worker, temp, true, codecThreads, ct, reportPhase);
                        var winner = e.Decision.Winner;
                        result.Add(new(row.Path, e.SourcePreview, winner?.Preview, row.Bytes,
                            winner?.Bytes ?? 0, Explain(e, row.Bytes, preview: true), e.Alternative?.Preview, e.Alternative?.Bytes)
                        {
                            SourceImage = sourceImage,
                            OutputImage = winner is null ? null : new(winner.Format, winner.Width, winner.Height),
                            AlternativeImage = e.Alternative is { } alternate ? new(alternate.Format, alternate.Width, alternate.Height) : null
                        });
                    }
                    catch (Exception ex) when (FileError(ex))
                    {
                        result.Add(new(row.Path, null, null, row.Bytes, 0, ex.Message, null, null) { SourceImage = sourceImage });
                    }
                }
                if (rows.Length > 0) progress?.Report(new("Sampling", result.Count, rows.Length, ""));
                return new SampleSet(temp, result);
            }
            catch { temp.Dispose(); throw; }
        }, ct);
    }
}
