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
using ImageReducer.Batch;
using ImageReducer.Batch.Files;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private bool _recovering;
    private bool _converting;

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
        PermanentDelete = _mode != "copy" && _permanent, RemoveEmptyFolders = _mode != "copy" && _removeFolders,
        FixMismatchedExtensions = _fixMismatchedExtensions,
        Background = _state.Background, PreventSleep = _state.PreventSleep,
        MaxCpuCores = _state.LimitCpuCores ? Math.Max(1, _state.MaxCpuCores ?? 1) : null
    };

    private ProcessingProfile CaptureProfile() => _mode == "move"
        ? _profile with { TransferOtherImages = _moveOtherImages, TransferOtherFiles = _moveOtherFiles }
        : _profile;

    private async Task ReviewAsync()
    {
        if (_recovering || _inventoryLoading || _sources.Count == 0) return;
        if (_mode != "inplace" && !_outputSelected && _output is { } inheritedOutput && !IsExistingFolder(inheritedOutput))
        {
            await ApplyPreferredOutputAsync();
            if (_recovering || _inventoryLoading || _sources.Count == 0) return;
        }
        var settings = CaptureSettings();
        var profile = CaptureProfile();
        if (settings.Mode != "inplace" && settings.OutputFolder is null)
        {
            await ShowMessageAsync(T("Choose an output folder"), T("Use Browse in File handling to choose where the processed batch goes."));
            return;
        }
        if (!await ValidateRulesAsync(profile)) return;

        var plan = await WithProgressAsync(T("Scanning sources"), T("Discovering and inspecting files for review."),
            (_, progress, token) => _engine.ScanAsync(settings, profile, progress, token));
        if (plan is null || !await ShowReviewAsync(plan)) return;
        var conversion = new ConversionProgress(plan.TotalInputBytes, new BatchRunControl());
        BatchReport? report;
        _converting = true;
        try
        {
            report = await WithProgressAsync(T("Running conversion"), null,
                (owner, progress, token) => _engine.RunAsync(plan, true, progress, token, conversion.Control,
                    (collision, cancel) => Dispatcher.UIThread.InvokeAsync(() => ShowDestinationCollisionAsync(owner, collision, cancel)),
                    cancel => Dispatcher.UIThread.InvokeAsync(() => ConfirmPermanentOverwriteAsync(owner, cancel))), conversion);
        }
        finally { _converting = false; }
        if (report is null) return;
        await ShowReportAsync(report, plan.Settings);
        await UpdateInventoryAsync();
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

    private async Task<bool> ShowReviewAsync(BatchPlan plan)
    {
        var title = T("Review changes");
        var window = NewDialog(title, 942, 745);
        var settings = plan.Settings;
        var active = plan.Rows.Count(row => row.Action is "Process" or "Transfer" or "Recycle" or "Rename");
        var destructive = active > 0 && settings.Mode != "copy";
        var profile = AllProfiles.FirstOrDefault(entry => entry.Rules.Name == plan.Profile.Name);
        var destination = settings.Mode == "inplace" ? T("Alongside the originals") : settings.OutputFolder;
        var originals = settings.Mode switch
        {
            "copy" => T("Keep at their source"),
            "inplace" when active > 0 && plan.Rows.Count(r => r.Action == "Rename") == active => T("Rename verified originals in place"),
            _ when settings.PermanentDelete => T("Permanently delete eligible originals after verified publication"),
            _ => T("Recycle eligible originals after verified publication")
        };
        var context = Stack(5, ReviewFact(T("Processing mode"), ModeLabel(settings.Mode)), ReviewFact(T("Destination"), destination),
            ReviewFact(T("Original files"), originals), ReviewFact(T("Profile"), profile is null ? plan.Profile.Name : ProfileName(profile)));
        var sourceItems = new ListBox
        {
            ItemsSource = settings.Sources, SelectionMode = SelectionMode.Single,
            MaxHeight = 120, ItemTemplate = new FuncDataTemplate<string>((path, _) => Text(path, 12, wrap: true))
        };
        context.Children.Add(Advanced("review-sources", F("Sources ({0:N0})", settings.Sources.Count), sourceItems));
        var risks = Stack(4);
        foreach (var risk in plan.Risks) risks.Children.Add(Across(LineIcon("shield", _colors.Warning, 13), Hint(risk), "20,*"));
        var consequenceDetail = Advanced("review-risks", T("Consequences and conditions"), risks);
        ((Expander)consequenceDetail).IsExpanded = true;
        var summary = Scroll(Stack(8, context, consequenceDetail));
        summary.MaxHeight = 289;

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

        var files = VirtualRows(planRows, row => PlanItem(window, row));
        var filter = Select(T("Filter planned operations"), "all", value => files.ItemsSource = value == "all" ? planRows : indexed[value], filters.ToArray());
        filter.MinWidth = 210;
        var fileHeading = Across(Text(T("Planned operations"), 15, FontWeight.SemiBold), filter);
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), RowSpacing = 10 };
        Put(body, summary, 0);
        Put(body, fileHeading, 0, 1);
        Put(body, files, 0, 2);
        var run = ActionButton(T("Accept and start conversion"), () => { window.Close(true); return Task.CompletedTask; }, primary: !destructive, danger: destructive, icon: "checklist");
        run.IsEnabled = active > 0 && !destructive;
        if (destructive)
            Put(body, Check(T("I approve the reviewed changes to my source files."), false, allow => run.IsEnabled = allow), 0, 3);
        window.Content = DialogLayout(title, F("{0:N0} files reviewed. Final choices can depend on verified encoded sizes.", planRows.Count), body,
            ActionButton(T("Cancel"), () => CloseAsync(window)), run);
        return await window.ShowDialog<bool>(this);
    }

    private Control ReviewFact(string label, string? value) => Across(Text(label, 12, FontWeight.SemiBold), Text(value, 12, muted: true, wrap: true), "126,*");

    private Control PlanItem(Window owner, PlanRow row)
    {
        var file = Text(row.RelativePath, 13, FontWeight.SemiBold, wrap: true);
        AttachReviewThumbnail(file, row);
        var line = Stack(3, Across(file, StatusBadge(ActionLabel(row.Action), row.Action == "Recycle" ? _colors.Warning : null)));
        var facts = new List<string> { FormatBytes(row.Bytes) };
        if (row.Width > 0 && row.Height > 0)
        {
            var dimensions = F("{0} × {1}", row.Width, row.Height);
            if (row.PlannedWidth > 0 && row.PlannedHeight > 0 && (row.PlannedWidth != row.Width || row.PlannedHeight != row.Height))
                dimensions = F("{0} × {1} → {2} × {3}", row.Width, row.Height, row.PlannedWidth, row.PlannedHeight);
            facts.Add(dimensions);
        }
        if (row.CorrectedOutput is { } corrected) facts.Add(F("Keep original format as {0}", corrected));
        if (row.ProposedOutput is { } output && output != row.CorrectedOutput) facts.Add(F("Output may be {0}", output));
        var actions = ReviewFileActions(owner, row.Path);
        var details = Across(Stack(3, Hint(string.Join("  ·  ", facts)), Hint(row.Reason)), actions);
        details.ColumnSpacing = 10;
        line.Children.Add(details);
        return line;
    }

    private static string ActionLabel(string action) => action switch
    {
        "Process" => T("Evaluate output"), "Transfer" => T("Transfer"), "Keep" => T("Keep"),
        "Recycle" => T("Recycle"), "Rename" => T("Rename"), "Skip" => T("Skip"), _ => action
    };

    private static string ModeLabel(string value) => value switch { "copy" => T("Copy"), "move" => T("Move"), _ => T("In place") };

    private async Task ShowReportAsync(BatchReport report, BatchSettings settings)
    {
        var title = report.Canceled ? T("Conversion canceled") : T("Conversion complete");
        var window = NewDialog(title, 972, 727);
        var rows = report.Rows;
        var outcomes = rows.GroupBy(row => row.Outcome).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var published = rows.Where(row => row.Destination is not null && row.OutputBytes > 0).ToArray();
        var recycled = rows.Sum(row => row.RecycledBytes + row.DestinationRecycledBytes);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,9,*,9,*") };
        Put(header, Metric(T("Files delivered"), F("{0:N0}", published.Length)), 0);
        Put(header, Metric(T("Logical size savings"), FormatSignedBytes(report.LogicalSavings), report.LogicalSavings > 0 ? _colors.Success : null), 2);
        Put(header, Metric(T("Confirmed in Recycle Bin"), FormatBytes(recycled)), 4);
        var volumes = Scroll(BuildVolumeSummary(report));
        volumes.MaxHeight = 150;
        var filterValues = new List<(string, string)> { ("all", F("All results ({0:N0})", rows.Count)) };
        filterValues.AddRange(outcomes.Select(pair => (pair.Key, F("{0} ({1:N0})", OutcomeLabel(pair.Key), pair.Value.Length))));
        var files = VirtualRows(rows, ResultItem);
        var filter = Select(T("Filter results"), "all", value => files.ItemsSource = value == "all" ? rows : outcomes[value], filterValues.ToArray());
        filter.MinWidth = 170;
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"), RowSpacing = 10 };
        Put(body, header, 0);
        Put(body, volumes, 0, 1);
        Put(body, Across(Text(T("File results"), 15, FontWeight.SemiBold), filter), 0, 2);
        Put(body, files, 0, 3);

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
        var actions = Row(7, ActionButton(T("Export CSV"), () => ExportAsync(window, report), icon: "file"),
            ActionButton(T("Done"), () => CloseAsync(window), primary: true));
        var footer = Across(reveal, actions);
        footer.ColumnSpacing = 8;
        window.Content = DialogLayoutWithFooter(title, F("{0:N0} result records", rows.Count), body, footer);
        await window.ShowDialog(this);
    }

    private Control BuildVolumeSummary(BatchReport report)
    {
        var originals = report.Rows.Where(row => !row.SourceDisposed && row.RecycledBytes == 0).Sum(row => row.SourceBytes);
        var entries = Stack(5, Hint(F("{0} of original files remain at their sources.", FormatBytes(originals))));
        foreach (var volume in report.Volumes)
            entries.Children.Add(Hint(F("{0}  ·  {1} written  ·  {2} in the Bin  ·  Estimated free-space change {3} now, {4} after emptying the Bin",
                volume.Volume, FormatBytes(volume.WrittenBytes), FormatBytes(volume.RecycledBytes),
                FormatSignedBytes(volume.NetNow), FormatSignedBytes(volume.NetAfterEmptying))));
        return Surface(entries, new Thickness(9));
    }

    private static string FormatSignedBytes(long value) => value > 0 ? "+" + FormatBytes(value) : FormatBytes(value);

    private Control Metric(string caption, string value, IBrush? ink = null)
    {
        var number = Text(value, 17, FontWeight.SemiBold);
        if (ink is not null) number.Foreground = ink;
        var box = new Border
        {
            Background = _colors.Subtle, BorderBrush = _colors.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7),
            Padding = new Thickness(11), Child = Stack(4, Hint(caption), number)
        };
        return box;
    }

    private Control ResultItem(ResultRow row)
    {
        var filename = Text(DisplayName(row.Path), 13, FontWeight.SemiBold, wrap: true);
        ToolTip.SetTip(filename, row.Path);
        var values = row.OutputBytes > 0 ? F("{0} → {1}", FormatBytes(row.SourceBytes), FormatBytes(row.OutputBytes)) : FormatBytes(row.SourceBytes);
        var details = row.Destination is null ? values : F("{0}  ·  {1}", values, row.Destination);
        var ink = row.Outcome switch
        {
            "Failed" or "RecoveryRequired" => _colors.DangerFill,
            "Recycled" or "Warning" or "PublishedSourceRetained" => _colors.Warning,
            "Published" => _colors.Success,
            _ => null
        };
        return Stack(3, Across(filename, StatusBadge(OutcomeLabel(row.Outcome), ink)), Hint(details), Hint(row.Reason));
    }

    private Control StatusBadge(string label, IBrush? ink)
    {
        var text = Text(label, 12, FontWeight.SemiBold, muted: true);
        if (ink is null) return text;
        text.Foreground = ink;
        return new Border
        {
            Background = _colors.Subtle, CornerRadius = new CornerRadius(4), Child = text,
            Padding = new Thickness(6, 2), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0)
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

    private sealed record ConversionProgress(long TotalInputBytes, BatchRunControl Control);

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

    private async Task<TItem?> WithProgressAsync<TItem>(string title, string? note,
        Func<Window, IProgress<BatchProgress>, CancellationToken, Task<TItem>> operation, ConversionProgress? conversion = null) where TItem : class
    {
        using var cancel = new CancellationTokenSource();
        var window = NewDialog(title, 610, conversion is null ? 270 : 355);
        var name = Text(title, 15, FontWeight.SemiBold);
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
                if (conversion is not null && !await ConfirmAsync(T("Abort conversion?"),
                    T("Completed files will remain. Active work will stop at a safe point."), T("Abort"),
                    danger: true, owner: window, dismiss: T("Go back"))) return;
                if (finished) return;
                stop!.IsEnabled = false;
                if (pause is not null) pause.IsEnabled = false;
                name.Text = T(conversion is null ? "Canceling…" : "Aborting…");
                cancel.Cancel();
            }
            finally { confirming = false; }
        }
        stop = ActionButton(T(conversion is null ? "Cancel" : "Abort"), RequestStopAsync);
        if (conversion is not null)
        {
            pause = ActionButton(T("Pause"), () =>
            {
                if (conversion.Control.IsPaused)
                {
                    conversion.Control.Resume();
                    name.Text = T("Processing");
                }
                else
                {
                    conversion.Control.Pause();
                    name.Text = T("Pausing…");
                }
                var label = T(conversion.Control.IsPaused ? "Resume" : "Pause");
                ((TextBlock)pause!.Content!).Text = label;
                AutomationProperties.SetName(pause, label);
                return Task.CompletedTask;
            });
            ToolTip.SetTip(pause, T("Active files finish before the run pauses."));
        }
        window.Closing += (_, args) =>
        {
            if (finished) return;
            args.Cancel = true;
            Dispatcher.UIThread.Post(async () => await RequestStopAsync());
        };
        var body = BuildProgressBody(name, () => !finished && !cancel.IsCancellationRequested, out var progress, conversion);
        var layout = conversion is null ? DialogLayout(title, note, body, stop) : DialogLayout(title, note, Scroll(body), pause!, stop);
        SetFixedDialogContent(window, layout, minimize: () => WindowState = WindowState.Minimized);
        var displayed = window.ShowDialog(this);
        void ProgressStateChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == WindowStateProperty && window.WindowState == WindowState.Minimized && WindowState != WindowState.Minimized)
                WindowState = WindowState.Minimized;
        }
        void OwnerStateChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property != WindowStateProperty) return;
            // Wait for the native transition before updating the owned modal chain.
            Dispatcher.UIThread.Post(() =>
            {
                if (finished || !window.IsVisible) return;
                SyncProgressDialogs(window);
            });
        }
        window.PropertyChanged += ProgressStateChanged;
        PropertyChanged += OwnerStateChanged;
        TItem result;
        try
        {
            result = await operation(window, progress, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return null; }
        finally
        {
            finished = true;
            window.PropertyChanged -= ProgressStateChanged;
            PropertyChanged -= OwnerStateChanged;
            window.Close();
            await displayed;
        }
        if ((!cancel.IsCancellationRequested || conversion is not null) && await WaitForRestoredOwnerAsync()) return result;
        (result as IDisposable)?.Dispose();
        return null;
    }

    private void SyncProgressDialogs(Window progress)
    {
        var dialogs = new List<Window> { progress };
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
            if (dialog.WindowState == WindowState.Minimized) dialog.WindowState = WindowState.Normal;
            WindowsWindowBehavior.KeepModalOwnerDisabled(owner);
            WindowsWindowBehavior.SetModalVisibility(dialog, visible: true);
            owner = dialog;
        }
        dialogs[^1].Activate();
    }

    private Control BuildProgressBody(TextBlock stage, Func<bool> isActive, out IProgress<BatchProgress> progress, ConversionProgress? conversion = null)
    {
        var count = Text(null, 12, muted: true);
        var path = Hint("");
        var bar = new ProgressBar { Height = 7, IsIndeterminate = true, Foreground = _colors.Accent };
        var body = Stack(10, Across(stage, count), bar);
        Action<BatchSizeStatistics>? showSizes = null;
        if (conversion is not null)
        {
            var totalInput = Text(FormatBytes(conversion.TotalInputBytes), 14, FontWeight.SemiBold);
            var processedInput = Text(FormatBytes(0), 14, FontWeight.SemiBold);
            var output = Text(FormatBytes(0), 14, FontWeight.SemiBold);
            var relative = Text("—", 14, FontWeight.SemiBold);
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*"), RowDefinitions = new RowDefinitions("Auto,Auto"),
                ColumnSpacing = 12, RowSpacing = 8
            };
            Put(grid, SizeMetric(T("Total input size"), totalInput, T("Original size of the planned files to process, transfer or keep in place.")));
            Put(grid, SizeMetric(T("Processed input size"), processedInput, T("Original size of the files counted in the current output.")), 1);
            Put(grid, SizeMetric(T("Current total output size"), output, T("Size of published outputs and files kept in place so far.")), 0, 1);
            Put(grid, SizeMetric(T("Avg relative output size"), relative, T("Average of the output-to-input ratios for completed images.")), 1, 1);
            body.Children.Add(grid);
            showSizes = sizes =>
            {
                processedInput.Text = FormatBytes(sizes.ProcessedInputBytes);
                output.Text = FormatBytes(sizes.OutputBytes);
                relative.Text = sizes.AverageRelativeOutputSize is { } ratio ? F("{0:P1}", ratio) : "—";
            };
        }
        body.Children.Add(path);
        progress = new UiProgress(update =>
        {
            if (!isActive()) return;
            var displayStage = update.Stage;
            if (conversion?.Control.IsPaused == true && update.Stage == "Processing") displayStage = "Pausing…";
            else if (conversion?.Control.IsPaused == false && update.Stage == "Paused") displayStage = "Processing";
            stage.Text = T(displayStage);
            bar.IsIndeterminate = update.Total <= 0;
            if (update.Total > 0)
            {
                bar.Maximum = update.Total;
                bar.Value = Math.Clamp(update.Done, 0, update.Total);
                count.Text = F("{0:N0} / {1:N0}  ·  {2:P0}", update.Done, update.Total, (double)update.Done / update.Total);
            }
            else count.Text = F("{0:N0} found", update.Done);
            path.Text = update.Path;
            if (update.Sizes is { } sizes) showSizes?.Invoke(sizes);
        });
        return body;
    }

    private Control SizeMetric(string caption, TextBlock value, string help)
    {
        var metric = Stack(2, Hint(caption), value);
        ToolTip.SetTip(metric, help);
        return metric;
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

    private sealed class UiProgress(Action<BatchProgress> render) : IProgress<BatchProgress>
    {
        private string? _stage;
        private long _last;

        public void Report(BatchProgress value)
        {
            lock (this)
            {
                var now = Stopwatch.GetTimestamp();
                if (_stage == value.Stage && value.Done != value.Total && Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds < 55) return;
                _last = now;
                _stage = value.Stage;
            }
            Dispatcher.UIThread.Post(() => render(value), DispatcherPriority.Background);
        }
    }

    private ListBox VirtualRows<TItem>(IEnumerable<TItem> items, Func<TItem, Control> build) where TItem : class
    {
        var list = new ListBox
        {
            ItemsSource = items, Background = _colors.Surface, BorderBrush = _colors.Line, BorderThickness = new Thickness(1),
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<TItem>((item, _) =>
            {
                if (item is null) return new Border();
                return new Border { Child = build(item), BorderBrush = _colors.Line, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(1, 6) };
            })
        };
        list.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters = { new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch) }
        });
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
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

    private async Task ShowMessageAsync(string caption, string body, Window? owner = null)
    {
        if (!await WaitForRestoredOwnerAsync()) return;
        var window = NewDialog(caption, 560, 279);
        window.Content = DialogLayout(caption, null, Scroll(Text(body, 13, wrap: true)),
            ActionButton(T("OK"), () => CloseAsync(window), primary: true));
        await window.ShowDialog(owner ?? this);
    }

    private async Task<bool> ConfirmAsync(string caption, string body, string confirm, bool danger = false, Window? owner = null,
        string? dismiss = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var window = NewDialog(caption, 510, 261);
        SetFixedDialogContent(window, DialogLayout(caption, null, Scroll(Text(body, 13, wrap: true)),
            ActionButton(dismiss ?? T("Cancel"), () => CloseAsync(window)),
            ActionButton(confirm, () => { window.Close(true); return Task.CompletedTask; }, primary: !danger, danger: danger)));
        using var canceled = ct.Register(() => Dispatcher.UIThread.Post(() => { if (window.IsVisible) window.Close(); }));
        return await window.ShowDialog<bool>(owner ?? this);
    }

    private static Task CloseAsync(Window window)
    {
        window.Close();
        return Task.CompletedTask;
    }
}
