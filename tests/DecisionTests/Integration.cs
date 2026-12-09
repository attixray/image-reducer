using System.Buffers.Binary;
using System.Security.Cryptography;
using ImageReducer.Batch;
using ImageReducer.Batch.Files;

internal static class Integration
{
    private static readonly byte[] Jpeg = Convert.FromBase64String("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAYEBAUEBAYFBQUGBgYHCQ4JCQgICRINDQoOFRIWFhUSFBQXGiEcFxgfGRQUHScdHyIjJSUlFhwpLCgkKyEkJST/2wBDAQYGBgkICREJCREkGBQYJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCT/wAARCAAwAEADASIAAhEBAxEB/8QAFwABAQEBAAAAAAAAAAAAAAAABAUGCP/EACcQAAAEBAUFAQEAAAAAAAAAAAECAwQAESExEhMiI5EkYbHB4VKh/8QAGQEBAQADAQAAAAAAAAAAAAAABAYBBQgH/8QAKhEAAAMECAcBAAAAAAAAAAAAAgQRAAESIQMTMUFRYXGBYnOiscHR8ML/2gAMAwEAAhEDEQA/AOdm7O2lrx8hZGMziOQU3cp5BxMIc3Z20tePkLIxmcRyCm7lPIOJhHoNbFRBcizwXHhH23xAWNztaeVlIwbSxaWIOIPcKBvl4dxVOf7LfxDyspGDaWLSxBxB7hQN8vDuKpz/AGW/iD0xmBw5pZle7lp0+H78qaVPvbTyoYygGampWxy09wojKZB20Ddi0HmkPKhjKAZqalbHLT3CiMpkHbQN2LQeaQSlMxvFNZa3aj86XNQFjVn3pp6TCRR6cQpcFJj5hTdnbS64+Q9JhpHpxClwUmPmFN2dtLrj5BK2AQZJsn4B2e1AWN5tlG7O2lrx8hZGMzjsFN3KeQcTCHN2dtLXj5CyMZnHYKbuU8g4mEZrYqILkWeC48I+2+PPhY3O1p5WUjBtLFpYg4g9woG+Xh3FU5/st/EPKykYNpYtLEHEHuFA3y8O4qnP9lv4g9MZgcO6zK93LTp8PoCppU+9tPKhjKAZqalZyOWnuFEZTIIZaBuxaDzSHlQxlAM1NSs5HLT3CiMpkEMtA3YtB5pBaU1G8U1lrdqPzpc1AWNIn3pgJMZFHpxClwUmIf2Et2dtLrj5FBJjpHpxClwUmPmEt2dtLrj5BK2EQZJsn4B2e1AWN5tlG7O2lrx8hZGMziOQU3cp5BxMIc3Z20tePkLIxmcRyCm7lPIOJhGa2KiC5FnguPCPtvjz2WNztaeVlI4bSxaWIOIPcKBvl4dxVOf7LfxDyspGDaWLSxBxB7hQN8vDuKpz/Zb+IPTGIHDusyvdy06fD6AqaVPvbTyoYygGampWxy09wojKZB20Ddi0HmkPKhjKAZqalbHLT3CiMpkEMtA3YtB5pBKU1G8U1lrdqPzpc1AWNIn3pgJMNI9OIUuCkxD+wluztpdcfIoJMJEHpxClwUmPmEt2dtLrj5BK2AQZJsn4B2e1AWN5t//Z");
    public static async Task RunAsync(int? maxCpuCores, bool exerciseRecycleBin)
    {
        using var fixture = new TemporaryDirectory();
        var sources = Path.Combine(fixture.Path, "源 képek");
        Directory.CreateDirectory(sources);
        var file = Path.Combine(sources, "tó.jpeg");
        await File.WriteAllBytesAsync(file, Jpeg);
        await VerifyDeferredContentChecksAsync(fixture.Path);
        await VerifySkippedVideosAsync(fixture.Path);
        await PngIntegration.RunAsync(fixture.Path);
        var digest = SHA256.HashData(Jpeg);
        var engine = new BatchEngine(Path.Combine(fixture.Path, "journal"));
        var copy = new BatchSettings { Mode = "copy", Sources = [file], OutputFolder = Path.Combine(fixture.Path, "output"),
            PreventSleep = false, MaxCpuCores = maxCpuCores };
        var archive = Presets.All.Single(x => x.Name == "Lossless JXL Archive") with { ForceFormat = true, JxlEffort = 3 };
        await VerifySystemDefaultMoveAsync(fixture.Path, engine, archive);
        await VerifyUnchangedGroupAsync(fixture.Path, engine, archive with { ForceFormat = false });
        await VerifyCheckedSourcesAsync(fixture.Path, engine, archive);
        await VerifyStreamingReviewAsync(fixture.Path, engine, archive);
        if (OperatingSystem.IsWindows()) await VerifyStreamingReviewAsync(fixture.Path, engine, archive, move: true);
        var plan = await engine.ScanAsync(copy, archive, null, default);
        var row = plan.Rows.Single();
        Check(row.Action == "Process" && row.Width == 64 && row.Height == 48, "Unicode input inspection: " + row.Reason);
        Check(!Directory.Exists(copy.OutputFolder), "Scan wrote to output.");
        try { await engine.RunAsync(plan, false, null, default); throw new Exception("Missing approval check."); }
        catch (InvalidOperationException) { }
        long sampleBytes;
        string preview;
        byte[] fullPreviewDigest;
        using (var sample = await engine.SampleAsync(plan, [file], null, default))
        {
            var it = sample.Items.Single();
            Check(File.Exists(it.SourcePreview) && File.Exists(it.OutputPreview), "Two sample PNGs: " + it.Decision);
            Check(it.SourceImage == new SampleImageInfo("jpeg", 64, 48) && it.OutputImage == new SampleImageInfo("jxl", 64, 48),
                "Sample facts should describe the encoded file, including its actual format.");
            Check(it.OutputIsLossless && !it.AlternativeIsLossless, "The verified reversible winner must be marked lossless.");
            preview = it.OutputPreview!;
            fullPreviewDigest = SHA256.HashData(File.ReadAllBytes(preview));
            sampleBytes = it.OutputBytes;
            Check(it.AlternativeBytes is null && it.AlternativePreview is null, "Quick Sample duplicated the full-size winner.");
            Check(!Directory.Exists(copy.OutputFolder), "Sample wrote to destination.");
        }
        Check(!File.Exists(preview), "Sample did not remove its private preview.");
        var converted = await engine.RunAsync(plan, true, null, default);
        var output = converted.Rows.Single();
        Check(output.Outcome == "Published" && output.Destination?.EndsWith(".jxl") == true, "JXL publication: " + output.Reason);
        Check(new FileInfo(output.Destination!).Length == sampleBytes, "Sample and run disagree on bytes.");
        var copiedSourceDigest = SHA256.HashData(await File.ReadAllBytesAsync(file));
        Check(digest.SequenceEqual(copiedSourceDigest), "Original changed during copy.");
        try { await engine.RunAsync(plan, true, null, default); throw new Exception("Reused an approval."); }
        catch (InvalidOperationException) { }
        var restore = copy with { Sources = [output.Destination!], OutputFolder = Path.Combine(fixture.Path, "restored") };
        var jpegPlan = await engine.ScanAsync(restore, archive with { OutputFormat = "jpeg" }, null, default);
        using (var sample = await engine.SampleAsync(jpegPlan, [output.Destination!], null, default))
            Check(sample.Items.Single().OutputIsLossless, "Verified JPEG restoration must be marked lossless.");
        var restored = (await engine.RunAsync(jpegPlan, true, null, default)).Rows.Single();
        Check(restored.Outcome == "Published" && File.ReadAllBytes(restored.Destination!).SequenceEqual(Jpeg), "Byte-exact JPEG round trip: " + restored.Reason);
        var optional = archive with { Resolution = "resize", WidthLimit = 32, HeightLimit = 32, JxlQuality = 80, OriginalSavings = 0, FullSavings = null };
        var optionalSettings = copy with { OutputFolder = Path.Combine(fixture.Path, "optional") };
        var optionalPlan = await engine.ScanAsync(optionalSettings, optional, null, default);
        string alternativePreview;
        using (var sample = await engine.SampleAsync(optionalPlan, [file], null, default))
        {
            var it = sample.Items.Single();
            Check(File.Exists(it.OutputPreview) && PreviewSize(it.OutputPreview!) == (32, 24), "Optional resize did not win: " + it.Decision);
            Check(it.AlternativeBytes == sampleBytes && File.Exists(it.AlternativePreview), "Full-size alternative bytes or preview missing: " + it.Decision);
            Check(it.OutputImage == new SampleImageInfo("jxl", 32, 24) && it.AlternativeImage == new SampleImageInfo("jxl", 64, 48),
                "Sample facts must follow the selected and unresized candidates.");
            Check(!it.OutputIsLossless && it.AlternativeIsLossless, "The lossless flag must follow the displayed candidate.");
            alternativePreview = it.AlternativePreview!;
            Check(fullPreviewDigest.SequenceEqual(SHA256.HashData(File.ReadAllBytes(alternativePreview))), "Alternative preview differs from the full-size output.");
            Check(!Directory.Exists(optionalSettings.OutputFolder), "Sample with alternative wrote to destination.");
        }
        Check(!File.Exists(alternativePreview), "The private alternative preview remained after disposal.");
        var gatedSettings = optionalSettings with { OutputFolder = Path.Combine(fixture.Path, "pixel-threshold") };
        var gatedResize = optional with { MinimumPixelReductionEnabled = true, MinimumPixelReduction = 75 };
        const string pixelThresholdReason = "would not drop by more than 75%";
        var gatedPlan = await engine.ScanAsync(gatedSettings, gatedResize, null, default);
        Check(gatedPlan.Rows.Single() is { PlannedWidth: 64, PlannedHeight: 48 } gatedRow &&
            gatedRow.Reason.Contains("would not reduce the pixel count by more than 75%", StringComparison.Ordinal),
            "Review must keep full resolution when the resize exactly meets the pixel threshold.");
        using (var sample = await engine.SampleAsync(gatedPlan, [file], null, default))
            Check(sample.Items.Single() is { OutputImage: { Width: 64, Height: 48 }, AlternativePreview: null } gatedSample &&
                gatedSample.Decision.Contains(pixelThresholdReason, StringComparison.Ordinal),
                "Compare must explain the gated resize and show the full-resolution candidate.");
        var gatedOutput = (await engine.RunAsync(gatedPlan, true, null, default)).Rows.Single();
        Check(gatedOutput.Outcome == "Published" && gatedOutput.OutputBytes == sampleBytes &&
            gatedOutput.Reason.Contains(pixelThresholdReason, StringComparison.Ordinal),
            "The batch must agree with the Compare preview for the pixel threshold.");
        foreach (var allowed in new[] { gatedResize with { MinimumPixelReduction = 74 }, gatedResize with { RequireLimits = true } })
        {
            var allowedPlan = await engine.ScanForSampleAsync(optionalSettings, allowed, null, default);
            Check(allowedPlan.Rows.Single() is { PlannedWidth: 32, PlannedHeight: 24 },
                "Review must plan a resize above the pixel threshold or with required limits.");
            using var sample = await engine.SampleAsync(allowedPlan, [file], null, default);
            Check(sample.Items.Single() is { OutputImage: { Width: 32, Height: 24 } } resized &&
                !resized.Decision.Contains(pixelThresholdReason, StringComparison.Ordinal),
                "The worker must resize above the pixel threshold or with required limits.");
        }
        foreach (var (profile, expected) in new[]
        {
            (archive with { AllowLossyFullJxl = true, JxlQuality = 90 }, true),
            (archive with { AllowLossyFullJxl = true, JxlQuality = 100 }, false),
            (archive with { AllowLossyFullJxl = true, JxlQuality = 90, OutputFormat = "original" }, false),
            (optional with { AllowLossyFullJxl = true, JxlQuality = 100 }, false)
        })
        {
            var riskPlan = await engine.ScanAsync(optionalSettings, profile, null, default);
            Check(riskPlan.Risks.Any(risk => risk.StartsWith("Pixel encoding may be lossy.", StringComparison.Ordinal)) == expected &&
                riskPlan.RiskGroups.Any(group => group.Title == "Possible lossy encoding") == expected,
                "Review summary and file filters must agree about lossy encoding.");
        }
        var fullWinner = await engine.ScanAsync(optionalSettings, optional with { OriginalSavings = 100 }, null, default);
        using (var sample = await engine.SampleAsync(fullWinner, [file], null, default))
        {
            var it = sample.Items.Single();
            Check(it.OutputBytes == sampleBytes && File.Exists(it.OutputPreview) && PreviewSize(it.OutputPreview!) == (64, 48),
                "Full-size output did not win against an insufficient resize: " + it.Decision);
            Check(it.AlternativeBytes is null && it.AlternativePreview is null, "Quick Sample offered the rejected resized file as unresized.");
        }
        var estimateSettings = copy with { OutputFolder = Path.Combine(fixture.Path, "fast-savings-estimate") };
        var estimateProfile = optional with { FastSavingsEstimate = true, JxlEffort = 6, FullSavings = 100 };
        var estimatePlan = await engine.ScanAsync(estimateSettings, estimateProfile, null, default);
        const string estimateSkipped = "Fast savings estimate skipped the resized JPEG XL";
        Check(estimatePlan.Risks.Any(risk => risk.Contains("15% margin", StringComparison.Ordinal)),
            "Review did not describe the active estimate margin.");
        using (var sample = await engine.SampleAsync(estimatePlan, [file], null, default))
        {
            var it = sample.Items.Single();
            Check(it.OutputImage is { Width: 64, Height: 48 } && it.Decision.Contains(estimateSkipped, StringComparison.Ordinal),
                "Compare did not explain why it kept the verified full-resolution output.");
        }
        var uncheckedEstimate = estimateProfile with { OriginalSavings = 100, OriginalSavingsEnabled = false, FullSavingsEnabled = false };
        var uncheckedPlan = await engine.ScanAsync(estimateSettings, uncheckedEstimate, null, default);
        using (var sample = await engine.SampleAsync(uncheckedPlan, [file], null, default))
        {
            var it = sample.Items.Single();
            Check(it.OutputImage is { Width: 32, Height: 24 } && !it.Decision.Contains(estimateSkipped, StringComparison.Ordinal),
                "Fast estimation must ignore the percentages stored in unchecked savings goals.");
        }
        var estimatedResult = (await engine.RunAsync(estimatePlan, true, null, default)).Rows.Single();
        Check(estimatedResult.Outcome == "Published" && estimatedResult.Reason.Contains(estimateSkipped, StringComparison.Ordinal),
            "The batch did not report the same estimated choice as Compare.");
        var mandatoryEstimatePlan = await engine.ScanAsync(estimateSettings with { OutputFolder = Path.Combine(fixture.Path, "mandatory-jxl") },
            estimateProfile with { RequireLimits = true }, null, default);
        using (var sample = await engine.SampleAsync(mandatoryEstimatePlan, [file], null, default))
        {
            var it = sample.Items.Single();
            Check(it.OutputImage is { Width: 32, Height: 24 } && !it.Decision.Contains(estimateSkipped, StringComparison.Ordinal),
                "A mandatory JPEG XL resize was gated by the estimate.");
        }
        var resize = archive with { Resolution = "resize", WidthLimit = 32, HeightLimit = 32, RequireLimits = true, OutputFormat = "jpeg", JpegQuality = 85 };
        var resizedPlan = await engine.ScanAsync(copy with { OutputFolder = Path.Combine(fixture.Path, "smaller") }, resize, null, default);
        using (var sample = await engine.SampleAsync(resizedPlan, [file], null, default))
        {
            var it = sample.Items.Single();
            Check(it.AlternativeBytes is null && it.AlternativePreview is null, "Quick Sample offered a full-size file despite mandatory limits.");
        }
        var small = (await engine.RunAsync(resizedPlan, true, null, default)).Rows.Single();
        Check(small.Outcome == "Published", "Resized JPEG: " + small.Reason);
        var checkPlan = await engine.ScanAsync(copy with { Sources = [small.Destination!], OutputFolder = Path.Combine(fixture.Path, "unused") }, archive, null, default);
        Check(checkPlan.Rows.Single().Width == 32 && checkPlan.Rows.Single().Height == 24, "Expected 32 × 24 JPEG.");
        var move = copy with { Mode = "move", PermanentDelete = true, OutputFolder = Path.Combine(fixture.Path, "stale") };
        var stale = await engine.ScanAsync(move, archive, null, default);
        await File.AppendAllTextAsync(file, "changed after approval");
        var refused = (await engine.RunAsync(stale, true, null, default)).Rows.Single();
        Check(refused.Outcome is "Failed" or "Skipped" && File.Exists(file) && refused.Destination == null, "Changed original was published or removed.");
        var reportPath = Path.Combine(fixture.Path, "results.csv");
        converted.ExportCsv(reportPath);
        Check(File.ReadAllText(reportPath).Contains("Published"), "CSV missing outcome.");
        var mixed = Directory.CreateDirectory(Path.Combine(fixture.Path, "mixed"));
        for (var n = 0; n < 6; n++) File.WriteAllBytes(Path.Combine(mixed.FullName, $"photo-{n}.jpg"), Jpeg);
        File.Copy(small.Destination!, Path.Combine(mixed.FullName, "smaller.jpg"));
        var note = Path.Combine(mixed.FullName, "notes.txt");
        File.WriteAllText(note, new string('!', 500));
        File.WriteAllBytes(Path.Combine(mixed.FullName, "damaged.jpg"), [0xff, 0xd8, 0xff]);
        var mixedOutput = Path.Combine(fixture.Path, "batch");
        var mixedSettings = copy with { Sources = [mixed.FullName], OutputFolder = mixedOutput, Background = true };
        var mixedProfile = archive with { TransferOtherFiles = true };
        var multiple = await engine.ScanAsync(mixedSettings, mixedProfile, null, default);
        var samplePaths = new[] { Path.Combine(mixed.FullName, "photo-0.jpg"), Path.Combine(mixed.FullName, "photo-1.jpg") };
        var readyPreviews = new List<string>();
        var progress = new ProgressRecorder(update =>
        {
            if (update.OriginalPreview is not { } path) return;
            using var previewFile = File.OpenRead(path);
            Span<byte> signature = stackalloc byte[8];
            previewFile.ReadExactly(signature);
            Check(signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "Original preview was reported before its PNG was readable.");
            readyPreviews.Add(path);
        });
        using (var sample = await engine.SampleAsync(multiple, samplePaths, progress, default))
        {
            Check(sample.Items.Count == 2 && sample.Items.All(item => File.Exists(item.SourcePreview) && File.Exists(item.OutputPreview)),
                "Two-photo Quick Sample did not produce all previews.");
            Check(readyPreviews.SequenceEqual(sample.Items.Select(item => item.SourcePreview)), "Live previews did not match the final source previews.");
            string[] stages = ["Sampling", "Reading and decoding the original", "Rendering the original preview",
                "Original preview ready", "Processing output candidates", "Rendering an output preview"];
            var expected = sample.Items.SelectMany((item, done) => stages.Select(stage => new BatchProgress(stage, done, 2, item.Path)
                { OriginalPreview = stage == "Original preview ready" ? item.SourcePreview : null }))
                .Append(new("Sampling", 2, 2, ""));
            Check(progress.Updates.SequenceEqual(expected), "Quick Sample phases or completed counts were unexpected: " +
                string.Join(", ", progress.Updates));
        }
        var pause = new BatchRunControl();
        var paused = new TaskCompletionSource<BatchProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseRequested = false;
        var runningProgress = new ProgressRecorder(update =>
        {
            if (!pauseRequested && update.Sizes is { OutputBytes: > 0 })
            {
                pauseRequested = true;
                pause.Pause();
            }
            if (update.Stage == "Paused") paused.TrySetResult(update);
        });
        var running = engine.RunAsync(multiple, true, runningProgress, default, pause);
        try
        {
            var atPause = await paused.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(!running.IsCompleted && atPause.Done < atPause.Total && atPause.Sizes is { ProcessedInputBytes: > 0, OutputBytes: > 0 },
                "Pausing must keep the work already completed and leave a pending batch.");
            Check(Directory.EnumerateFiles(mixedOutput).Count() == 1, "A second file started publishing while paused.");
        }
        finally { pause.Resume(); }
        var mixedReport = await running;
        Check(mixedReport.Rows.Count == 9 && mixedReport.Rows.Count(r => r.Outcome == "Published") == 8 &&
            Directory.GetFiles(mixedOutput, "*.jxl").Length == 7, "Mixed-source batch failed: " + string.Join(" | ", mixedReport.Rows.Select(r => r.Reason)));
        Check(mixedReport.Volumes.Single().NetNow == -mixedReport.Rows.Sum(r => r.OutputBytes), "Copy accounting changed the original volume usage.");
        var publishedRows = mixedReport.Rows.Where(r => r.Outcome == "Published").ToArray();
        var average = publishedRows.Where(r => r.Path != note).Average(r => (double)r.OutputBytes / r.SourceBytes);
        var sizes = runningProgress.Updates.Last().Sizes!;
        Check(multiple.TotalInputBytes == publishedRows.Sum(r => r.SourceBytes) && sizes.ProcessedInputBytes == multiple.TotalInputBytes &&
            sizes.OutputBytes == publishedRows.Sum(r => r.OutputBytes) &&
            sizes.AverageRelativeOutputSize is { } relative && Math.Abs(relative - average) < 1e-10,
            "The final live totals or the per-image mean do not match the published files.");
        var activity = runningProgress.Updates.Select(update => update.FileActivity)
            .OfType<BatchFileActivity>().Where(file => file.State == "Published").ToLookup(file => file.Plan.Path);
        Check(publishedRows.All(row => activity[row.Path].Any(file => file.OutputBytes == row.OutputBytes &&
            file.Plan.Bytes == row.SourceBytes && file.ReplacementPath is null)),
            "Every published Copy result must report its actual output bytes and preserve the source menu path.");

        var abortFolder = Path.Combine(fixture.Path, "abort");
        var abortPlan = await engine.ScanAsync(mixedSettings with { OutputFolder = abortFolder }, mixedProfile, null, default);
        pause.Pause();
        using var abort = new CancellationTokenSource();
        var pausedBeforeStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abortProgress = new ProgressRecorder(update => { if (update.Stage == "Paused") pausedBeforeStart.TrySetResult(); });
        var aborting = engine.RunAsync(abortPlan, true, abortProgress, abort.Token, pause);
        try { await pausedBeforeStart.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
        finally { abort.Cancel(); }
        var aborted = await aborting.WaitAsync(TimeSpan.FromSeconds(15));
        Check(aborted.Canceled && !Directory.Exists(abortFolder) && abortProgress.Updates.Last() is { Done: 0, Sizes.OutputBytes: 0 },
            "Aborting while paused should stop the batch without publishing any pending files.");

        var keepPlan = await engine.ScanAsync(copy with { Sources = [samplePaths[0]], Mode = "inplace" },
            archive with { ForceFormat = false, OutputFormat = "original" }, null, default);
        var keepProgress = new ProgressRecorder();
        var kept = (await engine.RunAsync(keepPlan, true, keepProgress, default)).Rows.Single();
        Check(kept.Outcome == "Kept" && keepProgress.Updates.Last().Sizes == new BatchSizeStatistics(kept.SourceBytes, kept.SourceBytes, 1),
            "An unchanged in-place image should count as a full-size output.");
        Check(keepProgress.Updates.Last().FileActivity is { State: "Kept" } keptActivity &&
            keptActivity.OutputBytes == kept.SourceBytes && keptActivity.ReplacementPath is null,
            "An unchanged in-place item must report its original size for the Size % display.");
        var bin = Directory.CreateDirectory(Path.Combine(fixture.Path, "simulated-recycle-bin")).FullName;
        var simulatedRecycle = new DestinationRecycler(_ => RecycleAvailability.Available, async (path, previous) =>
        {
            var current = await FileSnapshot.CaptureAsync(path, default);
            Check(previous.Matches(current), "The recycle adapter was asked to remove a changed destination.");
            File.Move(path, Path.Combine(bin, Path.GetFileName(path)));
            return new(true);
        });
        var simulatedEngine = new BatchEngine(Path.Combine(fixture.Path, "simulated-recycle-journal"), simulatedRecycle);
        await VerifyCollisionsAsync(fixture.Path, simulatedEngine, archive);
        Check(Directory.GetFiles(bin).Length == 3, "The previous destination files did not reach the simulated bin.");
        await VerifyCollisionQueueAsync(fixture.Path, simulatedEngine, archive, early: true);
        await VerifyCollisionQueueAsync(fixture.Path, simulatedEngine, archive, early: false);
        if (OperatingSystem.IsWindows()) await VerifyCollisionQueueAsync(fixture.Path, simulatedEngine, archive, early: false, move: true);
        await VerifyDirectStageAsync(fixture.Path, simulatedEngine, archive);
        await VerifyDeferredOverwriteAsync(fixture.Path, simulatedEngine, archive);
        var interruptedRecycle = new DestinationRecycler(_ => RecycleAvailability.Available, (path, _) =>
        {
            File.Move(path, Path.Combine(bin, "unconfirmed-" + Path.GetFileName(path)));
            return Task.FromResult(new RecycleResult(false, "Recycle confirmation was interrupted."));
        });
        var interruptedEngine = new BatchEngine(Path.Combine(fixture.Path, "interrupted-recycle-journal"), interruptedRecycle);
        var collisionOutput = Path.Combine(fixture.Path, "collision-output");
        var interruptedSettings = copy with { Sources = [Path.Combine(fixture.Path, "collision-source", "a.jpg")],
            OutputFolder = collisionOutput };
        var restoredTarget = Path.Combine(collisionOutput, "a.jxl");
        var beforeInterruption = await File.ReadAllBytesAsync(restoredTarget);
        var interruptedPlan = await interruptedEngine.ScanAsync(interruptedSettings, archive, null, default);
        var interrupted = (await interruptedEngine.RunAsync(interruptedPlan, true, null, default, null,
            (_, _) => Task.FromResult(DestinationCollisionChoice.OverwriteThis))).Rows.Single();
        var afterInterruption = await File.ReadAllBytesAsync(restoredTarget);
        Check(interrupted.Outcome == "Failed" && interrupted.DestinationRecycledBytes == 0 &&
            File.Exists(interrupted.Path) && beforeInterruption.SequenceEqual(afterInterruption),
            "An unconfirmed recycle did not restore the verified previous destination. " + interrupted.Reason);
        if (OperatingSystem.IsWindows()) await VerifyPermanentOverwritesAsync(fixture.Path, archive);
        Console.WriteLine("Collision choices, run-local decisions, checked-only review, stale target protection, simulated recycling and recovery passed.");

        if (exerciseRecycleBin && OperatingSystem.IsWindows())
        {
            var recycleDirectory = Environment.GetEnvironmentVariable("IMAGE_REDUCER_TEST_RECYCLE_DIRECTORY") ?? fixture.Path;
            var recycleUnavailable = WindowsRecycle.UnavailableReason(Path.GetFullPath(recycleDirectory));
            Check(recycleUnavailable is null, "The opt-in recycle test requires a recyclable Windows volume. " + recycleUnavailable);
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(recycleDirectory), $"ImageReducer.CollisionTest-{Guid.NewGuid():N}")).FullName;
            try { await VerifyCollisionsAsync(folder, new BatchEngine(Path.Combine(folder, "journal")), archive); }
            finally { Directory.Delete(folder, recursive: true); }
            Console.WriteLine("Windows Shell confirmed recycling of all three previous destinations.");
        }
        Console.WriteLine("Worker integration passed: publication, previews, restore, pause, resume, abort and live size statistics.");
    }

    private static async Task VerifyUnchangedGroupAsync(string root, BatchEngine engine, ProcessingProfile profile)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "unchanged-group")).FullName;
        var photo = Path.Combine(source, "paired.jpg");
        var sidecar = photo + ".xmp";
        await File.WriteAllBytesAsync(photo, Jpeg);
        await File.WriteAllTextAsync(sidecar, "companion data");
        var settings = new BatchSettings { Sources = [source], OutputFolder = Path.Combine(root, "unchanged-copy"), PreventSleep = false };
        var plan = await engine.ScanAsync(settings, profile, null, default);
        Check(plan.Rows.Count == 2 && plan.Rows.All(r => r.Action == "Transfer"), "Expected an unchanged photo and companion.");
        using (var sample = await engine.SampleAsync(plan, [photo], null, default))
        {
            var item = sample.Items.Single();
            Check(File.Exists(item.SourcePreview) && item.OutputPreview == item.SourcePreview && item.AlternativePreview is null,
                "Unchanged transfer preview must show the original on both sides.");
            Check(!item.OutputIsLossless, "An unchanged original must not be labeled as a lossless conversion.");
        }
        var copied = await engine.RunAsync(plan, true, null, default);
        Check(copied.Rows.Count == 2 && copied.Rows.All(r => r.Outcome == "Published") &&
            File.ReadAllBytes(copied.Rows.Single(r => r.Path == photo).Destination!).SequenceEqual(Jpeg) &&
            File.ReadAllText(copied.Rows.Single(r => r.Path == sidecar).Destination!) == "companion data", "Unchanged group failed to copy intact.");

        // Keep the end marker so the header and container pass review despite a truncated entropy scan.
        byte[] truncated = [.. Jpeg[..^16], 0xff, 0xd9];
        await File.WriteAllBytesAsync(photo, truncated);
        var move = await engine.ScanAsync(settings with { Mode = "move", PermanentDelete = true,
            OutputFolder = Path.Combine(root, "damaged-move") }, profile, null, default);
        Check(move.Rows.All(r => r.Action == "Transfer"), "The valid header should pass review before the full decode.");
        var rejected = await engine.RunAsync(move, true, null, default);
        Check(rejected.Rows.Count == 2 && rejected.Rows.All(r => r.Outcome == "Failed" && r.Destination is null) &&
            File.ReadAllBytes(photo).SequenceEqual(truncated) && File.Exists(sidecar), "A damaged primary allowed its group to move.");
    }

    private static async Task VerifyCheckedSourcesAsync(string root, BatchEngine engine, ProcessingProfile profile)
    {
        var source = Path.Combine(root, "checked-source");
        var nested = Directory.CreateDirectory(Path.Combine(source, "nested")).FullName;
        var ignoredFolder = Directory.CreateDirectory(Path.Combine(source, "unchecked")).FullName;
        var selected = Path.Combine(nested, "photo.jpg");
        var uncheckedSibling = Path.Combine(nested, "photo.jxl");
        var uncheckedNested = Path.Combine(ignoredFolder, "unchecked.jpg");
        var companion = selected + ".xmp";
        var explicitUnchecked = Path.Combine(root, "unchecked-explicit.jpg");
        foreach (var path in new[] { selected, uncheckedSibling, uncheckedNested, explicitUnchecked })
            await File.WriteAllBytesAsync(path, Jpeg);
        using var locked = new FileStream(uncheckedNested, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var settings = new BatchSettings
        {
            Sources = [source, explicitUnchecked], IncludedPaths = [selected], Recursive = true,
            OutputFolder = Path.Combine(root, "checked-output")
        };
        var progress = new ProgressRecorder();
        var plan = await engine.ScanAsync(settings, profile, progress, default);
        var row = plan.Rows.Single();
        Check(row.Path == selected && row.Action == "Process" && row.ProposedOutput == Path.Combine("nested", "photo.jxl"),
            "The checked file was not planned with its original relative directory.");
        Check(progress.Updates.Where(update => update.Stage == "Discovering").Select(update => update.Done).DefaultIfEmpty().Max() == 1 &&
            !progress.Updates.Any(update => update.Path == ignoredFolder || update.Path == uncheckedNested || update.Path == explicitUnchecked),
            "Review visited an unchecked file or an unrelated subdirectory.");
        Check(plan.Inventory.Directories.Select(dir => dir.Path).ToHashSet().SetEquals([source, nested]),
            "Review did not preserve the checked file's directory chain.");

        var inplace = await engine.ScanAsync(settings with { Mode = "inplace", PermanentDelete = true }, profile, null, default);
        Check(inplace.Rows.Single().ProposedOutput == Path.Combine("nested", "photo.jpg.jxl"),
            "An unchecked input name could be overwritten by in-place conversion.");

        await File.WriteAllTextAsync(companion, "unchecked companion");
        using var lockedCompanion = new FileStream(companion, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var withCompanion = await engine.ScanAsync(settings, profile, null, default);
        Check(withCompanion.Rows.Single().Action == "Skip" && withCompanion.Inventory.Items.Single().FilePath == selected,
            "The unchecked sidecar was added to the plan or its selected image was not protected.");

        var noSelection = await engine.ScanAsync(settings with { IncludedPaths = [] }, profile, null, default);
        Check(noSelection.Rows.Count == 0 && noSelection.Inventory.Directories.Count == 0,
            "An empty explicit selection scanned the source folders.");

        var unavailable = Path.Combine(source, "vanished", "missing.jpg");
        var review = engine.BeginReview(settings with { IncludedPaths = [selected, unavailable, selected] }, profile, null, default);
        await review.Plan;
        var runProgress = new ProgressRecorder();
        var report = await engine.RunAsync(review, true, runProgress, default);
        Check(review.SelectedFileCount == 2 && runProgress.Updates.All(update => update.Total == 2) &&
            runProgress.Updates.Last() is { Done: 2, Skipped: 2 } &&
            report.Rows.Any(result => result.Path == unavailable && result.Outcome == "Skipped"),
            "Each unique selected path must be counted, including a file no longer reachable during review.");
    }

    private static async Task VerifyStreamingReviewAsync(string root, BatchEngine engine, ProcessingProfile profile, bool move = false)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, move ? "stream-move-source" : "stream-copy-source")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, move ? "stream-move-output" : "stream-copy-output")).FullName;
        string[] photos = ["collection.ready.jpg", "collection.conflict.jpg", "collection.twin.jpg", "collection.protected.jpg",
            "collection.twin.jpeg", "collection.later.jpg"];
        var inputs = photos.Take(5).Concat(Enumerable.Range(0, 61).Select(i => $"note-{i:D2}.txt")).Append(photos[^1])
            .Select(name => Path.Combine(source, name)).ToArray();
        foreach (var input in inputs)
        {
            if (Path.GetExtension(input) == ".jpg" || Path.GetExtension(input) == ".jpeg") await File.WriteAllBytesAsync(input, Jpeg);
            else await File.WriteAllTextAsync(input, "Unchecked by the file-handling policy.");
        }
        await File.WriteAllTextAsync(inputs[3] + ".xmp", "<xmp/>");
        var alias = Path.Combine(output, "collection.conflict.jxl");
        var readyOutput = Path.Combine(output, "collection.ready.jxl");
        bool hardLinked = !move && FilePaths.TryLinkRecoveryFile(inputs[^1], alias);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        using var unblockFirst = new ManualResetEventSlim();
        using var unblockLast = new ManualResetEventSlim();
        var firstFound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkingSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastFound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new BatchRunControl();
        bool firstPhasePublished = false;
        var scanProgress = new ProgressRecorder(update =>
        {
            if (update.Stage != "Discovering") return;
            if (update.Done == 1)
            {
                firstFound.TrySetResult();
                unblockFirst.Wait(timeout.Token);
            }
            if (update.Done == 2) checkingSecond.TrySetResult();
            if (update.Done == 66)
            {
                lastFound.TrySetResult();
                unblockLast.Wait(timeout.Token);
            }
        });
        var settings = new BatchSettings { Sources = [source], IncludedPaths = inputs, OutputFolder = output,
            Mode = move ? "move" : "copy", Background = true, PreventSleep = false };
        var review = engine.BeginReview(settings, profile with { TransferOtherFiles = false }, scanProgress, timeout.Token);
        var runProgress = new ProgressRecorder(update =>
        {
            if (!firstPhasePublished && !update.ScanInProgress && update.Done == 1 && File.Exists(readyOutput))
            {
                firstPhasePublished = true;
                control.Pause();
            }
            if (update.Stage == "Paused") paused.TrySetResult();
        });
        async Task WaitForDiscoveryAsync(Task gate)
        {
            if (await Task.WhenAny(gate, review.Plan).WaitAsync(timeout.Token) != review.Plan) return;
            await review.Plan;
            throw new InvalidOperationException("The scan completed before the test could hold it.");
        }
        int protectedCollisions = 0;
        Task<BatchReport>? running = null;
        try
        {
            await WaitForDiscoveryAsync(firstFound.Task);
            Check(!File.Exists(readyOutput) && File.Exists(inputs[0]), "Background review changed a file before approval.");
            running = engine.RunAsync(review, true, runProgress, timeout.Token, control, resolveCollision: (collision, _) =>
            {
                Check(!collision.CanOverwrite && collision.OverwriteUnavailable?.Contains("approved source") == true,
                    "An existing destination sharing a later source identity was offered for replacement.");
                protectedCollisions++;
                return Task.FromResult(DestinationCollisionChoice.SkipThis);
            });
            unblockFirst.Set();
            await paused.Task.WaitAsync(timeout.Token);
            Check(File.Exists(readyOutput) && (!move || !File.Exists(inputs[0])) && !checkingSecond.Task.IsCompleted,
                "Inspection continued before the pre-reviewed output was published or while conversion was paused.");
            control.Resume();
            await WaitForDiscoveryAsync(lastFound.Task);
            Check(File.Exists(Path.Combine(output, "collection.twin.jpg.jxl")) && File.Exists(Path.Combine(output, "collection.twin.jpeg.jxl")) &&
                !File.Exists(Path.Combine(output, "collection.later.jxl")) && !review.Plan.IsCompleted && protectedCollisions == 0,
                "Conversion must finish the compact batch before checking its 65th file, with late source aliases still protected.");
        }
        finally
        {
            unblockFirst.Set();
            unblockLast.Set();
            control.Resume();
        }
        var report = await running!.WaitAsync(timeout.Token);
        var plan = await review.Plan;
        Check(plan.Rows.Count == inputs.Length && plan.Rows.Single(row => row.Path == inputs[3]).Action == "Skip",
            "The streamed plan lost a checked input or failed to protect an unchecked companion.");
        Check(!report.Canceled && report.Rows.Count(row => row.Outcome == "Published") == photos.Length - (hardLinked ? 2 : 1) &&
            File.Exists(Path.Combine(output, "collection.twin.jpg.jxl")) && File.Exists(Path.Combine(output, "collection.twin.jpeg.jxl")) &&
            File.Exists(Path.Combine(output, "collection.later.jxl")) &&
            !File.Exists(Path.Combine(output, "collection.twin.jxl")), "The streamed batch lost outputs or assigned overlapping names.");
        var readyActivity = runProgress.Updates.Select(update => update.FileActivity)
            .Last(file => file?.Plan.Path == inputs[0] && file.State == "Published")!;
        Check(readyActivity.OutputBytes == new FileInfo(readyOutput).Length &&
            readyActivity.ReplacementPath == (move ? readyOutput : null),
            "The activity row should report its delivered size and follow the replacement only when Move disposed of the original.");
        Check(!runProgress.Updates.Any(update => update.Stage is "Discovering" or "Inspecting") &&
            runProgress.Updates.Last() is { ScanInProgress: false } final && final.TotalInputBytes == plan.TotalInputBytes,
            "Running conversion showed discovery or lost the final input size.");
        Check(runProgress.Updates.First().Total == inputs.Length &&
            runProgress.Updates.Any(update => update.ScanInProgress && update.Done < inputs.Length) &&
            runProgress.Updates.All(update => update.Total == inputs.Length && update.Done <= update.Total) &&
            runProgress.Updates.Last().Done == inputs.Length &&
            runProgress.Updates.Last().Skipped == report.Rows.Count(row => row.Outcome == "Skipped"),
            "Conversion progress must use the full checked selection throughout a streamed scan and include skipped files.");
        Check(protectedCollisions == (hardLinked ? 1 : 0) && (!hardLinked || File.ReadAllBytes(alias).SequenceEqual(Jpeg)),
            "The protected destination changed during streamed conversion.");
        Console.WriteLine($"Early {settings.Mode} approval alternated inspection and conversion in bounded batches.");
    }

    private static async Task VerifyCollisionsAsync(string root, BatchEngine engine, ProcessingProfile profile)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "collision-source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "collision-output")).FullName;
        var inputs = new List<string>();
        const string old = "Old output retained until an overwrite is approved.";
        var destinations = new List<string>();
        foreach (var name in new[] { "a", "b", "c" })
        {
            var path = Path.Combine(source, name + ".jpg");
            await File.WriteAllBytesAsync(path, Jpeg);
            inputs.Add(path);
            destinations.Add(Path.Combine(target, name + ".jxl"));
            await File.WriteAllTextAsync(destinations[^1], old);
        }
        var uncheckedFile = Path.Combine(source, "excluded.txt");
        var genuineSkip = Path.Combine(source, "selected.txt");
        await File.WriteAllTextAsync(uncheckedFile, "unchecked");
        await File.WriteAllTextAsync(genuineSkip, "selected but excluded by file-handling rules");
        var settings = new BatchSettings { Sources = [source], OutputFolder = target, ExcludedPaths = [uncheckedFile], Background = true, PreventSleep = false };
        profile = profile with { TransferOtherFiles = false };
        Task<BatchPlan> Plan() => engine.ScanAsync(settings, profile, null, default);
        var plan = await Plan();
        Check(plan.Rows.Count == 4 && plan.Rows.Single(r => r.Action == "Skip").Path == genuineSkip,
            "Unchecked files leaked into planned skip counts.");
        Check(plan.Rows.Where(row => row.Action == "Process").Select(row => row.ProposedOutput).Order().SequenceEqual(new[] { "a.jxl", "b.jxl", "c.jxl" }),
            "Pre-existing files changed the planned output names.");
        int prompts = 0;
        BatchReport skipReport;
        const string workerVariable = "IMAGEREDUCER_WORKER";
        var workerPath = Environment.GetEnvironmentVariable(workerVariable);
        try
        {
            // The plan is already inspected. None of the skipped collisions may start an encoder.
            Environment.SetEnvironmentVariable(workerVariable, Path.Combine(root, "unavailable-image-worker"));
            skipReport = await engine.RunAsync(plan, true, null, default, null, (collision, _) =>
            {
                Check(collision.OutputSizePending && collision.Existing?.Bytes == old.Length && destinations.Contains(collision.DestinationPath),
                    "The pre-encode prompt did not describe the existing destination.");
                return Task.FromResult(++prompts == 1 ? DestinationCollisionChoice.SkipThis : DestinationCollisionChoice.SkipAll);
            });
        }
        finally { Environment.SetEnvironmentVariable(workerVariable, workerPath); }
        Check(prompts == 2 && !skipReport.Canceled && skipReport.Rows.All(row => row.Outcome == "Skipped") &&
            inputs.All(File.Exists) && destinations.All(path => File.ReadAllText(path) == old), "Skip-this or run-local skip-all changed a file.");

        var alternateName = Path.Combine(target, "a.jpg");
        await File.WriteAllTextAsync(alternateName, old);
        var optionalNamePlan = await engine.ScanAsync(settings with { Sources = [inputs[0]] }, profile with { ForceFormat = false }, null, default);
        var optionalName = await engine.RunAsync(optionalNamePlan, true, null, default, null, (collision, _) =>
        {
            Check(!collision.OutputSizePending && collision.OutputBytes > 0,
                "The final name must be chosen by comparing candidates when either format is eligible.");
            return Task.FromResult(DestinationCollisionChoice.SkipThis);
        });
        Check(optionalName.Rows.Single().Outcome == "Skipped" && await File.ReadAllTextAsync(alternateName) == old,
            "Skipping an evaluated collision did not retain the existing file.");
        File.Delete(alternateName);

        prompts = 0;
        var abort = await engine.RunAsync(await Plan(), true, null, default, null, (_, _) =>
        {
            prompts++;
            return Task.FromResult(DestinationCollisionChoice.AbortConversion);
        });
        Check(prompts == 1 && abort.Canceled && abort.Rows.Any(row => row.Outcome == "Canceled") &&
            destinations.All(path => File.ReadAllText(path) == old), "A second run reused the skip-all decision or failed to abort.");

        var companion = inputs[0] + ".xmp";
        await File.WriteAllTextAsync(companion, "companion");
        var blocked = await engine.ScanAsync(settings with { ExcludedPaths = [uncheckedFile, companion] }, profile with { ForceFormat = false }, null, default);
        Check(blocked.Rows.All(row => row.Path != companion) && blocked.Rows.Single(row => row.Path == inputs[0]).Action == "Skip",
            "The plan did not protect a selected image with an unchecked companion.");
        File.Delete(companion);

        var changed = await engine.RunAsync(await Plan(), true, null, default, null, async (collision, token) =>
        {
            if (collision.SourcePath != inputs[0]) return DestinationCollisionChoice.SkipThis;
            await File.WriteAllTextAsync(collision.DestinationPath, "Changed while prompt was open.", token);
            return DestinationCollisionChoice.OverwriteThis;
        });
        Check(changed.Rows.Single(row => row.Path == inputs[0]).Outcome == "Failed" &&
            await File.ReadAllTextAsync(destinations[0]) == "Changed while prompt was open.", "Overwrite did not protect a destination changed after the prompt.");
        await File.WriteAllTextAsync(destinations[0], old);

        prompts = 0;
        var replaced = await engine.RunAsync(await Plan(), true, null, default, null, (collision, _) =>
        {
            Check(collision.CanOverwrite, collision.OverwriteUnavailable ?? "Expected a recyclable local destination.");
            return Task.FromResult(++prompts == 1 ? DestinationCollisionChoice.OverwriteThis : DestinationCollisionChoice.OverwriteAll);
        });
        var outputs = replaced.Rows.Where(row => row.Path != genuineSkip).ToArray();
        Check(prompts == 2 && outputs.All(row => row.Outcome == "Published" && row.DestinationRecycledBytes == old.Length && File.Exists(row.Path)) &&
            replaced.Volumes.Single().RecycledBytes == 3 * old.Length && Directory.GetFiles(target).Order().SequenceEqual(destinations.Order()),
            "Overwrite-this or overwrite-all did not publish and confirm recycling. " + string.Join(" | ", outputs.Select(row => row.Reason)));
    }

    private static (int Width, int Height) PreviewSize(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[24];
        file.ReadExactly(header);
        return (BinaryPrimitives.ReadInt32BigEndian(header[16..20]), BinaryPrimitives.ReadInt32BigEndian(header[20..24]));
    }

    private static async Task VerifyCollisionQueueAsync(string root, BatchEngine engine, ProcessingProfile profile, bool early, bool move = false)
    {
        var namePrefix = move ? "move-queue" : early ? "early-queue" : "late-queue";
        var source = Directory.CreateDirectory(Path.Combine(root, namePrefix + "-source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, namePrefix + "-output")).FullName;
        const string existing = "Existing destination";
        foreach (var name in new[] { "a", "b", "z" })
        {
            await File.WriteAllBytesAsync(Path.Combine(source, name + ".jpg"), Jpeg);
            if (name == "z") continue;
            await File.WriteAllTextAsync(Path.Combine(target, name + ".jxl"), existing);
            if (!early) await File.WriteAllTextAsync(Path.Combine(target, name + ".jpg"), existing);
        }

        // With a single worker, retaining a worker slot or the publication gate would block z until the dialog closes.
        var settings = new BatchSettings { Sources = [source], OutputFolder = target, Background = true, PreventSleep = false,
            Mode = move ? "move" : "copy", PermanentDelete = move };
        var plan = await engine.ScanAsync(settings, profile with { ForceFormat = early }, null, default);
        var prompt = new TaskCompletionSource<DestinationCollision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<DestinationCollisionChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int prompts = 0;
        var pending = engine.RunAsync(plan, true, null, timeout.Token, null, (collision, _) =>
        {
            Interlocked.Increment(ref prompts);
            prompt.TrySetResult(collision);
            return answer.Task;
        });
        var collision = await prompt.Task.WaitAsync(timeout.Token);
        Check(collision.OutputSizePending == early, "Unexpected collision preflight stage.");
        while (!File.Exists(Path.Combine(target, "z.jxl")) && !File.Exists(Path.Combine(target, "z.jpg")))
            await Task.Delay(20, timeout.Token);
        if (move)
        {
            while (File.Exists(Path.Combine(source, "z.jpg"))) await Task.Delay(20, timeout.Token);
            Check(Directory.GetFiles(source, ".ImgReduce-*.tmp").Length == 0 &&
                Directory.GetFiles(target, ".ImgReduce-*.tmp").Length > 0,
                "A parked encoded candidate should be in the destination while completed originals are already removed.");
            Check(File.Exists(Path.Combine(source, "a.jpg")) && File.Exists(Path.Combine(source, "b.jpg")),
                "A source with an unanswered collision was removed.");
        }
        Check(Volatile.Read(ref prompts) == 1 && !pending.IsCompleted, "Destination prompts overlapped or the batch ended without an answer.");
        Check(await File.ReadAllTextAsync(collision.DestinationPath, timeout.Token) == existing, "The pending collision was modified without approval.");
        answer.SetResult(DestinationCollisionChoice.SkipAll);
        var report = await pending.WaitAsync(timeout.Token);
        Check(!report.Canceled && report.Rows.Count(r => r.Outcome == "Skipped") == 2 &&
            report.Rows.Single(r => Path.GetFileName(r.Path) == "z.jpg").Outcome == "Published" && prompts == 1,
            "Skip all affected the non-conflicting file or prompted again.");
        Check(Directory.GetFiles(target, ".ImgReduce-*.tmp").Length == 0 &&
            Directory.GetDirectories(target, ".image-reducer-work-*").Length == 0, "Codec artifacts leaked after completion.");
        if (move)
        {
            Check(report.Rows.Single(r => Path.GetFileName(r.Path) == "z.jpg").SourceDisposed &&
                report.Volumes.Single().RemovedBytes == Jpeg.Length, "Move did not report the removed original.");
        }
        Console.WriteLine($"{namePrefix}: a non-conflicting file completed with one worker and an unanswered prompt.");
    }

    private static async Task VerifyDirectStageAsync(string root, BatchEngine engine, ProcessingProfile profile)
    {
        var source = Path.Combine(root, "direct-source");
        var output = Path.Combine(root, "direct-output");
        var album = Directory.CreateDirectory(Path.Combine(source, "album")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(output, "album")).FullName;
        var sourcePhoto = Path.Combine(album, "direct.jpg");
        var destination = Path.Combine(target, "direct.jxl");
        var unrelated = Path.Combine(target, $".ImgReduce-{Guid.NewGuid():N}.tmp");
        await File.WriteAllBytesAsync(sourcePhoto, Jpeg);
        await File.WriteAllTextAsync(unrelated, "An unrelated temporary file.");
        var settings = new BatchSettings { Sources = [source], OutputFolder = output, PreventSleep = false };
        profile = profile with { ForceFormat = false, OriginalSavings = 0 };

        foreach (bool abort in new[] { true, false })
        {
            const string old = "Existing JPEG XL name.";
            await File.WriteAllTextAsync(destination, old);
            await File.WriteAllTextAsync(Path.Combine(target, "direct.jpg"), "Existing JPEG name.");
            var plan = await engine.ScanAsync(settings, profile, null, default);
            FileSnapshot? beforeRename = null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var report = await engine.RunAsync(plan, true, null, timeout.Token, null, async (collision, ct) =>
            {
                Check(!collision.OutputSizePending && collision.DestinationPath == destination,
                    "Expected the encoded name to be selected before asking about its collision.");
                var candidate = Directory.GetFiles(target, ".ImgReduce-*.tmp").Single(path => path != unrelated);
                Check(CodecTempFiles.IsStageName(Path.GetFileName(candidate)) &&
                    Directory.GetFiles(output, ".ImgReduce-*.tmp").Length == 0 &&
                    Directory.GetDirectories(output, ".image-reducer-work-*", SearchOption.AllDirectories).Length == 0,
                    "The worker did not stage the winner directly in the final folder.");
                var listed = await FileInventory.ListAsync([target], null, true, ct);
                Check(listed.Files.All(file => !CodecTempFiles.IsStageName(Path.GetFileName(file.Path))),
                    "Sources listed a temporary output as a selectable input.");
                beforeRename = await FileSnapshot.CaptureAsync(candidate, ct);
                return abort ? DestinationCollisionChoice.AbortConversion : DestinationCollisionChoice.OverwriteThis;
            });
            Check(beforeRename is not null && report.Canceled == abort && File.Exists(sourcePhoto) &&
                Directory.GetFiles(target, ".ImgReduce-*.tmp").SequenceEqual([unrelated]),
                "Abort or publication leaked an output or changed an unrelated file. " + string.Join(" | ", report.Rows.Select(row => row.Reason)));
            if (abort) Check(await File.ReadAllTextAsync(destination) == old, "Abort overwrote the existing output.");
            else
            {
                var afterRename = await FileSnapshot.CaptureAsync(destination, default);
                Check(report.Rows.Single().Outcome == "Published" && beforeRename!.SameContent(afterRename) &&
                    (!OperatingSystem.IsWindows() || beforeRename.Identity is not null && beforeRename.Identity == afterRename.Identity),
                    "The verified candidate was copied instead of being renamed to its final path.");
            }
        }
        Console.WriteLine("Direct staging used the nested target, discarded alternatives, retained unrelated files and renamed the verified winner.");
    }

    private static async Task VerifySystemDefaultMoveAsync(string root, BatchEngine engine, ProcessingProfile profile)
    {
        if (!OperatingSystem.IsWindows()) return;
        var source = Directory.CreateDirectory(Path.Combine(root, "system-delete-source")).FullName;
        var inputs = new[] { Path.Combine(source, "a.jpg"), Path.Combine(source, "b.jpg") };
        foreach (var input in inputs) await File.WriteAllBytesAsync(input, Jpeg);
        var notes = Path.Combine(source, "notes.txt");
        await File.WriteAllTextAsync(notes, "No transfer requested.");
        var settings = new BatchSettings { Sources = [source], OutputFolder = Path.Combine(root, "system-delete-output"),
            Mode = "move", PreventSleep = false };
        profile = profile with { TransferOtherFiles = false };

        var plan = await engine.ScanAsync(settings, profile, null, default);
        Check(plan.Rows.Count == 3 && plan.Rows.Count(row => row.Action == "Process" && row.ProposedOutput is not null) == 2 &&
            plan.Images.Count == 2, "Move must review eligible JPEGs using the default source deletion.");
        Check(inputs.All(File.Exists) && !Directory.Exists(settings.OutputFolder), "Review touched the source or wrote output.");

        var moved = await engine.RunAsync(plan, true, null, default);
        var published = moved.Rows.Where(row => row.Outcome == "Published").ToArray();
        Check(published.Length == 2 && published.All(row => row.SourceDisposed && row.Destination?.EndsWith(".jxl") == true &&
            File.Exists(row.Destination)) && !inputs.Any(File.Exists) && File.Exists(notes),
            "Move did not publish both verified outputs, remove their sources and keep the skipped file: " +
            string.Join(" | ", moved.Rows.Select(row => row.Reason)));
        Check(published.All(row => row.Reason.Contains("sent to the Recycle Bin")
            ? row.RecycledBytes == row.SourceBytes : row.RecycledBytes == 0 && row.Reason.Contains("permanently removed")),
            "Source bytes in the Recycle Bin must be attributed using the Shell result.");
        Console.WriteLine($"System-default Move published, removed its verified originals and counted {published.Sum(row => row.RecycledBytes)} recycled bytes.");
    }

    private static async Task VerifyDeferredOverwriteAsync(string root, BatchEngine engine, ProcessingProfile profile)
    {
        var source = Path.Combine(root, "deferred.jpg");
        var target = Directory.CreateDirectory(Path.Combine(root, "deferred-output")).FullName;
        await File.WriteAllBytesAsync(source, Jpeg);
        foreach (var extension in new[] { ".jpg", ".jxl" })
            await File.WriteAllTextAsync(Path.Combine(target, "deferred" + extension), "Previous output");
        var settings = new BatchSettings { Sources = [source], OutputFolder = target, PreventSleep = false };
        const string changed = "Changed after the late prompt";
        string? promptedPath = null;
        var resize = profile with { ForceFormat = false, Resolution = "resize", WidthLimit = 32, HeightLimit = 32,
            JxlQuality = 80, OriginalSavings = 0, FullSavings = null };
        Task<BatchPlan> Plan() => engine.ScanAsync(settings, resize, null, default);
        var stale = (await engine.RunAsync(await Plan(), true, null, default, null, async (collision, token) =>
        {
            Check(!collision.OutputSizePending && collision.CanOverwrite && collision.DestinationPath.EndsWith(".jxl", StringComparison.Ordinal),
                "Expected an approvable collision for the encoded output after candidate selection.");
            promptedPath = collision.DestinationPath;
            await File.WriteAllTextAsync(promptedPath, changed, token);
            return DestinationCollisionChoice.OverwriteThis;
        })).Rows.Single();
        Check(stale.Outcome == "Failed" && promptedPath is not null && File.ReadAllText(promptedPath) == changed && File.Exists(source),
            "The deferred publication overwrote a destination that changed while the prompt was open.");

        var replaced = (await engine.RunAsync(await Plan(), true, null, default, null, async (_, token) =>
        {
            await Task.Delay(50, token);
            return DestinationCollisionChoice.OverwriteThis;
        })).Rows.Single();
        Check(replaced.Outcome == "Published" && replaced.Destination == promptedPath && replaced.DestinationRecycledBytes == changed.Length &&
            replaced.Reason.Contains("resized:", StringComparison.Ordinal),
            "Deferred publication did not recycle the unchanged approved destination and publish the verified output.");
    }

    private static async Task VerifyPermanentOverwritesAsync(string root, ProcessingProfile profile)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "permanent-source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "permanent-output")).FullName;
        var bin = Directory.CreateDirectory(Path.Combine(root, "permanent-test-bin")).FullName;
        const string old = "Old destination";
        foreach (var name in new[] { "a", "b", "c", "z" })
            await File.WriteAllBytesAsync(Path.Combine(source, name + ".jpg"), Jpeg);
        string Output(string name) => Path.Combine(target, name + ".jxl");
        var adapter = new DestinationRecycler(path => path == Output("a") ? RecycleAvailability.Available : RecycleAvailability.Disabled,
            (path, _) =>
            {
                Check(path == Output("a"), "Requested recycling on a volume with recycling disabled.");
                File.Move(path, Path.Combine(bin, Guid.NewGuid().ToString("N")));
                return Task.FromResult(new RecycleResult(true));
            });
        var engine = new BatchEngine(Path.Combine(root, "permanent-journal"), adapter);
        var settings = new BatchSettings { Sources = [source], OutputFolder = target, Background = true, PreventSleep = false };
        async Task<BatchPlan> Plan(params string[] existing)
        {
            foreach (var name in existing) await File.WriteAllTextAsync(Output(name), old);
            return await engine.ScanAsync(settings, profile, null, default);
        }

        var prompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int decisions = 0, warnings = 0;
        var pending = engine.RunAsync(await Plan("a", "b", "c"), true, null, timeout.Token, null, (collision, _) =>
        {
            decisions++;
            Check(collision.CanOverwrite && !collision.RequiresPermanentOverwrite, "Expected the first collision to support recycling.");
            return Task.FromResult(DestinationCollisionChoice.OverwriteAll);
        }, _ =>
        {
            Interlocked.Increment(ref warnings);
            prompt.TrySetResult();
            return answer.Task;
        });
        await prompt.Task.WaitAsync(timeout.Token);
        while (!File.Exists(Output("z"))) await Task.Delay(20, timeout.Token);
        Check(File.ReadAllText(Output("b")) == old && File.ReadAllText(Output("c")) == old && warnings == 1,
            "An existing destination was modified before the warning was accepted, or more than one warning opened.");
        answer.SetResult(true);
        var accepted = await pending.WaitAsync(timeout.Token);
        Check(decisions == 1 && warnings == 1 && accepted.Rows.All(row => row.Outcome == "Published") &&
            accepted.Rows.Sum(row => row.DestinationDeletedBytes) == 2 * old.Length &&
            accepted.Volumes.Single().RecycledBytes == old.Length && accepted.Volumes.Single().RemovedBytes == 3 * old.Length &&
            Directory.EnumerateFiles(target).Count() == 4,
            "Overwrite all did not reuse the one-time warning or removed the old destinations incorrectly. " +
            string.Join(" | ", accepted.Rows.Select(r => r.Reason)));

        decisions = warnings = 0;
        settings = settings with { Sources = [Path.Combine(source, "b.jpg"), Path.Combine(source, "c.jpg")] };
        Task<DestinationCollisionChoice> OverwriteThis(DestinationCollision collision, CancellationToken _)
        {
            decisions++;
            Check(collision.CanOverwrite && collision.RequiresPermanentOverwrite, "Disabled recycling was not reported for this collision.");
            return Task.FromResult(DestinationCollisionChoice.OverwriteThis);
        }
        var oneAtATime = await engine.RunAsync(await Plan("b", "c"), true, null, default, null, OverwriteThis, _ =>
            Task.FromResult(++warnings == 1));
        Check(decisions == 2 && warnings == 1 && oneAtATime.Rows.All(row => row.Outcome == "Published"),
            "One-time consent implicitly applied Overwrite all or was asked for again.");

        decisions = warnings = 0;
        var declined = await engine.RunAsync(await Plan("b", "c"), true, null, default, null, OverwriteThis, _ =>
        {
            warnings++;
            return Task.FromResult(false);
        });
        Check(decisions == 1 && warnings == 1 && declined.Rows.All(row => row.Outcome == "Skipped") &&
            File.ReadAllText(Output("b")) == old && File.ReadAllText(Output("c")) == old,
            "Declining permanent overwrite reopened the warning or changed an existing destination.");

        var unapproved = await engine.RunAsync(await Plan("b", "c"), true, null, default, null, OverwriteThis);
        Check(unapproved.Rows.All(row => row.Outcome == "Skipped") && File.ReadAllText(Output("b")) == old && File.ReadAllText(Output("c")) == old,
            "An ordinary overwrite approval permitted deletion without explicit run consent.");

        settings = settings with { Sources = [Path.Combine(source, "b.jpg")] };
        var stale = await engine.RunAsync(await Plan("b"), true, null, default, null, OverwriteThis, async token =>
        {
            await File.WriteAllTextAsync(Output("b"), "Changed while waiting", token);
            return true;
        });
        Check(stale.Rows.Single().Outcome == "Failed" && File.ReadAllText(Output("b")) == "Changed while waiting",
            "Permanent overwrite did not revalidate the destination after the warning.");
        Console.WriteLine("Permanent overwrite confirmation, mixed recycle policy, Skip, one-time consent and stale destination protection passed.");
    }

    private static void Check(bool cond, string error)
    {
        if (!cond) throw new InvalidOperationException(error);
    }

    private static async Task VerifyDeferredContentChecksAsync(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "deferred-checks")).FullName;
        var source = Path.Combine(folder, "unmodified.dat");
        var payload = new byte[96 * 1024];
        Array.Fill(payload, (byte)0x54);
        await File.WriteAllBytesAsync(source, payload);
        var engine = new BatchEngine(Path.Combine(folder, "journal"));
        var profile = new ProcessingProfile { TransferOtherFiles = true };
        foreach (bool verify in new[] { false, true })
        {
            var settings = new BatchSettings { Sources = [source], OutputFolder = Path.Combine(folder, "copy-" + verify), PreventSleep = false };
            var plan = await engine.ScanAsync(settings, profile with { FullVerification = verify }, null, default);
            Check(plan.Inventory.Items.Single().Snapshot is { Sha256: null, SampleSha256: null },
                "Copy review eagerly calculated a content fingerprint.");
            var result = (await engine.RunAsync(plan, true, null, default)).Rows.Single();
            Check(result.Outcome == "Published" && result.Destination is not null && File.ReadAllBytes(result.Destination).SequenceEqual(payload) &&
                result.Reason.Contains("published and verified", StringComparison.Ordinal) == (verify || !OperatingSystem.IsWindows()),
                "An unchanged copy did not respect optional content verification: " + result.Reason);
        }
        if (!OperatingSystem.IsWindows()) return;
        var move = new BatchSettings { Mode = "move", PermanentDelete = true, Sources = [source],
            OutputFolder = Path.Combine(folder, "move"), PreventSleep = false };
        var stale = await engine.ScanAsync(move, profile with { FullVerification = false }, null, default);
        var reviewed = stale.Inventory.Items.Single().Snapshot!;
        Check(reviewed is { Sha256: null, SampleSha256: null, Identity: not null },
            "Move review eagerly calculated a content fingerprint.");
        payload[0] = 0x55;
        await File.WriteAllBytesAsync(source, payload);
        File.SetLastWriteTimeUtc(source, reviewed.Times.ModifiedUtc);
        var refused = (await engine.RunAsync(stale, true, null, default)).Rows.Single();
        Check(refused.Outcome == "Failed" && File.Exists(source) && refused.Destination is null,
            "Move failed to reject a same-size modification with a restored last-modified time: " + refused.Reason);
        var updated = await engine.ScanAsync(move, profile with { FullVerification = false }, null, default);
        var moved = (await engine.RunAsync(updated, true, null, default)).Rows.Single();
        Check(moved.Outcome == "Published" && moved.SourceDisposed && !File.Exists(source) && moved.Destination is not null &&
            File.ReadAllBytes(moved.Destination).SequenceEqual(payload), "Unchanged Move did not verify and remove its source during transfer: " + moved.Reason);
        Console.WriteLine("Metadata-only review, optional Copy checksum, same-size source change and verified Move passed.");
    }

    private static async Task VerifySkippedVideosAsync(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "video-review")).FullName;
        var mp4 = Path.Combine(folder, "unrelated.MP4");
        var mov = Path.Combine(folder, "unrelated.mov");
        var photo = Path.Combine(folder, "live.jpg");
        var companion = Path.Combine(folder, "live.mov");
        var disguised = Path.Combine(folder, "looks-like-video.mp4");
        await File.WriteAllBytesAsync(mp4, "video"u8.ToArray());
        await File.WriteAllBytesAsync(mov, "standalone"u8.ToArray());
        var identifier = Guid.NewGuid().ToString();
        await File.WriteAllBytesAsync(photo, [.. Jpeg, .. System.Text.Encoding.ASCII.GetBytes("apple-fi:AssetIdentifier " + identifier)]);
        await File.WriteAllTextAsync(companion, "com.apple.quicktime.content.identifier " + identifier);
        await File.WriteAllBytesAsync(disguised, Jpeg);

        var engine = new BatchEngine(Path.Combine(root, "video-journal"));
        var settings = new BatchSettings { Sources = [folder], OutputFolder = Path.Combine(root, "video-output"), PreventSleep = false };
        var profile = new ProcessingProfile { TransferOtherFiles = false };
        var copy = await WithLockedVideos(() => engine.ScanAsync(settings, profile, null, default));
        CheckSkipped(copy);
        Check(new[] { photo, companion }.All(path => copy.Rows.Single(row => row.Path == path).Action == "Transfer") &&
            copy.Inventory.Items.Where(item => item.FilePath == photo || item.FilePath == companion)
                .All(item => item.CompanionStatus == CompanionStatus.Confirmed && item.Snapshot is not null),
            "A matching Live Photo companion must still be inspected and transferred with its photo.");
        var move = await WithLockedVideos(() => engine.ScanAsync(settings with { Mode = "move", PermanentDelete = true }, profile, null, default));
        CheckSkipped(move);
        var inplace = await WithLockedVideos(() => engine.ScanAsync(settings with { Mode = "inplace" }, profile, null, default));
        CheckSkipped(inplace);
        var explicitVideo = await WithLockedVideos(() => engine.ScanAsync(settings with { Sources = [mp4, mov] }, profile, null, default));
        CheckSkipped(explicitVideo);

        var recycle = await engine.ScanAsync(settings with { Mode = "inplace", RecycleOtherFiles = true }, profile, null, default);
        var protectedImage = recycle.Rows.Single(row => row.Path == disguised);
        Check(protectedImage.Kind == "jpeg" && protectedImage.Action != "Recycle",
            "The destructive other-files rule must still detect a JPEG with a video extension.");
        var sample = await engine.ScanForSampleAsync(settings with { Sources = [disguised] }, profile, null, default);
        Check(sample.Rows.Single().Kind == "jpeg", "Preview must still inspect the contents of an explicitly chosen file.");
        Console.WriteLine("Skipped videos use directory metadata, related Live Photos still match, and destructive rules check signatures.");

        async Task<BatchPlan> WithLockedVideos(Func<Task<BatchPlan>> run)
        {
            using var mp4Lock = new FileStream(mp4, FileMode.Open, FileAccess.Read, FileShare.None);
            using var movLock = new FileStream(mov, FileMode.Open, FileAccess.Read, FileShare.None);
            return await run();
        }
        void CheckSkipped(BatchPlan plan)
        {
            foreach (var (path, bytes) in new[] { (mp4, 5), (mov, 10) })
            {
                var row = plan.Rows.Single(candidate => candidate.Path == path);
                Check(row.Action == "Skip" && row.Bytes == bytes && row.Reason.Contains("without opening its contents"),
                    "Skipped standalone videos must use directory size without opening a locked file: " + row.Reason);
            }
        }
    }

    public static async Task ScanLargeAsync()
    {
        using var fixture = new TemporaryDirectory();
        var src = Path.Combine(fixture.Path, "Library");
        var dest = Path.Combine(fixture.Path, "Output");
        var jpeg = Jpeg;
        byte[] png = [137, 80, 78, 71, 13, 10, 26, 10];
        byte[] text = "notes"u8.ToArray();
        for (int folder = 0; folder < 100; folder++)
        {
            string dir = Path.Combine(src, folder.ToString("D3"));
            Directory.CreateDirectory(dir);
            for (int n = 0; n < 500; n++)
            {
                var (name, data) = n switch {
                    0 => ("photo.jpeg", jpeg), 1 => ("photo.xmp", text), 2 => ("disguised.dat", png),
                    _ => (n.ToString() + ".txt", text) };
                File.WriteAllBytes(Path.Combine(dir, name), data);
            }
        }
        var settings = new BatchSettings { Sources = [src], Mode = "copy", OutputFolder = dest };
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var plan = await new BatchEngine().ScanAsync(settings, Presets.All[0], null, default);
        Check(plan.Rows.Count == 50_000, "Expected 50,000 reviewed files.");
        Check(plan.Rows.Count(r => r.Kind == "companion") == 100, "Missing companions.");
        Check(plan.Rows.Count(r => r.Kind == "otherImage") == 100, "Missing disguised images.");
        Check(plan.Rows.Count(r => r.Kind == "jpeg" && r.Action == "Transfer") == 100, "Missing unchanged primary groups.");
        Check(!Directory.Exists(dest), "Large scan wrote to the output folder.");
        Console.WriteLine($"Scanned and planned 50,000 actual files in {timer.Elapsed.TotalSeconds:F1}s; counts and read-only review verified.");
    }
}

internal sealed class ProgressRecorder(Action<BatchProgress>? onReport = null) : IProgress<BatchProgress>
{
    public List<BatchProgress> Updates { get; } = [];
    public void Report(BatchProgress value)
    {
        Updates.Add(value);
        onReport?.Invoke(value);
    }
}
