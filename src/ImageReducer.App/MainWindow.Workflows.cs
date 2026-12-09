using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ImageReducer.Batch;
using ImageReducer.Batch.Files;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private bool _recovering;
    private bool _converting;
    private bool _reviewing;

    private async void RecoverOnStartup(object? sender, EventArgs args)
    {
        _recovering = true;
        UpdateRuleStatus();
        try
        {
            var issues = await _engine.RecoverAsync(CancellationToken.None);
            if (issues.Count > 0)
            {
                Notice(T("Recovery found files that need attention."));
                await ShowMessageAsync(T("Recovery details"), string.Join(Environment.NewLine + Environment.NewLine, issues));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Notice(F("Recovery could not be checked. {0}", exception.Message));
        }
        finally
        {
            _recovering = false;
            UpdateRuleStatus();
        }
    }

    private BatchSettings CaptureSettings(string? samplePath = null) => new()
    {
        Sources = samplePath is null ? _sources.ToArray() : [samplePath],
        IncludedPaths = samplePath is null ? _inventory.Where(file => file.Included).Select(file => file.Path).ToArray() : null,
        Mode = _mode, OutputFolder = _mode == "inplace" ? null : _output,
        Recursive = _recursive, RecycleOtherFiles = _mode == "inplace" && _recycleOther,
        RemoveEmptyFolders = _mode != "copy" && _removeFolders,
        FixMismatchedExtensions = _fixMismatchedExtensions,
        Background = _state.Background, PreventSleep = _state.PreventSleep,
        MaxCpuCores = _state.LimitCpuCores ? Math.Max(1, _state.MaxCpuCores ?? 1) : null
    };

    private ProcessingProfile CaptureProfile() => _mode == "move"
        ? _profile with { TransferOtherImages = _moveOtherImages, TransferOtherFiles = _moveOtherFiles }
        : _profile;

    private async Task ReviewAsync()
    {
        if (_reviewing || _recovering || _inventoryLoading || _deletingSource) return;
        _reviewing = true;
        UpdateWorkspaceActions();
        try
        {
            if (_mode != "inplace" && !_outputSelected && _output is { } inheritedOutput && !IsExistingFolder(inheritedOutput))
            {
                await ApplyPreferredOutputAsync();
                if (_recovering || _inventoryLoading || _deletingSource) return;
            }
            var settings = CaptureSettings();
            if (settings.IncludedPaths is not { Count: > 0 })
            {
                var message = settings.Sources.Count == 0 ? T("Add a source folder or file first.") :
                    _inventory.Count == 0 ? _inventoryIssue ?? T("The added sources contain no files to review.") :
                    T("Check at least one file in Sources before starting the review.");
                await ShowMessageAsync(T("No files selected"), message);
                return;
            }
            var profile = CaptureProfile();
            if (settings.Mode != "inplace" && settings.OutputFolder is null)
            {
                await ShowMessageAsync(T("Choose an output folder"), T("Choose an output folder under Destination before starting the batch."));
                return;
            }
            if (!await ValidateRulesAsync(profile)) return;

            using var scanCancel = new CancellationTokenSource();
            var scanProgress = new ReviewScanProgress();
            var review = _engine.BeginReview(settings, profile, scanProgress.Progress, scanCancel.Token);
            try
            {
                if (!await ShowReviewAsync(settings, profile, review.Plan, scanProgress)) return;
                _converting = true;
                BatchReport? report;
                try { report = await RunWithProgressAsync(review, settings, profile.FullVerification); }
                finally { _converting = false; }
                if (report is null) return;
                await ShowReportAsync(report, settings);
                await UpdateInventoryAsync();
            }
            finally
            {
                scanCancel.Cancel();
                // The review or conversion window owns errors. Drain the scan before releasing its token.
                await ((Task)review.Plan).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            _reviewing = false;
            UpdateWorkspaceActions();
        }
    }

    private static bool HasRequiredResizeLimit(ProcessingProfile profile) =>
        profile.Resolution != "resize" || profile.WidthLimit.HasValue || profile.HeightLimit.HasValue || profile.MegapixelLimit.HasValue;

    private static string ResizeLimitGuidance => T("Enable a bounding box, a megapixel limit, or both under Processing rules.");

    private async Task<bool> ValidateRulesAsync(ProcessingProfile profile)
    {
        if (HasRequiredResizeLimit(profile)) return true;
        await ShowMessageAsync(T("Choose a resize limit"), ResizeLimitGuidance);
        return false;
    }

    private async Task<bool> ShowReviewAsync(BatchSettings settings, ProcessingProfile profile, Task<BatchPlan> scan, ReviewScanProgress scanProgress)
    {
        var title = T("Review changes");
        var window = NewDialog(title, 1120, 685);
        var changesSources = settings.Mode != "copy";
        var profileEntry = AllProfiles.FirstOrDefault(entry => entry.Rules.Name == profile.Name);
        var destination = settings.Mode == "inplace" ? T("Alongside the originals") : settings.OutputFolder;
        var included = _inventory.Where(file => file.Included).ToArray();
        var context = WorkflowFacts(
            (T("Checked selection"), Text(F("{0:N0} files · {1}", included.Length, FormatBytes(included.Sum(file => file.Bytes))),
                13, FontWeight.SemiBold), null),
            (T("Destination"), Text(destination, 13, FontWeight.SemiBold), destination),
            (T("Processing profile"), Text(profileEntry is null ? profile.Name : ProfileName(profileEntry), 13, FontWeight.SemiBold),
                profileEntry is null ? profile.Name : ProfileName(profileEntry)));

        var imageChanges = profile.Resolution == "resize"
            ? T("Eligible images may be resized according to the processing profile.")
            : T("Eligible images are evaluated at their original resolution.");
        var originalDisposition = Hint(settings.Mode switch
        {
            "copy" => T("Copy writes to the destination and keeps source files in place."),
            _ => T("Windows removes verified originals using its default delete behavior. Originals may be permanently deleted.")
        });
        var dispositionTitle = Text(settings.Mode switch
        {
            "copy" => T("Originals stay in place"),
            _ => T("Verified originals may be removed")
        }, 13, FontWeight.Bold, wrap: true);
        Control Consequence(string icon, TextBlock caption, Control note, bool warning = false) =>
            WorkflowBox(Across(LineIcon(icon, warning ? _colors.Warning : _colors.Success, 16),
                Stack(3, caption, note), "23,*"), warning ? _colors.ModifiedFill : _colors.Active, new Thickness(12, 9));
        var consequences = WorkflowColumns("*,*",
            Consequence("image", Text(T("Image changes"), 13, FontWeight.Bold), Hint(imageChanges)),
            Consequence("shield", dispositionTitle, originalDisposition, changesSources));

        var risks = Stack(4);
        void SetRisks(IEnumerable<string> items)
        {
            risks.Children.Clear();
            foreach (var risk in items) risks.Children.Add(Across(LineIcon("shield", _colors.Warning, 13), Hint(risk), "20,*"));
        }
        SetRisks(PendingReviewRisks(settings, profile));
        var sourceItems = new ListBox
        {
            ItemsSource = settings.Sources, SelectionMode = SelectionMode.Single,
            MaxHeight = 120, ItemTemplate = new FuncDataTemplate<string>((path, _) => Text(path, 12, wrap: true))
        };
        var detail = (Expander)Advanced("review-risks", T("Consequences and conditions"), Stack(6, risks,
            Advanced("review-sources", F("Sources ({0:N0})", settings.Sources.Count), sourceItems)));
        detail.IsExpanded = true;
        var consequenceDetail = Scroll(detail);
        consequenceDetail.MaxHeight = 116;

        var scanStatus = Text(T("Scanning checked files…"), 15, FontWeight.SemiBold);
        var scanPath = Text(null, 12, muted: true);
        var loading = StageProgress(scanStatus, scanPath, out var showScan);
        var scanNote = Hint(T("You can approve the full selection now. Already checked files are processed first. Remaining files are checked and processed in batches."));
        loading.Children.Add(scanPath);
        loading.Children.Add(scanNote);
        var planned = new ContentControl
        {
            Content = WorkflowBox(Stack(9, Text(T("Planned operations"), 16, FontWeight.SemiBold), loading),
                _colors.Surface, new Thickness(12)), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 10 };
        Put(body, context);
        Put(body, planned, 0, 1);

        bool canRun = true;
        bool sourceChangesApproved = !changesSources;
        var approvalGuide = Hint("");
        var run = WorkflowButton(T("Accept and start conversion"), () =>
        {
            if (canRun && sourceChangesApproved && !scan.IsFaulted && !scan.IsCanceled) window.Close(true);
            return Task.CompletedTask;
        }, icon: "right", danger: changesSources);
        void RefreshApproval()
        {
            run.IsEnabled = canRun && sourceChangesApproved;
            approvalGuide.Text = !canRun ? T("No planned changes are ready to start.")
                : sourceChangesApproved ? T("Only acceptance authorizes writing these files.")
                : T("Acknowledge changes to originals to continue.");
        }
        RefreshApproval();
        var approval = Check(T("I approve the listed changes to my source files."), false, allow =>
        {
            sourceChangesApproved = allow;
            RefreshApproval();
        });
        approval.IsVisible = changesSources && canRun;
        Put(body, Stack(6, consequences, consequenceDetail, approval), 0, 2);
        SetHelp(run, T("Approve the full selection and start processing ready files."), showOnDisabled: true);
        SetWorkflowContent(window, settings, body, WorkflowFooter("shield", approvalGuide,
            ActionButton(T("Cancel"), () => CloseAsync(window)), run));

        var displayed = ShowWorkflowDialogAsync<bool>(window);
        scanProgress.Connect(showScan);
        try
        {
            await Task.WhenAny(displayed, scan);
            if (!displayed.IsCompleted)
            {
                scanProgress.Connect(null);
                if (scan.IsCompletedSuccessfully)
                {
                    var plan = await scan;
                    var active = plan.Rows.Count(row => row.Action is "Process" or "Transfer" or "Recycle" or "Rename");
                    canRun = active > 0;
                    approval.IsVisible = changesSources && canRun;
                    RefreshApproval();
                    SetHelp(run, canRun ? T("Start processing the reviewed files.") : T("There are no planned changes to start."),
                        showOnDisabled: true);
                    if (settings.Mode == "inplace" && canRun && plan.Rows.Count(row => row.Action == "Rename") == active)
                    {
                        dispositionTitle.Text = T("Original filenames may change");
                        originalDisposition.Text = T("Rename verified originals in place");
                    }
                    SetRisks(plan.Risks);
                    planned.Content = BuildPlannedOperations(window, plan);
                    if (!canRun)
                    {
                        var firstReason = plan.Rows.FirstOrDefault()?.Reason;
                        var message = firstReason is null ? T("The selected files could not be included in the conversion plan.") :
                            plan.Rows.All(row => row.Reason == firstReason) ? T(firstReason) :
                            T("See the Reason column in Planned operations to find out why each file would be skipped or kept.");
                        await ShowMessageAsync(T("No changes to make"), message, window);
                    }
                }
                else
                {
                    canRun = false;
                    approval.IsVisible = false;
                    RefreshApproval();
                    var caption = T("The scan could not be completed.");
                    var message = scan.Exception?.GetBaseException().Message ?? T("The scan was canceled.");
                    SetHelp(run, caption, showOnDisabled: true);
                    planned.Content = Stack(6, Text(caption, 15, FontWeight.SemiBold), Hint(message));
                    await ShowMessageAsync(caption, message, window);
                }
            }
            return await displayed;
        }
        finally { scanProgress.Connect(null); }
    }

    private static IEnumerable<string> PendingReviewRisks(BatchSettings settings, ProcessingProfile profile)
    {
        if (profile.Resolution == "resize")
            yield return T(profile.RequireLimits ? "Eligible images may be downscaled to the mandatory limits. Images that cannot meet them are skipped." :
                "Eligible images may be downscaled when the savings goals are met.");
        if (profile.EffectiveMinimumPixelReduction is int pixelReduction)
            yield return F("Optional resizing requires a pixel count reduction greater than {0}%.", pixelReduction);
        if (profile.CanEstimateResizeSavings("jxl"))
            yield return F("Fast savings estimate may keep a full-resolution result based on an Effort 4 trial with a {0:0.##}% margin.",
                profile.SavingsEstimateMargin);
        bool lossyPng = profile.AllowLossyPngJxl && profile.OutputFormat == "jxl" && profile.JxlQuality < 100;
        if ((profile.Resolution == "resize" && (profile.OutputFormat != "jxl" || profile.JxlQuality < 100)) ||
            (profile.ForceFormat && profile.OutputFormat == "jpeg") ||
            (profile.AllowLossyFullJxl && profile.CanEncodeLossyFullResolutionJxl("jxl")) || lossyPng)
            yield return F("Pixel encoding may be lossy. JPEG quality {0}, WebP quality {1}, JPEG XL quality {2}.",
                profile.JpegQuality, profile.WebpQuality, profile.JxlQuality);
        if (lossyPng)
            yield return F("Eligible PNGs may use full-resolution lossy JPEG XL below {0}% of the lossless JPEG XL size.", profile.PngLossyJxlPercent);
        if (profile.OutputFormat == "jxl")
            yield return T("A pixel-lossless JPEG XL may grow in size and may not reconstruct the original JPEG bitstream.");
        if (profile.ArchiveMotion)
            yield return T("Archiving a Motion Photo as JXL can require restoring its JPEG for video playback.");
        yield return profile.PreserveMetadata
            ? F("Metadata coverage: {0}; response to unverified or lost fields: {1}.", T(profile.Coverage), T(profile.MetadataLoss))
            : T("Re-encoding may discard original metadata.");
        if (!profile.PreserveThumbnail) yield return T("Embedded thumbnails can be omitted on re-encode.");
        if (profile.Privacy != "none")
            yield return F("Required metadata removal: {0}. Unverified outputs and unsanitized companions will be skipped.", T(profile.Privacy));
        if (!profile.PreserveFileTimes || !profile.PreserveFolderTimes)
            yield return T("The profile disables preservation of some file or folder dates.");
        if (settings.FixMismatchedExtensions)
            yield return T("Image filenames may receive a corrected extension when the original format is kept.");
        if (settings.RecycleOtherFiles) yield return T("Unrelated files may be sent to the Recycle Bin.");
        if (settings.Mode != "copy" || settings.RecycleOtherFiles)
            yield return T("Recycled files occupy space until you empty the Recycle Bin. You can empty it during conversion.");
        if (settings.RemoveEmptyFolders && settings.Mode != "copy")
            yield return T("Source subfolders left empty by this run may be removed.");
        yield return T("If a destination exists, you can skip it, approve sending it to the Recycle Bin before replacement, or abort the conversion.");
    }

    private Control BuildPlannedOperations(Window window, BatchPlan plan)
    {
        var planRows = plan.Rows;
        var indexed = planRows.GroupBy(row => row.Action).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var filters = new List<(string Key, string Caption)> { ("all", F("All files ({0:N0})", planRows.Count)) };
        foreach (var action in new[] { "Process", "Transfer", "Rename", "Keep", "Recycle", "Skip" })
        {
            if (indexed.TryGetValue(action, out var rows)) filters.Add((action, F("{0} ({1:N0})", ActionLabel(action), rows.Length)));
        }
        foreach (var group in plan.RiskGroups)
        {
            indexed[group.Title] = group.Rows.ToArray();
            filters.Add((group.Title, F("{0} ({1:N0})", T(group.Title), group.Rows.Count)));
        }

        var files = VirtualRows(planRows, (row, container) => PlanItem(window, row, container));
        var filter = Select(T("Filter planned operations"), "all", value => files.ItemsSource = value == "all" ? planRows : indexed[value], filters.ToArray());
        var inspected = StatusBadge(F("{0:N0} inspected", planRows.Count), _colors.Success);
        var heading = Across(Text(T("Planned operations"), 16, FontWeight.SemiBold), Row(8, inspected, filter));
        heading.SizeChanged += (_, args) =>
        {
            inspected.IsVisible = args.NewSize.Width >= 610;
            filter.MaxWidth = Math.Min(210, args.NewSize.Width * 0.42);
        };
        SetHelp(inspected, T("Final choices can depend on verified encoded sizes."));
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 6 };
        Put(body, heading);
        Put(body, WorkflowTable(PlanColumns, files, [T("Source file"), T("Planned action"), T("Reason"), T("Input size")]), 0, 1);
        return body;
    }

    private const string PlanColumns = "2.1*,1.65*,3.7*,82";

    private Control PlanItem(Window owner, PlanRow row, Border container)
    {
        var file = WorkflowFile(row.Path, row.RelativePath, BatchEngine.CanPreviewReviewFile(row), row);
        AttachReviewThumbnail(file, row);
        var actions = AttachSourceFileMenu(container, owner, row.Path);
        actions.MinHeight = 24;
        actions.Padding = new Thickness(4);
        var source = Across(file, actions);
        var facts = new List<string> { row.Reason };
        if (row.Width > 0 && row.Height > 0)
        {
            var dimensions = F("{0} × {1}", row.Width, row.Height);
            if (row.PlannedWidth > 0 && row.PlannedHeight > 0 && (row.PlannedWidth != row.Width || row.PlannedHeight != row.Height))
                dimensions = F("{0} × {1} → {2} × {3}", row.Width, row.Height, row.PlannedWidth, row.PlannedHeight);
            facts.Add(dimensions);
        }
        if (row.CorrectedOutput is { } corrected) facts.Add(F("Keep original format as {0}", corrected));
        if (row.ProposedOutput is { } output && output != row.CorrectedOutput) facts.Add(F("Output may be {0}", output));
        var reason = Text(row.Reason, 12, muted: true);
        ToolTip.SetTip(reason, string.Join(Environment.NewLine, facts));
        var action = StatusBadge(ActionLabel(row.Action), row.Action switch
        {
            "Recycle" or "Skip" => _colors.Warning,
            "Process" => _colors.Success,
            _ => _colors.Muted
        });
        return WorkflowColumns(PlanColumns, source, action, reason, WorkflowBytes(FormatBytes(row.Bytes)));
    }

    private static string ActionLabel(string action) => action switch
    {
        "Process" => T("Evaluate output"), "Transfer" => T("Transfer"), "Keep" => T("Keep"),
        "Recycle" => T("Recycle"), "Rename" => T("Rename"), "Skip" => T("Skip"), _ => action
    };

    private static string ModeLabel(string value) => value switch { "copy" => T("Copy"), "move" => T("Move"), _ => T("In place") };

    private async Task ShowReportAsync(BatchReport report, BatchSettings settings)
    {
        var rows = report.Rows;
        var title = report.Canceled ? T("Conversion canceled") :
            rows.Any(row => row.Outcome is "Published" or "PublishedSourceRetained" or "Recycled") ? T("Conversion complete") :
            T("No changes completed");
        var window = NewDialog(title, 1160, 715);
        var outcomes = rows.GroupBy(row => row.Outcome).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var delivered = rows.Where(row => row.Destination is not null && row.OutputBytes > 0).ToArray();
        var volumes = report.Volumes;
        var written = volumes.Sum(volume => volume.WrittenBytes);
        var recycled = rows.Sum(row => row.RecycledBytes + row.DestinationRecycledBytes);
        var sourcePaths = new HashSet<string>(_inventory.Where(file => file.Included).Select(file => file.Path), PathComparer);
        var retained = rows.Where(row => sourcePaths.Contains(row.Path) && !row.SourceDisposed && row.RecycledBytes == 0 &&
            row.Outcome is not ("Warning" or "RecoveryRequired")).Select(row => row.Path).Distinct(PathComparer).Count();
        var band = WorkflowStorageBand(delivered.Sum(row => row.SourceBytes), delivered.Sum(row => row.OutputBytes), report.LogicalSavings);
        var metrics = WorkflowFacts(
            (T("Written to destination"), Text(FormatBytes(written), 20, FontWeight.SemiBold), null),
            (T("Originals retained"), Text(F("{0:N0} files", retained), 20, FontWeight.SemiBold),
                T("Source paths retained in place, including skipped and canceled files.")),
            (T("Confirmed in Recycle Bin"), Text(FormatBytes(recycled), 20, FontWeight.SemiBold), null),
            (T("Est. free-space change"), Text(FormatSignedBytes(volumes.Sum(volume => volume.NetNow)), 20, FontWeight.SemiBold),
                T("Estimated free-space change across affected drives before emptying the Recycle Bin.")));
        var volumeDetails = Scroll(BuildVolumeSummary(report, volumes));
        volumeDetails.MaxHeight = 95;
        var details = (Expander)Advanced("result-storage", T("Storage by drive"), volumeDetails);
        details.IsExpanded = false;
        var filterValues = new List<(string, string)> { ("all", F("All results ({0:N0})", rows.Count)) };
        filterValues.AddRange(outcomes.Select(pair => (pair.Key, F("{0} ({1:N0})", OutcomeLabel(pair.Key), pair.Value.Length))));
        var files = VirtualRows(rows, (row, container) =>
        {
            var path = row is { Outcome: "Published" or "PublishedSourceRetained", Destination: { } published }
                ? published : row.Path;
            container.ContextMenu = CreateSourceFileMenu(window, path);
            return ResultItem(row, settings.Mode == "inplace");
        });
        var filter = Select(T("Filter results"), "all", value => files.ItemsSource = value == "all" ? rows : outcomes[value], filterValues.ToArray());
        var counts = Row(6, StatusBadge(F("{0:N0} delivered", delivered.Length), _colors.Success));
        if (outcomes.TryGetValue("Skipped", out var skipped))
            counts.Children.Add(StatusBadge(F("{0:N0} skipped", skipped.Length), _colors.Warning));
        var heading = Across(Text(T("File results"), 16, FontWeight.SemiBold), Row(8, counts, filter));
        heading.SizeChanged += (_, args) =>
        {
            counts.IsVisible = args.NewSize.Width >= 610;
            filter.MaxWidth = Math.Min(210, args.NewSize.Width * 0.42);
        };
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*"), RowSpacing = 8 };
        Put(body, band);
        Put(body, metrics, 0, 1);
        Put(body, details, 0, 2);
        Put(body, heading, 0, 3);
        Put(body, WorkflowTable(ResultColumns, files,
            [T("Source file"), T("Result"), T("Output filename"), T("Decision reason"), T("Written"), T("Size %")],
            rightAlignedColumns: 2), 0, 4);

        string? ResultFolder(ResultRow? row) => row switch
        {
            { Destination: { } destination, Outcome: "Published" or "PublishedSourceRetained" } => Path.GetDirectoryName(destination),
            { Path: { } source, Outcome: "Kept" } when settings.Mode == "inplace" => Path.GetDirectoryName(source),
            _ => null
        };
        var firstFolder = rows.Select(ResultFolder).FirstOrDefault(folder => folder is not null);
        var revealLabel = T(OperatingSystem.IsWindows() ? "Reveal results in File Explorer" : "Reveal results in file manager");
        var reveal = ActionButton(revealLabel, async () =>
        {
            var folder = settings.Mode == "inplace" ? ResultFolder(files.SelectedItem as ResultRow) ?? firstFolder : settings.OutputFolder ?? firstFolder;
            if (folder is not null && Directory.Exists(folder) && await window.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder))) return;
            await ShowMessageAsync(T("Results folder unavailable"), T("The results folder could not be opened."), window);
        });
        reveal.IsEnabled = firstFolder is not null;
        reveal.HorizontalAlignment = HorizontalAlignment.Left;
        if (reveal.Content is TextBlock revealText)
        {
            revealText.TextWrapping = TextWrapping.Wrap;
            revealText.TextTrimming = TextTrimming.None;
        }
        var actions = new WrapPanel();
        var export = ActionButton(T("Export CSV"), () => ExportAsync(window, report), icon: "file");
        export.Margin = new Thickness(0, 0, 7, 0);
        actions.Children.Add(export);
        actions.Children.Add(reveal);
        var footer = Across(actions, WorkflowButton(T("Done"), () => CloseAsync(window)));
        footer.ColumnSpacing = 8;
        SetWorkflowContent(window, settings, body, footer);
        await ShowWorkflowDialogAsync<object?>(window);
    }

    private Control BuildVolumeSummary(BatchReport report, IReadOnlyList<VolumeResult> volumes)
    {
        var originals = report.Rows.Where(row => !row.SourceDisposed && row.RecycledBytes == 0).Sum(row => row.SourceBytes);
        var entries = Stack(5, Hint(F("{0} of original files remain at their sources.", FormatBytes(originals))));
        foreach (var volume in volumes)
            entries.Children.Add(Hint(F("{0}  ·  {1} written  ·  {2} in the Bin  ·  Estimated free-space change {3} now, {4} after emptying the Bin",
                volume.Volume, FormatBytes(volume.WrittenBytes), FormatBytes(volume.RecycledBytes),
                FormatSignedBytes(volume.NetNow), FormatSignedBytes(volume.NetAfterEmptying))));
        return Surface(entries, new Thickness(9));
    }

    private static string FormatSignedBytes(long value) => value > 0 ? "+" + FormatBytes(value) : FormatBytes(value);

    private const string ResultColumns = "2.1*,1.5*,1.6*,2.8*,82,68";

    private Control ResultItem(ResultRow row, bool inPlace)
    {
        var filename = WorkflowFile(row.Path, DisplayName(row.Path));
        var output = Text(row.Destination is { } outputPath ? DisplayName(outputPath) : "—", 12);
        if (row.Destination is not null) ToolTip.SetTip(output, row.Destination);
        var values = row.OutputBytes > 0 ? F("{0} → {1}", FormatBytes(row.SourceBytes), FormatBytes(row.OutputBytes)) : FormatBytes(row.SourceBytes);
        var reason = Text(row.Reason, 12, muted: true);
        ToolTip.SetTip(reason, row.Reason + Environment.NewLine + values);
        var ink = row.Outcome switch
        {
            "Failed" or "RecoveryRequired" => _colors.DangerFill,
            "Skipped" or "Recycled" or "Warning" or "PublishedSourceRetained" => _colors.Warning,
            "Published" => _colors.Success,
            _ => _colors.Muted
        };
        var published = row.Destination is not null && row.Outcome is "Published" or "PublishedSourceRetained";
        var written = published ? FormatBytes(row.SourceRenamed ? 0 : row.OutputBytes) : "—";
        long? resultBytes = published ? row.OutputBytes : inPlace && row.Outcome == "Kept" ? row.SourceBytes : null;
        return WorkflowColumns(ResultColumns, filename, StatusBadge(OutcomeLabel(row.Outcome), ink), output, reason,
            WorkflowBytes(written), WorkflowBytes(FormatSizePercent(row.SourceBytes, resultBytes)));
    }

    private Control StatusBadge(string label, IBrush ink)
    {
        var foreground = Text(label, 11, FontWeight.SemiBold);
        foreground.Foreground = ink;
        ToolTip.SetTip(foreground, label);
        return new Border
        {
            Background = ink == _colors.Success ? _colors.Active :
                ink == _colors.Warning ? _colors.ModifiedFill : _colors.Subtle,
            CornerRadius = new CornerRadius(4), Child = foreground, Padding = new Thickness(6, 2),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left
        };
    }

    private static string OutcomeLabel(string value) => value switch
    {
        "Published" => T("Published"), "PublishedSourceRetained" => T("Published · source retained"), "Recycled" => T("Recycled"),
        "Skipped" => T("Skipped"), "Kept" => T("Kept"), "Failed" => T("Failed"), "Canceled" => T("Canceled"),
        "RecoveryRequired" => T("Recovery required"), "Warning" => T("Warning"), _ => value
    };

    private async Task ExportAsync(Window owner, BatchReport report)
    {
        using var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = T("Export results as CSV"), SuggestedFileName = "image-reducer-results.csv", DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType(T("CSV file")) { Patterns = ["*.csv"] }], ShowOverwritePrompt = true
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try
        {
            await Task.Run(() => report.ExportCsv(path));
            Notice(F("Results exported to {0}", path), warning: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await ShowMessageAsync(T("CSV export failed"), exception.Message, owner);
        }
    }

    private async Task<DestinationCollisionChoice> ShowDestinationCollisionAsync(Window owner, DestinationCollision collision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!await WaitForRestoredOwnerAsync().WaitAsync(ct)) return DestinationCollisionChoice.AbortConversion;
        var title = T("Destination file already exists");
        var window = NewDialog(title, 690, 350);
        Control FileDetails(string label, string path, FileSnapshot? snapshot)
        {
            var details = Stack(3, Text(T(label), 13, FontWeight.SemiBold), Text(path, 12, wrap: true));
            if (snapshot is not null)
                details.Children.Add(Hint(F("{0}  ·  Modified {1:g}", FormatBytes(snapshot.Bytes), snapshot.Times.ModifiedUtc.ToLocalTime())));
            return details;
        }
        var content = Stack(12, FileDetails("Source file", collision.SourcePath, collision.Source),
            FileDetails("Existing destination", collision.DestinationPath, collision.Existing),
            Hint(collision.OutputSizePending ? T("Output size will be measured during conversion.") :
                F("New output size is {0}.", FormatBytes(collision.OutputBytes))),
            Hint(T(collision.OverwriteUnavailable ?? (collision.RequiresPermanentOverwrite ? "All applies to this run." :
                "Overwriting sends the existing destination to the Recycle Bin. All applies to this run."))));
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        void Add(string label, DestinationCollisionChoice choice, bool primary = false, bool overwrite = false)
        {
            var button = ActionButton(T(label), async () =>
            {
                if (choice == DestinationCollisionChoice.AbortConversion && !await ConfirmAsync(T("Abort conversion?"),
                    T("Completed files will remain. Active work will stop at a safe point."), T("Abort"),
                    danger: true, owner: window, dismiss: T("Go back"))) return;
                if (window.IsVisible) window.Close(choice);
            }, primary: primary);
            button.Margin = new Thickness(5, 2);
            button.IsEnabled = !overwrite || collision.CanOverwrite;
            footer.Children.Add(button);
        }
        Add("Skip this", DestinationCollisionChoice.SkipThis, primary: true);
        Add("Skip all", DestinationCollisionChoice.SkipAll);
        Add("Overwrite this", DestinationCollisionChoice.OverwriteThis, overwrite: true);
        Add("Overwrite all", DestinationCollisionChoice.OverwriteAll, overwrite: true);
        Add("Abort conversion", DestinationCollisionChoice.AbortConversion);
        SetFixedDialogContent(window, DialogLayoutWithFooter(title, null, Scroll(content), footer));
        using var canceled = ct.Register(() => Dispatcher.UIThread.Post(() => { if (window.IsVisible) window.Close(); }));
        return await window.ShowDialog<DestinationCollisionChoice>(owner);
    }

    private async Task<bool> ConfirmPermanentOverwriteAsync(Window owner, CancellationToken ct)
    {
        if (!await WaitForRestoredOwnerAsync().WaitAsync(ct)) return false;
        return await ConfirmAsync(T("Allow permanent overwrites?"),
            T("The Recycle Bin is disabled on at least one destination drive. Overwriting on those drives permanently deletes the previous destination files. Your choice applies to this conversion run."),
            T("Allow for this run"), danger: true, owner: owner, dismiss: T("Skip permanent overwrites"), ct: ct);
    }

    private async Task<BatchReport?> RunWithProgressAsync(BatchReview review, BatchSettings settings, bool fullVerification)
    {
        using var cancel = new CancellationTokenSource();
        var control = new BatchRunControl { FullVerificationOverride = fullVerification };
        var verify = Check(T("Full output verification"), fullVerification, value => control.FullVerificationOverride = value);
        SetHelp(verify, T("Applies to files that start after you change this setting. Required safety checks still run."));
        var title = T("Running conversion");
        var window = NewDialog(title, 900, 580);
        window.CanMaximize = false;
        var name = BandText(T("Processing"), 12, ink: _colors.BandMuted);
        var finished = false;
        var confirming = false;
        Button? stop = null;
        Button? pause = null;
        async Task RequestStopAsync()
        {
            if (finished || cancel.IsCancellationRequested || confirming) return;
            confirming = true;
            try
            {
                if (!await ConfirmAsync(T("Abort conversion?"),
                    T("Completed files will remain. Active work will stop at a safe point."), T("Abort"),
                    danger: true, owner: window, dismiss: T("Go back"), ct: cancel.Token)) return;
                if (finished) return;
                stop!.IsEnabled = false;
                pause!.IsEnabled = false;
                verify.IsEnabled = false;
                name.Text = T("Aborting…");
                cancel.Cancel();
            }
            finally { confirming = false; }
        }
        stop = ActionButton(T("Abort…"), RequestStopAsync);
        pause = WorkflowButton(T("Pause"), () =>
        {
            if (control.IsPaused)
            {
                control.Resume();
                name.Text = T("Processing");
            }
            else
            {
                control.Pause();
                name.Text = T("Pausing…");
            }
            var label = T(control.IsPaused ? "Resume" : "Pause");
            ((TextBlock)pause!.Content!).Text = label;
            AutomationProperties.SetName(pause, label);
            return Task.CompletedTask;
        });
        ToolTip.SetTip(pause, T("Active files finish before the run pauses."));
        window.Closing += (_, args) =>
        {
            if (finished) return;
            args.Cancel = true;
            Dispatcher.UIThread.Post(async () => await RequestStopAsync());
        };
        var body = BuildConversionProgressBody(window, name, control, verify,
            () => !finished && !cancel.IsCancellationRequested, out var showProgress);
        showProgress(new(review.Plan.IsCompleted ? "Processing" : "Checking files…", 0, review.SelectedFileCount, ""));
        SetWorkflowContent(window, settings, body, WorkflowFooter("shield",
            Hint(T("Completed outputs are kept if the run is aborted.")), stop, pause),
            compact: true);
        var displayed = ShowWorkflowDialogAsync<object?>(window);
        BatchReport result;
        try
        {
            result = await _engine.RunAsync(review, true, new UiProgress(showProgress), cancel.Token, control,
                (collision, token) => Dispatcher.UIThread.InvokeAsync(() => ShowDestinationCollisionAsync(window, collision, token)),
                token => Dispatcher.UIThread.InvokeAsync(() => ConfirmPermanentOverwriteAsync(window, token)));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return null; }
        finally
        {
            finished = true;
            window.Close();
            await displayed;
        }
        return await WaitForRestoredOwnerAsync() ? result : null;
    }

    private async Task<TResult> ShowWorkflowDialogAsync<TResult>(Window window)
    {
        var restoreState = window.WindowState;
        void DialogStateChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property != WindowStateProperty) return;
            if (window.WindowState != WindowState.Minimized) restoreState = window.WindowState;
            else if (WindowState != WindowState.Minimized) WindowState = WindowState.Minimized;
        }

        void OwnerStateChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property != WindowStateProperty) return;
            // Wait for the native transition before updating the owned modal chain.
            Dispatcher.UIThread.Post(() =>
            {
                if (window.IsVisible) SyncWorkflowDialogs(window, restoreState);
            });
        }

        window.PropertyChanged += DialogStateChanged;
        PropertyChanged += OwnerStateChanged;
        try { return await window.ShowDialog<TResult>(this); }
        finally
        {
            window.PropertyChanged -= DialogStateChanged;
            PropertyChanged -= OwnerStateChanged;
        }
    }

    private void SyncWorkflowDialogs(Window window, WindowState restoreState)
    {
        var dialogs = new List<Window> { window };
        while (dialogs[^1].OwnedWindows.LastOrDefault(child => child.IsDialog && child.IsVisible) is { } child)
            dialogs.Add(child);
        if (WindowState == WindowState.Minimized)
        {
            for (var index = dialogs.Count - 1; index >= 0; index--)
                WindowsWindowBehavior.SetModalVisibility(dialogs[index], visible: false);
            return;
        }

        Window owner = this;
        foreach (var dialog in dialogs)
        {
            if (dialog.WindowState == WindowState.Minimized)
                dialog.WindowState = dialog == window ? restoreState : WindowState.Normal;
            WindowsWindowBehavior.KeepModalOwnerDisabled(owner);
            WindowsWindowBehavior.SetModalVisibility(dialog, visible: true);
            owner = dialog;
        }
        dialogs[^1].Activate();
    }

    private StackPanel StageProgress(TextBlock stage, TextBlock path, out Action<BatchProgress> render)
    {
        var count = Text(null, 12, muted: true);
        var bar = new ProgressBar { Height = 7, IsIndeterminate = true, Foreground = _colors.Accent };
        render = update =>
        {
            stage.Text = T(update.Stage);
            bar.IsIndeterminate = update.Total <= 0;
            if (update.Total > 0)
            {
                bar.Maximum = update.Total;
                bar.Value = Math.Clamp(update.Done, 0, update.Total);
                count.Text = F("{0:N0} / {1:N0}  ·  {2:P0}", update.Done, update.Total, (double)update.Done / update.Total);
            }
            else if (update.ScanInProgress) count.Text = F("{0:N0} processed · checking files…", update.Done);
            else count.Text = F("{0:N0} found", update.Done);
            path.Text = update.Path;
        };
        return Stack(10, Across(stage, count), bar);
    }

    private Control BuildConversionProgressBody(Window owner, TextBlock stage, BatchRunControl control,
        CheckBox verify, Func<bool> isActive, out Action<BatchProgress> render)
    {
        var count = BandText(null, 21, FontWeight.SemiBold);
        count.TextWrapping = TextWrapping.Wrap;
        count.TextTrimming = TextTrimming.None;
        var percentage = BandText(null, 18, FontWeight.SemiBold, _colors.Lime);
        var countLine = Across(count, percentage);
        countLine.ColumnSpacing = 10;
        var bar = WorkflowProgressBar(_colors.Lime);
        var band = WorkflowBand(Stack(6, countLine, bar, stage));
        band.Padding = new Thickness(14, 11);

        var totalInput = Text("—", 20, FontWeight.SemiBold);
        var processedInput = Text(FormatBytes(0), 20, FontWeight.SemiBold);
        var output = Text(FormatBytes(0), 20, FontWeight.SemiBold);
        var relative = Text("—", 20, FontWeight.SemiBold);
        var metrics = WorkflowFacts(
            (T("Planned input"), totalInput, T("Original size of the planned files to process, transfer or keep in place.")),
            (T("Processed input"), processedInput, T("Original size of the files counted in the current output.")),
            (T("Current output"), output, T("Size of published outputs and files kept in place so far.")),
            (T("Average relative output size"), relative, T("Average of the output-to-input ratios for completed images.")));

        const string activityColumns = "2.5*,1.5*,2*,82,68,28";
        var recent = new ObservableCollection<BatchFileActivity>();
        (ContextMenu Menu, string Source, Action<string> FollowReplacement)? openActivityMenu = null;
        owner.Closed += (_, _) => openActivityMenu?.Menu.Close();

        void OpenActivityMenu(BatchFileActivity file, Control anchor, Point? pointer = null)
        {
            if ((pointer ?? anchor.TranslatePoint(default, owner)) is not { } position) return;
            openActivityMenu?.Menu.Close();
            var source = file.Plan.Path;
            var path = file.ReplacementPath ?? source;
            var menu = CreateSourceFileMenu(owner, () => path);
            menu.Placement = anchor is Button ? PlacementMode.BottomEdgeAlignedRight : PlacementMode.BottomEdgeAlignedLeft;
            menu.PlacementRect = new Rect(position, pointer.HasValue ? new Size(1, 1) : anchor.Bounds.Size);

            menu.Closed += (_, _) =>
            {
                if (openActivityMenu?.Menu == menu) openActivityMenu = null;
            };
            openActivityMenu = (menu, source, replacement => path = replacement);
            // Virtualized rows can be detached while the menu is open.
            menu.Open(owner);
        }

        var sourceFiles = new Dictionary<string, SourceFile>(PathComparer);
        foreach (var file in _inventory)
            if (file.Included) sourceFiles.TryAdd(file.Path, file);
        var activity = VirtualRows(recent, (file, _) =>
        {
            var plan = file.Plan;
            var source = sourceFiles.GetValueOrDefault(plan.Path);
            var state = StatusBadge(OutcomeLabel(file.State), file.State switch
            {
                "Failed" or "RecoveryRequired" => _colors.DangerFill,
                "Skipped" or "PublishedSourceRetained" => _colors.Warning,
                "Published" => _colors.Success,
                _ => _colors.Muted
            });
            if (file.Reason is { Length: > 0 } reason && state is Border { Child: Control label })
                SetHelp(label, T(reason));
            var sizePercent = FormatSizePercent(plan.Bytes, file.OutputBytes);
            return WorkflowColumns(activityColumns,
                WorkflowFile(plan.Path, source?.Relative ?? plan.RelativePath, source?.ExtensionKind is not null),
                state, Text(ActionLabel(plan.Action), 12), WorkflowBytes(FormatBytes(plan.Bytes)), WorkflowBytes(sizePercent),
                SourceFileActionsButton(button => OpenActivityMenu(file, button)));
        });
        activity.ContextRequested += (sender, args) =>
        {
            if (args.Source is not Visual source ||
                source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { Content: BatchFileActivity file } item)
                return;
            OpenActivityMenu(file, item, args.TryGetPosition(owner, out var point) ? point : null);
            args.Handled = true;
        };
        var table = WorkflowTable(activityColumns, activity,
            [T("Source file"), T("State"), T("Planned action"), T("Input size"), T("Size %"), ""],
            rightAlignedColumns: 2, hasActions: true);
        var chevron = LineIcon("right", size: 14);
        var rotation = new RotateTransform(90);
        chevron.RenderTransform = rotation;
        chevron.IsHitTestVisible = false;
        var label = T("File activity");
        var caption = Text(label, 15, FontWeight.SemiBold);
        caption.Margin = new Thickness(11, 0, 0, 0);
        caption.IsHitTestVisible = false;

        var toggle = ActionButton(label, subtle: true);
        toggle.HorizontalAlignment = HorizontalAlignment.Stretch;
        toggle.Content = null;
        Grid.SetColumnSpan(toggle, 3);
        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,32"), ColumnSpacing = 6 };
        Put(heading, toggle);
        Put(heading, caption);
        Put(heading, verify, 1);
        Put(heading, chevron, 2);
        void SetToggleLabel()
        {
            var action = F(table.IsVisible ? "Collapse {0}" : "Expand {0}", label);
            AutomationProperties.SetName(toggle, action);
            SetHelp(toggle, action);
        }

        double expandedHeight = owner.Height;
        toggle.Click += (_, _) =>
        {
            table.IsVisible = !table.IsVisible;
            rotation.Angle = table.IsVisible ? 90 : 0;
            SetToggleLabel();
            if (table.IsVisible) owner.Height = expandedHeight;
            else
            {
                expandedHeight = owner.ClientSize.Height;
                owner.Height = owner.MinHeight;
            }
        };
        SetToggleLabel();

        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"), RowSpacing = 7 };
        Put(body, band);
        Put(body, metrics, 0, 1);
        Put(body, heading, 0, 2);
        Put(body, table, 0, 3);

        render = update =>
        {
            if (!isActive()) return;
            var displayStage = update.Stage;
            if (control.IsPaused && update.Stage == "Processing") displayStage = "Pausing…";
            else if (!control.IsPaused && update.Stage == "Paused") displayStage = "Processing";
            stage.Text = update.Path.Length > 0 && displayStage == "Processing" && update.FileActivity?.State == "Processing"
                ? F("Processing {0}", DisplayName(update.Path)) : T(displayStage);
            ToolTip.SetTip(stage, update.Path.Length > 0 ? update.Path : null);

            count.Text = F("{0:N0} / {1:N0} files processed", update.Done, update.Total);
            if (update.Skipped > 0) count.Text += F(" · {0:N0} skipped", update.Skipped);
            bar.Maximum = Math.Max(1, update.Total);
            bar.Value = Math.Clamp(update.Done, 0, update.Total);
            percentage.Text = F("{0:P0}", Math.Floor(bar.Value * 100 / bar.Maximum) / 100);
            if (update.TotalInputBytes is { } bytes)
                totalInput.Text = FormatBytes(bytes);
            if (update.Sizes is { } sizes)
            {
                processedInput.Text = FormatBytes(sizes.ProcessedInputBytes);
                output.Text = FormatBytes(sizes.OutputBytes);
                relative.Text = sizes.AverageRelativeOutputSize is { } ratio ? F("{0:P1}", ratio) : "—";
            }
            if (update.FileActivity is { } file && (recent.Count == 0 || recent[0] != file))
            {
                if (openActivityMenu is { } menu && file.ReplacementPath is { } replacement &&
                    PathComparer.Equals(menu.Source, file.Plan.Path))
                    menu.FollowReplacement(replacement);
                var previous = recent.FirstOrDefault(entry => PathComparer.Equals(entry.Plan.Path, file.Plan.Path));
                if (previous is not null) recent.Remove(previous);
                recent.Insert(0, file);
                if (recent.Count > 150) recent.RemoveAt(recent.Count - 1);
            }
        };
        return body;
    }

    private async Task<bool> WaitForRestoredOwnerAsync()
    {
        if (!IsVisible || WindowState != WindowState.Minimized) return IsVisible;
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStateChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == WindowStateProperty && WindowState != WindowState.Minimized) restored.TrySetResult(true);
        }
        void OnClosed(object? sender, EventArgs args) => restored.TrySetResult(false);
        PropertyChanged += OnStateChanged;
        Closed += OnClosed;
        try { return await restored.Task; }
        finally
        {
            PropertyChanged -= OnStateChanged;
            Closed -= OnClosed;
        }
    }

    // Keep the most recent scan update until the Review window can display it.
    private sealed class ReviewScanProgress
    {
        private BatchProgress? _latest;
        private Action<BatchProgress>? _render;

        public ReviewScanProgress() => Progress = new UiProgress(update =>
        {
            _latest = update;
            _render?.Invoke(update);
        });

        public IProgress<BatchProgress> Progress { get; }

        public void Connect(Action<BatchProgress>? render)
        {
            _render = render;
            if (_latest is { } latest) render?.Invoke(latest);
        }
    }

    private sealed class UiProgress(Action<BatchProgress> render) : IProgress<BatchProgress>
    {
        private string? _stage;
        private bool _checkingFiles;
        private BatchFileActivity? _recentActivity;
        private long _last;

        public void Report(BatchProgress value)
        {
            lock (this)
            {
                var now = Stopwatch.GetTimestamp();
                bool completedFile = value.FileActivity is { State: not "Processing" } file && !ReferenceEquals(_recentActivity, file);
                if (!completedFile && _stage == value.Stage && _checkingFiles == value.ScanInProgress && value.Done != value.Total &&
                    Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds < 55) return;
                _recentActivity = value.FileActivity;
                _last = now;
                _stage = value.Stage;
                _checkingFiles = value.ScanInProgress;
            }
            Dispatcher.UIThread.Post(() => render(value), DispatcherPriority.Background);
        }
    }

    private ListBox VirtualRows<TItem>(IEnumerable<TItem> items, Func<TItem, Border, Control> build) where TItem : class
    {
        var list = new ListBox
        {
            ItemsSource = items, Background = _colors.Surface, BorderThickness = new Thickness(0),
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<TItem>((item, _) =>
            {
                if (item is null) return new Border();
                var row = new Border
                {
                    Background = Brushes.Transparent,
                    BorderBrush = _colors.Line, BorderThickness = new Thickness(0, 0, 0, 1),
                    MinHeight = 42, Padding = new Thickness(12, 4)
                };
                row.Child = build(item, row);
                return row;
            })
        };
        list.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(0)),
                new Setter(Layoutable.MinHeightProperty, 0d)
            }
        });
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Visible);
        return list;
    }

    private Window NewDialog(string title, double width, double height)
    {
        // Clamp against the current screen so the footer stays reachable on high-DPI displays.
        var screen = Screens.ScreenFromWindow(this);
        if (screen is not null)
        {
            width = Math.Min(width, (screen.WorkingArea.Width - 24) / screen.Scaling);
            height = Math.Min(height, (screen.WorkingArea.Height - 24) / screen.Scaling);
        }
        var window = new Window
        {
            Title = title, Width = width, Height = height, MinWidth = Math.Min(width, 390), MinHeight = Math.Min(height, 220),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = _colors.Surface, Foreground = _colors.Text,
            FontFamily = FontFamily, FontSize = FontSize, Icon = Icon, ShowInTaskbar = false
        };
        var theme = window.Bind(RequestedThemeVariantProperty, this.GetObservable(ActualThemeVariantProperty));
        window.Closed += (_, _) => theme.Dispose();
        WindowsWindowBehavior.FollowTitleBarTheme(window);
        window.KeyDown += (_, args) => { if (args.Key == Key.Escape) { window.Close(); args.Handled = true; } };
        return window;
    }

    private Control DialogLayout(string? title, string? subtitle, Control body, params Control[] buttons)
    {
        var actions = Row(7, buttons);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        return DialogLayoutWithFooter(title, subtitle, body, actions);
    }

    private void SetFixedDialogContent(Window window, Control content, Action? minimize = null)
    {
        window.CanResize = false;
        if (!OperatingSystem.IsWindows())
        {
            window.Content = content;
            return;
        }

        const double captionHeight = 32;
        window.SystemDecorations = SystemDecorations.BorderOnly;
        var screen = Screens.ScreenFromWindow(this);
        var maximumHeight = screen is null ? double.PositiveInfinity : (screen.WorkingArea.Height - 24) / screen.Scaling;
        window.Height = Math.Min(window.Height + captionHeight, maximumHeight);
        var label = Text(window.Title, 12);
        label.Margin = new Thickness(14, 0, 8, 0);
        var dragArea = new Border { Background = Brushes.Transparent, Child = label };
        dragArea.PointerPressed += (_, args) =>
        {
            if (args.GetCurrentPoint(dragArea).Properties.IsLeftButtonPressed) window.BeginMoveDrag(args);
        };

        Button CaptionButton(string name, string icon, Action action)
        {
            var button = ActionButton(name, () => { action(); return Task.CompletedTask; }, subtle: true);
            button.Content = LineIcon(icon, size: 14, inheritForeground: true);
            button.Width = 46;
            button.MinWidth = 0;
            button.Height = captionHeight;
            button.MinHeight = 0;
            button.Padding = new Thickness(0);
            button.BorderThickness = new Thickness(0);
            button.CornerRadius = new CornerRadius(0);
            ToolTip.SetTip(button, name);
            return button;
        }

        var close = CaptionButton(T("Close window"), "cross", window.Close);
        close.Resources["ButtonBackgroundPointerOver"] = _colors.DangerFill;
        close.Resources["ButtonBackgroundPressed"] = _colors.DangerPressed;
        close.Resources["ButtonForegroundPointerOver"] = _colors.OnAccent;
        close.Resources["ButtonForegroundPressed"] = _colors.OnAccent;
        var buttons = minimize is null ? Row(0, close) : Row(0, CaptionButton(T("Minimize window"), "minimize", minimize), close);
        var caption = Across(dragArea, buttons);
        caption.Background = _colors.Canvas;
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Put(layout, caption);
        Put(layout, content, 0, 1);
        window.Content = new Border { Child = layout, BorderBrush = _colors.Line, BorderThickness = new Thickness(1) };
    }

    private Control DialogLayoutWithFooter(string? title, string? subtitle, Control body, Control footer)
    {
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        if (title is not null)
        {
            var titleContent = Stack(5, Text(title, 23, FontWeight.SemiBold, wrap: true));
            if (subtitle is not null) titleContent.Children.Add(Hint(subtitle));
            var header = new Border { Child = titleContent, Padding = new Thickness(19, 15), BorderBrush = _colors.Line, BorderThickness = new Thickness(0, 0, 0, 1) };
            Put(layout, header, 0);
        }
        Put(layout, new Border { Child = body, Padding = new Thickness(19, 13) }, 0, 1);
        Put(layout, new Border { Child = footer, Padding = new Thickness(19, 10), BorderBrush = _colors.Line, BorderThickness = new Thickness(0, 1, 0, 0) }, 0, 2);
        return layout;
    }

    private static ScrollViewer Scroll(Control control) => new() { Content = control, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    private Window NewMessageDialog(string caption)
    {
        var window = NewDialog(caption, 460, 360);
        window.CanResize = false;
        window.CanMinimize = false;
        window.MinHeight = 0;
        window.MaxHeight = window.Height;
        window.Height = double.NaN;
        window.SizeToContent = SizeToContent.Height;
        return window;
    }

    private async Task ShowMessageAsync(string caption, string body, Window? owner = null)
    {
        if (!await WaitForRestoredOwnerAsync()) return;
        var window = NewMessageDialog(caption);
        window.Content = DialogLayout(null, null, Scroll(Text(body, wrap: true)),
            ActionButton(T("OK"), () => CloseAsync(window), primary: true));
        await window.ShowDialog(owner ?? this);
    }

    private async Task<bool> ConfirmAsync(string caption, string body, string confirm, bool danger = false, Window? owner = null,
        string? dismiss = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var window = NewMessageDialog(caption);
        window.Content = DialogLayout(null, null, Scroll(Text(body, wrap: true)),
            ActionButton(dismiss ?? T("Cancel"), () => CloseAsync(window)),
            ActionButton(confirm, () => { window.Close(true); return Task.CompletedTask; }, primary: !danger, danger: danger));
        using var canceled = ct.Register(() => Dispatcher.UIThread.Post(() => { if (window.IsVisible) window.Close(); }));
        return await window.ShowDialog<bool>(owner ?? this);
    }

    private static Task CloseAsync(Window window)
    {
        window.Close();
        return Task.CompletedTask;
    }
}
