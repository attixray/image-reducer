using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ImageReducer.Batch;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private bool _previewOpen;

    private string? PreviewSource => PreviewPath(_focusedSourceFile);

    private string? PreviewPath(SourceFile? file) => !_inventoryLoading && !_recovering && !_deletingSource &&
        file is not null && IsConvertible(file) ? file.Path : null;

    private Task PreviewSelectedOutputAsync() => PreviewOutputAsync(_focusedSourceFile);

    private async Task PreviewOutputAsync(SourceFile? file)
    {
        if (_previewOpen || PreviewPath(file) is not { } path) return;
        _previewOpen = true;
        try
        {
            var profile = CaptureProfile();
            if (await WaitForRestoredOwnerAsync() && await ValidateRulesAsync(profile))
                await ShowOutputPreviewAsync(path, profile);
        }
        finally { _previewOpen = false; }
    }

    private async Task ShowOutputPreviewAsync(string path, ProcessingProfile profile)
    {
        var title = F("Compare output quality — {0}", DisplayName(path));
        var window = NewDialog(title, 1300, 816);
        window.MinHeight = Math.Min(window.Height, 400);
        var settings = CaptureSettings(path);
        using var cancel = new CancellationTokenSource();
        var loading = true;
        var closed = false;
        Window closeTarget = window;
        var cancelButton = ActionButton(T("Cancel"), () => CloseAsync(window));
        var view = BuildSampleView(window, cancelButton, path, ProfileName(CurrentProfile));
        var progress = new UiProgress(update =>
        {
            if (loading && !closed && !cancel.IsCancellationRequested) view.Report(update);
        });

        void ClosingPreview(object? sender, WindowClosingEventArgs args)
        {
            if (!loading) return;
            if (args.CloseReason == WindowCloseReason.OwnerWindowClosing) closeTarget = this;
            // Finish cancellation and release private previews before closing the desktop lifetime.
            args.Cancel = args.CloseReason is WindowCloseReason.WindowClosing or WindowCloseReason.OwnerWindowClosing or WindowCloseReason.Undefined;
            if (cancel.IsCancellationRequested) return;
            cancelButton.IsEnabled = false;
            view.Cancel();
            cancel.Cancel();
        }

        void PreviewStateChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == WindowStateProperty && window.WindowState == WindowState.Minimized && WindowState != WindowState.Minimized)
                WindowState = WindowState.Minimized;
        }

        void OwnerStateChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (closed || args.Property != WindowStateProperty || WindowState == WindowState.Minimized) return;
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            WindowsWindowBehavior.KeepModalOwnerDisabled(this);
        }

        window.Closing += ClosingPreview;
        window.Closed += (_, _) => closed = true;
        window.PropertyChanged += PreviewStateChanged;
        PropertyChanged += OwnerStateChanged;
        SampleSet? samples = null;
        try
        {
            var displayed = window.ShowDialog(this);
            try
            {
                var plan = await _engine.ScanForSampleAsync(settings, profile, progress, cancel.Token);
                samples = await _engine.SampleAsync(plan, [path], progress, cancel.Token);
                if (!closed && !cancel.IsCancellationRequested)
                {
                    if (samples.Items.Count == 0)
                    {
                        var reason = plan.Rows.FirstOrDefault(row => PathComparer.Equals(row.Path, path))?.Reason;
                        view.ShowIssue(T("No eligible output"), T(reason ?? "This file has no eligible output under the current rules."));
                    }
                    else view.Complete(samples.Items.Single());
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception exception)
            {
                if (!closed && !cancel.IsCancellationRequested) view.ShowIssue(T("Preview unavailable"), F("Preview failed. {0}", exception.Message));
            }
            loading = false;
            if (!closed && cancel.IsCancellationRequested)
            {
                samples?.Dispose();
                samples = null;
                closeTarget.Close();
            }
            await displayed;
        }
        finally
        {
            window.Closing -= ClosingPreview;
            window.PropertyChanged -= PreviewStateChanged;
            PropertyChanged -= OwnerStateChanged;
            try { view.Release(); }
            finally { samples?.Dispose(); }
        }
    }

    private (Action<BatchProgress> Report, Action Cancel, Action<SampleItem> Complete, Action<string, string> ShowIssue, Action Release)
        BuildSampleView(Window window, Button cancel, string path, string profileName)
    {
        SampleItem? item = null;
        string? sourcePreviewPath = null;
        Bitmap? sourceBitmap = null;
        Bitmap? outputBitmap = null;
        Bitmap? alternativeBitmap = null;
        var source = new MatchedPreview();
        var result = new MatchedPreview();
        var outputActualSize = false;
        var panPosition = new Point(0.5, 0.5);
        var fileName = DisplayName(path);
        var folder = Path.GetFileName(Path.GetDirectoryName(path));
        var sourceTitle = PreviewText(T("Original"), 14, FontWeight.SemiBold);
        var resultTitle = PreviewText(T("Selected output"), 14, FontWeight.SemiBold);
        var sourceName = PreviewText(string.IsNullOrEmpty(folder) ? fileName : F("{0} / {1}", folder, fileName),
            12, FontWeight.SemiBold, muted: true);
        sourceName.TextTrimming = TextTrimming.CharacterEllipsis;
        sourceName.HorizontalAlignment = HorizontalAlignment.Right;
        ToolTip.SetTip(sourceName, path);
        var (openSource, openCaption) = SourceAction(T("Open"), T("Open source file"), "image", reveal: false);
        var revealLabel = T(OperatingSystem.IsWindows() ? "Reveal in File Explorer" : "Open containing folder");
        var (revealSource, revealCaption) = SourceAction(revealLabel, revealLabel, "openFolder", reveal: true);
        var sourceActions = Row(4, openSource, revealSource);
        var badgeLabel = Text("", 10, FontWeight.Bold);
        badgeLabel.Foreground = _colors.OnLime;
        badgeLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        var outputBadge = new Border
        {
            Background = _colors.Lime, Padding = new Thickness(7, 3), CornerRadius = new CornerRadius(4),
            Child = badgeLabel, MaxWidth = 142, VerticalAlignment = VerticalAlignment.Center, IsVisible = false
        };
        (SampleImageInfo Image, bool Lossless)? displayedOutput = null;
        double compareWidth = window.Width;
        var sourceZoom = PreviewText("", 12);
        var resultZoom = PreviewText("", 12);
        foreach (var label in new[] { sourceZoom, resultZoom })
            ToolTip.SetTip(label, T("At 100%, one image pixel spans one screen pixel."));
        var sourceFacts = PreviewText("—", 12, muted: true);
        var resultFacts = PreviewText("—", 12, muted: true);
        var sourceStatus = PreviewText(T("Preview unavailable"), 12, muted: true, wrap: true);
        var resultStatus = PreviewText(T("Waiting for the original…"), 14, FontWeight.SemiBold, wrap: true);
        var resultDetail = PreviewText("", 12, muted: true, wrap: true);
        resultStatus.TextAlignment = resultDetail.TextAlignment = TextAlignment.Center;
        resultDetail.IsVisible = false;
        var resultNotice = Scroll(Stack(6, resultStatus, resultDetail));
        resultNotice.MaxWidth = 460;
        resultNotice.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        resultNotice.AllowAutoHide = false;
        var sourceStage = PreviewText(T("Scanning sources"), 12, muted: true, wrap: true);
        var resultStage = PreviewText(T("Processing output candidates"), 12, muted: true, wrap: true);
        var sourceBusy = PreviewActivity(sourceStage);
        var resultBusy = PreviewActivity(resultStage);
        sourceBusy.IsVisible = true;
        sourceStatus.IsVisible = false;
        resultBusy.IsVisible = false;
        var inspectLabel = T("Hold to inspect unresized encoded alternative");
        var inspectText = Text(inspectLabel, 12.5, FontWeight.SemiBold, wrap: true);
        inspectText.ClearValue(TextBlock.ForegroundProperty);
        var inspect = new HoldPreviewButton
        {
            Content = Across(LineIcon("hand", size: 15, inheritForeground: true), inspectText, "22,*"),
            HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = false
        };
        StyleActionButton(inspect);
        AutomationProperties.SetName(inspect, inspectLabel);
        ToolTip.SetShowOnDisabled(inspect, true);
        var zoom = SliderControl(T("Zoom"), 1, 20, 1);
        zoom.IsEnabled = false;
        zoom.MinWidth = 58;
        zoom.MinHeight = 0;
        zoom.Height = 26;
        zoom.Width = 108;
        zoom.Foreground = _colors.Lime;
        zoom.Resources["SliderTrackFill"] = _colors.BandMuted;
        zoom.Resources["SliderTrackValueFill"] = _colors.Lime;
        zoom.Resources["SliderTrackValueFillPointerOver"] = _colors.LimeHover;
        zoom.Resources["SliderTrackValueFillPressed"] = _colors.LimePressed;
        zoom.Resources["SliderThumbBackground"] = _colors.Lime;
        zoom.Resources["SliderThumbBackgroundPointerOver"] = _colors.LimeHover;
        zoom.Resources["SliderThumbBackgroundPressed"] = _colors.LimePressed;
        zoom.SmallChange = 0.25;
        zoom.LargeChange = 1;
        var zoomHelp = T("Magnification of the original image, from 1x to 20x.");
        ToolTip.SetTip(zoom, zoomHelp);
        AutomationProperties.SetHelpText(zoom, zoomHelp);
        var zoomDisplay = PreviewText(F("{0:0.##}x", zoom.Value), 12, muted: true);
        zoomDisplay.MinWidth = 36;
        zoomDisplay.TextAlignment = TextAlignment.Left;
        zoomDisplay.IsVisible = false;
        var fit = new ToggleButton { Content = T("Fit"), IsEnabled = false, FontSize = 12.5, FontWeight = FontWeight.SemiBold };
        AutomationProperties.SetName(fit, T("Fit"));
        SetHelp(fit, T("Fit both full images into their panes."));
        StyleFitButton();
        var sourceActual = ActualSizeButton(ResetZoom, T("Show the original at 100%"));
        var resultActual = ActualSizeButton(() =>
        {
            fit.IsChecked = false;
            outputActualSize = true;
            UpdateZoom();
        }, T("Show the output at 100%"));
        sourceActual.IsEnabled = resultActual.IsEnabled = false;

        (Button Button, TextBlock Caption) SourceAction(string label, string description, string icon, bool reveal)
        {
            var button = ActionButton(description, () => OpenSourceFileAsync(window, path, reveal));
            var caption = Text(label, 12, FontWeight.SemiBold);
            caption.ClearValue(TextBlock.ForegroundProperty);
            button.Content = Row(4, LineIcon(icon, size: 14, inheritForeground: true), caption);
            StylePreviewButton(button);
            button.MinHeight = 24;
            button.Padding = new Thickness(5, 1);
            SetHelp(button, description);
            return (button, caption);
        }

        Button ActualSizeButton(Action showActualSize, string description)
        {
            var button = ActionButton(T("1:1"), () =>
            {
                showActualSize();
                return Task.CompletedTask;
            });
            StylePreviewButton(button);
            button.MinHeight = 24;
            button.Padding = new Thickness(6, 1);
            ToolTip.SetTip(button, description);
            AutomationProperties.SetName(button, description);
            return button;
        }

        double MatchedOutputZoom(double originalZoom)
        {
            if (source.Pixels is not { } original || result.Pixels is not { } output) return originalZoom;
            // Match the displayed length on the long edge while preserving each image's aspect ratio.
            var relativeSize = Math.Max(original.Width, original.Height) / (double)Math.Max(output.Width, output.Height);
            return Math.Max(1, originalZoom * relativeSize);
        }

        void StyleFitButton()
        {
            StylePreviewButton(fit, fit.IsChecked == true);
            fit.MinHeight = 26;
            fit.Padding = new Thickness(8, 2);
        }

        void Transform()
        {
            var fitted = fit.IsChecked == true;
            var originalScale = fitted ? source.FitZoom : zoom.Value;
            var outputScale = fitted ? result.FitZoom : outputActualSize ? 1 : MatchedOutputZoom(zoom.Value);
            source.SetTransform(originalScale, panPosition.X, panPosition.Y);
            result.SetTransform(outputScale, panPosition.X, panPosition.Y);
        }

        void UpdateZoom()
        {
            Transform();
            zoomDisplay.Text = F("{0:0.##}x", zoom.Value);
            zoomDisplay.IsVisible = fit.IsChecked != true && zoom.Value > 1;
            sourceZoom.Text = source.PixelScale is { } left ? F("{0:0.#}%", left * 100) : "";
            resultZoom.Text = result.PixelScale is { } right ? F("{0:0.#}%", right * 100) : "";
        }

        void ResetZoom()
        {
            fit.IsChecked = false;
            outputActualSize = false;
            zoom.Value = 1;
            UpdateZoom();
        }

        source.SizeChanged += (_, _) => UpdateZoom();
        result.SizeChanged += (_, _) => UpdateZoom();
        void ScalingChanged(object? sender, EventArgs args) => UpdateZoom();
        zoom.PropertyChanged += (_, args) =>
        {
            if (args.Property != RangeBase.ValueProperty) return;
            fit.IsChecked = false;
            outputActualSize = false;
            UpdateZoom();
        };
        fit.IsCheckedChanged += (_, _) =>
        {
            if (fit.IsChecked == true)
            {
                outputActualSize = false;
                panPosition = new Point(0.5, 0.5);
            }
            StyleFitButton();
            UpdateZoom();
        };

        void Pan(Vector delta)
        {
            panPosition = new Point(Math.Clamp(panPosition.X + delta.X, 0, 1), Math.Clamp(panPosition.Y + delta.Y, 0, 1));
            Transform();
        }

        source.PanRequested += Pan;
        result.PanRequested += Pan;
        void WheelZoom(MatchedPreview preview, Point anchor, double steps)
        {
            var fitted = fit.IsChecked == true;
            if (fitted && steps < 0) return;
            var next = Math.Clamp((fitted ? source.FitZoom : zoom.Value) * Math.Pow(1.25, steps), zoom.Minimum, zoom.Maximum);
            if (!fitted && next == zoom.Value) return;
            panPosition = preview.PanAtZoom(anchor, preview == source ? next : MatchedOutputZoom(next));
            fit.IsChecked = false;
            zoom.Value = next;
            UpdateZoom();
        }

        source.WheelZoomRequested += WheelZoom;
        result.WheelZoomRequested += WheelZoom;

        void UpdateOutputBadge()
        {
            bool compact = compareWidth < 480;
            if (displayedOutput is not { } output || (compact && !output.Lossless))
            {
                outputBadge.IsVisible = false;
                return;
            }

            var format = ImageFormatName(output.Image.Format);
            var caption = IsResizedPreview(item?.SourceImage, output.Image) ? F("Resized {0}", format) : format;
            if (output.Lossless) caption = compact ? T("Lossless") : F("Lossless {0}", format);
            badgeLabel.Text = caption.ToUpper(System.Globalization.CultureInfo.CurrentCulture);
            ToolTip.SetTip(outputBadge, badgeLabel.Text);
            outputBadge.IsVisible = true;
        }

        void ShowResult(bool showAlternative)
        {
            if (item is null) return;
            resultTitle.Text = T(showAlternative ? "Unresized encoded alternative" : "Selected output");
            ToolTip.SetTip(resultTitle, resultTitle.Text);
            var bytes = showAlternative ? item.AlternativeBytes.GetValueOrDefault() : item.OutputBytes;
            var image = showAlternative ? item.AlternativeImage : item.OutputImage;
            displayedOutput = bytes > 0 && image is not null
                ? (image, showAlternative ? item.AlternativeIsLossless : item.OutputIsLossless) : null;
            UpdateOutputBadge();
            SetPreviewFacts(resultFacts, image, bytes, Difference(item.SourceBytes, bytes));
            var bitmap = showAlternative ? alternativeBitmap : outputBitmap;
            result.SetBitmap(bitmap);
            resultNotice.IsVisible = bitmap is null;
            resultActual.IsEnabled = bitmap is not null;
            UpdateZoom();
        }

        void StopInspection(object? sender, EventArgs args) => inspect.StopHolding();
        void CloseInspection(object? sender, WindowClosingEventArgs args) => inspect.StopHolding();

        var resetZoom = ActionButton(T("1x"), () =>
        {
            panPosition = new Point(0.5, 0.5);
            ResetZoom();
            return Task.CompletedTask;
        });
        StylePreviewButton(resetZoom);
        resetZoom.MinHeight = 26;
        resetZoom.IsEnabled = false;
        resetZoom.Padding = new Thickness(6, 2);
        var resetHelp = T("Center both images and show the original at 100%.");
        ToolTip.SetTip(resetZoom, resetHelp);
        AutomationProperties.SetHelpText(resetZoom, resetHelp);

        var zoomRow = Row(8, LineIcon("zoom", _colors.BandMuted, 15), PreviewText(T("Zoom"), 12, FontWeight.SemiBold),
            zoom, fit, resetZoom, zoomDisplay);
        var compareHints = Row(14,
            Row(6, LineIcon("link", _colors.BandMuted, 15), PreviewText(T("Linked framing"), 12, muted: true)),
            Row(6, LineIcon("hand", _colors.BandMuted, 15), PreviewText(T("Drag to pan"), 12, muted: true)));
        var profile = PreviewText(profileName, 12, muted: true);
        profile.TextTrimming = TextTrimming.CharacterEllipsis;
        profile.HorizontalAlignment = HorizontalAlignment.Center;
        ToolTip.SetTip(profile, profileName);
        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12 };
        Put(toolbar, zoomRow);
        Put(toolbar, profile, 1);
        Put(toolbar, compareHints, 2);

        var compare = Across(
            PreviewCard(sourceTitle, sourceName, Row(7, sourceZoom, sourceActual), sourceFacts, source, sourceStatus, sourceBusy, sourceActions),
            PreviewCard(resultTitle, outputBadge, Row(7, resultZoom, resultActual), resultFacts, result, resultNotice, resultBusy), "*,*");
        var frame = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Put(frame, toolbar);
        Put(frame, compare, 0, 1);
        var frameBand = new Border { Background = _colors.Band, Child = frame };

        var decisionTitle = Text("", 13, FontWeight.Bold);
        decisionTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        decisionTitle.IsVisible = false;
        AutomationProperties.SetHeadingLevel(decisionTitle, 2);
        var note = Hint("");
        var notes = Scroll(note);
        notes.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        notes.AllowAutoHide = false;
        var decision = Stack(1, decisionTitle, notes);
        decision.VerticalAlignment = VerticalAlignment.Center;
        decision.IsVisible = false;

        var metricValue = Text("", 20, FontWeight.SemiBold);
        metricValue.Foreground = _colors.Success;
        var metricCaption = Text(T("saved"), 12, muted: true);
        var metric = Row(4, metricValue, metricCaption);
        metric.HorizontalAlignment = HorizontalAlignment.Right;
        metric.IsVisible = false;

        var close = ActionButton(T("Done"), () => CloseAsync(window), primary: true);
        StyleDialogDone(close);
        close.IsVisible = false;
        var footerAction = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Children = { cancel, close }
        };
        var footer = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ColumnSpacing = 8
        };
        Put(footer, inspect);
        Put(footer, decision, 1);
        Put(footer, metric, 2);
        Put(footer, footerAction, 3);
        var footerBand = WorkspaceDialogFooter(footer);

        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        Put(root, frameBand);
        Put(root, footerBand, 0, 1);

        void UpdateDensity(double width, double height)
        {
            bool narrow = width < 670;
            compareHints.IsVisible = !narrow;
            openCaption.IsVisible = revealCaption.IsVisible = width >= 900;
            compareWidth = width;
            outputBadge.MaxWidth = narrow ? 116 : 142;
            UpdateOutputBadge();
            frameBand.Padding = new Thickness(WorkspaceInset, narrow ? 3.5 : 4, WorkspaceInset, narrow ? 9 : 10);
            frame.RowSpacing = narrow ? 3 : 4.5;
            compare.ColumnSpacing = narrow ? 8 : 12;
            footerBand.Padding = new Thickness(WorkspaceInset, narrow ? 4 : 7);
            inspect.MaxWidth = narrow ? Math.Clamp(width - 194, 160, 320) : 320;

            Grid.SetRow(decision, narrow ? 1 : 0);
            Grid.SetColumn(decision, narrow ? 0 : 1);
            Grid.SetColumnSpan(decision, narrow ? 2 : 1);
            Grid.SetRow(metric, narrow ? 1 : 0);
            Grid.SetColumnSpan(metric, narrow ? 2 : 1);
            Grid.SetColumn(footerAction, narrow ? 2 : 3);
            Grid.SetColumnSpan(footerAction, narrow ? 2 : 1);
            decision.Margin = narrow ? new Thickness(0, 4, 0, 0) : default;
            metric.Margin = narrow ? new Thickness(0, 4, 0, 0) : default;
            notes.MaxHeight = height / 4;
        }

        window.SizeChanged += (_, args) => UpdateDensity(args.NewSize.Width, args.NewSize.Height);
        UpdateDensity(window.Width, window.Height);
        inspect.HoldingChanged += ShowResult;
        window.ScalingChanged += ScalingChanged;
        window.Deactivated += StopInspection;
        window.Closing += CloseInspection;
        window.Content = root;
        UpdateZoom();
        return (Report, () => SetDecisionNote(T("Canceling…")), Complete, ShowIssue, ReleasePreviews);

        void SetDecisionNote(string message)
        {
            note.Text = message;
            ToolTip.SetTip(decision, message);
            decision.IsVisible = true;
        }

        void SetOriginal(string? path)
        {
            if (sourceBitmap is not null && PathComparer.Equals(sourcePreviewPath, path)) return;
            var previous = sourceBitmap;
            sourceBitmap = LoadPreview(path);
            sourcePreviewPath = path;
            source.SetBitmap(sourceBitmap);
            previous?.Dispose();
            sourceActual.IsEnabled = zoom.IsEnabled = resetZoom.IsEnabled = fit.IsEnabled = sourceBitmap is not null;
            UpdateZoom();
        }

        void StartOutput(string stage)
        {
            sourceBusy.IsVisible = false;
            sourceStatus.Text = T("Preview unavailable");
            sourceStatus.IsVisible = sourceBitmap is null;
            resultNotice.IsVisible = false;
            resultStage.Text = T(stage);
            resultBusy.IsVisible = true;
        }

        void Report(BatchProgress update)
        {
            switch (update.Stage)
            {
                case "Discovering":
                case "Inspecting":
                    sourceStage.Text = T("Scanning sources");
                    break;
                case "Reading and decoding the original":
                case "Rendering the original preview":
                    sourceStage.Text = T(update.Stage);
                    if (sourceBitmap is null)
                    {
                        sourceBusy.IsVisible = true;
                        sourceStatus.IsVisible = false;
                    }
                    break;
                case "Original preview ready":
                    SetOriginal(update.OriginalPreview);
                    StartOutput("Processing output candidates");
                    break;
                case "Processing output candidates":
                case "Rendering an output preview":
                    StartOutput(update.Stage);
                    break;
            }
        }

        void Finish()
        {
            sourceBusy.IsVisible = resultBusy.IsVisible = false;
            sourceStatus.Text = T("Preview unavailable");
            sourceStatus.IsVisible = sourceBitmap is null;
            cancel.IsVisible = false;
            close.IsVisible = true;
        }

        void ShowIssue(string title, string message)
        {
            resultStatus.Text = title;
            resultDetail.Text = message;
            resultDetail.IsVisible = true;
            resultNotice.IsVisible = true;
            Finish();
        }

        void Complete(SampleItem completed)
        {
            item = completed;
            SetOriginal(item.SourcePreview);
            SetPreviewFacts(sourceFacts, item.SourceImage, item.SourceBytes);
            if (item.OutputBytes <= 0)
            {
                ShowIssue(T("No eligible output"), T(item.Decision));
                return;
            }

            decisionTitle.Text = T(IsResizedPreview(item.SourceImage, item.OutputImage) ? "Resized output selected" :
                PathComparer.Equals(item.SourcePreview, item.OutputPreview) && item.SourcePreview is not null
                    ? "Original selected" : "Full-resolution output selected");
            decisionTitle.IsVisible = true;
            var savings = item.SourceBytes - item.OutputBytes;
            metric.IsVisible = savings > 0;
            if (metric.IsVisible) metricValue.Text = FormatBytes(savings);
            outputBitmap = PathComparer.Equals(item.OutputPreview, item.SourcePreview) ? sourceBitmap : LoadPreview(item.OutputPreview);
            // Decode the alternative before enabling the hold button so pointer and key releases stay immediate.
            var hasAlternative = item.AlternativeBytes is > 0 && item.AlternativePreview is not null;
            if (hasAlternative) alternativeBitmap = LoadPreview(item.AlternativePreview);
            inspect.IsEnabled = alternativeBitmap is not null;
            var help = T(inspect.IsEnabled
                ? "Hold the mouse button, Space, or Enter to inspect. Release to return to the selected output."
                : hasAlternative ? "The unresized encoded alternative could not be displayed."
                : "No unresized encoded alternative is available for this image and profile.");
            ToolTip.SetTip(inspect, help);
            AutomationProperties.SetHelpText(inspect, help);

            resultStatus.Text = T("Preview unavailable");
            ShowResult(false);
            SetDecisionNote(item.Decision);
            Finish();
        }

        void ReleasePreviews()
        {
            window.ScalingChanged -= ScalingChanged;
            window.Deactivated -= StopInspection;
            window.Closing -= CloseInspection;
            inspect.HoldingChanged -= ShowResult;
            inspect.StopHolding();
            result.SetBitmap(null);
            source.SetBitmap(null);
            if (!ReferenceEquals(outputBitmap, sourceBitmap)) outputBitmap?.Dispose();
            alternativeBitmap?.Dispose();
            sourceBitmap?.Dispose();
        }
    }

    private static void SetPreviewFacts(TextBlock label, SampleImageInfo? image, long bytes, string? difference = null)
    {
        var facts = new List<string>();
        if (image is not null)
        {
            facts.Add(ImageFormatName(image.Format));
            if (image.Width > 0 && image.Height > 0) facts.Add(F("{0} × {1}", image.Width, image.Height));
        }
        facts.Add(FormatBytes(bytes));
        if (difference is not null) facts.Add(difference);
        label.Text = string.Join("  ·  ", facts);
        ToolTip.SetTip(label, F("{0} ({1:N0} bytes)", label.Text, bytes));
    }

    private static Slider SliderControl(string name, double minimum, double maximum, double value)
    {
        var slider = new Slider { Minimum = minimum, Maximum = maximum, Value = value, MinWidth = 48,
            SmallChange = (maximum - minimum) / 25, LargeChange = (maximum - minimum) / 5 };
        AutomationProperties.SetName(slider, name);
        return slider;
    }

    private StackPanel PreviewActivity(TextBlock caption)
    {
        caption.TextAlignment = TextAlignment.Center;
        return Stack(9, new ProgressBar { Height = 5, Width = 88, IsIndeterminate = true, Foreground = _colors.Lime }, caption);
    }

    private TextBlock PreviewText(string content, double size, FontWeight? weight = null, bool muted = false, bool wrap = false)
    {
        var label = Text(content, size, weight, wrap: wrap);
        label.Foreground = muted ? _colors.BandMuted : _colors.OnBand;
        return label;
    }

    private void StylePreviewButton(Button button, bool active = false)
    {
        StyleActionButton(button);
        var foreground = active ? _colors.OnLime : _colors.OnBand;
        var background = active ? _colors.Lime : _colors.CompareFrame;
        button.BorderBrush = _colors.BandTrack;
        button.Foreground = foreground;
        button.Background = background;
        button.Resources["ButtonForegroundPointerOver"] = foreground;
        button.Resources["ButtonForegroundPressed"] = foreground;
        button.Resources["ButtonForegroundDisabled"] = _colors.BandMuted;
        button.Resources["ButtonBackgroundPointerOver"] = active ? _colors.LimeHover : _colors.BandTrack;
        button.Resources["ButtonBackgroundPressed"] = active ? _colors.LimePressed : _colors.BandTrack;
        button.Resources["ButtonBorderBrushPointerOver"] = _colors.BandTrack;
        button.Resources["ButtonBorderBrushPressed"] = _colors.BandTrack;
        button.Resources["ToggleButtonBackgroundChecked"] = background;
        button.Resources["ToggleButtonBackgroundCheckedPointerOver"] = _colors.LimeHover;
        button.Resources["ToggleButtonBackgroundCheckedPressed"] = _colors.LimePressed;
        button.Resources["ToggleButtonForegroundChecked"] = foreground;
        button.Resources["ToggleButtonForegroundCheckedPointerOver"] = foreground;
        button.Resources["ToggleButtonForegroundCheckedPressed"] = foreground;
    }

    private Control PreviewCard(TextBlock title, Control tag, Control zoom, TextBlock facts, MatchedPreview visual,
        Control placeholder, Control activity, Control? actions = null)
    {
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        facts.TextTrimming = TextTrimming.CharacterEllipsis;
        var heading = Across(title, tag, actions is null ? "*,Auto" : "Auto,*,Auto");
        heading.ColumnSpacing = 7;
        if (actions is not null) Put(heading, actions, 2);
        var metrics = Across(facts, zoom);
        metrics.ColumnSpacing = 6;
        var content = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Put(content, new Border { Child = heading, Padding = new Thickness(10, 3), MinHeight = 31 });
        var crop = new Grid { Background = _colors.Band, Children = { visual, placeholder, activity } };
        foreach (var overlay in new[] { placeholder, activity })
        {
            overlay.HorizontalAlignment = HorizontalAlignment.Center;
            overlay.VerticalAlignment = VerticalAlignment.Center;
            overlay.Margin = new Thickness(12);
            overlay.IsHitTestVisible = overlay is ScrollViewer;
        }
        Put(content, crop, 0, 1);
        Put(content, new Border { Child = metrics, Padding = new Thickness(10, 4), MinHeight = 33 }, 0, 2);
        return new Border
        {
            Child = content, Background = _colors.CompareFrame, BorderBrush = _colors.BandTrack,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), ClipToBounds = true
        };
    }

    private static bool IsResizedPreview(SampleImageInfo? original, SampleImageInfo? output) =>
        original is { Width: > 0, Height: > 0 } && output is { Width: > 0, Height: > 0 } &&
        (Math.Min(original.Width, original.Height) != Math.Min(output.Width, output.Height) ||
         Math.Max(original.Width, original.Height) != Math.Max(output.Width, output.Height));

    private static string Difference(long baseline, long result)
    {
        if (baseline <= 0) return T("Size change unavailable");
        var ratio = (result - (double)baseline) / baseline;
        return ratio switch
        {
            < 0 => F("{0:P1} smaller", -ratio), > 0 => F("{0:P1} larger", ratio), _ => T("same size")
        };
    }

    private static Bitmap? LoadPreview(string? path)
    {
        if (path is null) return null;
        try
        {
            using var stream = File.OpenRead(path);
            return new Bitmap(stream);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private sealed class MatchedPreview : Control
    {
        private static readonly Cursor PanCursor = SamplePanCursor.Create();
        private Bitmap? _bitmap;
        private double _zoom = 1;
        private double _x = 0.5;
        private double _y = 0.5;
        private IPointer? _panPointer;
        private Point _lastPanPosition;

        public event Action<Vector>? PanRequested;
        public event Action<MatchedPreview, Point, double>? WheelZoomRequested;

        public PixelSize? Pixels => _bitmap?.PixelSize;
        public double? PixelScale => _bitmap is not null ? _zoom : null;
        public double FitZoom => Pixels is { } pixels && Bounds.Width > 0 && Bounds.Height > 0
            ? Math.Min(Bounds.Width / pixels.Width, Bounds.Height / pixels.Height) * DisplayScaling
            : 1;
        private double DisplayScaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        private bool CanPanHorizontally => Bounds.Width > 0 && ImageBounds(_zoom).Width - Bounds.Width > 0.001;
        private bool CanPanVertically => Bounds.Height > 0 && ImageBounds(_zoom).Height - Bounds.Height > 0.001;

        public MatchedPreview() => ClipToBounds = true;

        public void SetBitmap(Bitmap? value)
        {
            EndPan();
            _bitmap = value;
            UpdateCursor();
            InvalidateVisual();
        }

        public void SetTransform(double zoom, double x, double y)
        {
            if (_zoom != zoom)
            {
                EndPan();
                _zoom = zoom;
            }
            _x = x;
            _y = y;
            UpdateCursor();
            InvalidateVisual();
        }

        private void UpdateCursor() => Cursor = CanPanHorizontally || CanPanVertically ? PanCursor : null;

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            if (_bitmap is null || e.Delta.Y == 0) return;
            WheelZoomRequested?.Invoke(this, e.GetPosition(this), e.Delta.Y);
            e.Handled = true;
        }

        public Point PanAtZoom(Point anchor, double zoom)
        {
            var current = ImageBounds(_zoom);
            var next = ImageBounds(zoom);
            return new Point(
                AnchoredPan(anchor.X, current.X, current.Width, next.Width, Bounds.Width),
                AnchoredPan(anchor.Y, current.Y, current.Height, next.Height, Bounds.Height));
        }

        private static double AnchoredPan(double pointer, double start, double extent, double nextExtent, double viewport)
        {
            if (nextExtent <= viewport || extent <= 0) return 0.5;
            var fraction = Math.Clamp((pointer - start) / extent, 0, 1);
            return Math.Clamp((fraction * nextExtent - pointer) / (nextExtent - viewport), 0, 1);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            var point = e.GetCurrentPoint(this);
            if (_panPointer is not null || !(CanPanHorizontally || CanPanVertically) ||
                point.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed ||
                !ImageBounds(_zoom).Contains(point.Position)) return;

            _lastPanPosition = point.Position;
            _panPointer = e.Pointer;
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (e.Pointer != _panPointer || _bitmap is null) return;

            var point = e.GetCurrentPoint(this);
            if (!point.Properties.IsLeftButtonPressed)
            {
                EndPan();
                return;
            }

            var delta = _lastPanPosition - point.Position;
            _lastPanPosition = point.Position;
            var target = ImageBounds(_zoom);
            var travelX = target.Width - Bounds.Width;
            var travelY = target.Height - Bounds.Height;
            PanRequested?.Invoke(new Vector(travelX > 0 ? delta.X / travelX : 0, travelY > 0 ? delta.Y / travelY : 0));
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (e.Pointer != _panPointer || e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

            EndPan();
            e.Handled = true;
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            if (e.Pointer == _panPointer) _panPointer = null;
        }

        private void EndPan()
        {
            var pointer = _panPointer;
            _panPointer = null;
            if (pointer?.Captured == this) pointer.Capture(null);
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            if (_bitmap is null || Bounds.Width <= 0 || Bounds.Height <= 0) return;
            // Include the margins in wheel hit-testing while the image is smaller than the viewport.
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
            var topLevel = TopLevel.GetTopLevel(this);
            var origin = topLevel is null ? default : this.TranslatePoint(default, topLevel) ?? default;
            var scaling = topLevel?.RenderScaling ?? 1;
            var bounds = ImageBounds(_zoom);
            double Snap(double coordinate, double viewportOrigin) => Math.Round((coordinate + viewportOrigin) * scaling) / scaling - viewportOrigin;
            using var options = context.PushRenderOptions(new RenderOptions
            {
                BitmapInterpolationMode = _zoom < 1 ? BitmapInterpolationMode.HighQuality : BitmapInterpolationMode.None
            });
            context.DrawImage(_bitmap, new Rect(Snap(bounds.X, origin.X), Snap(bounds.Y, origin.Y), bounds.Width, bounds.Height));
        }

        private Rect ImageBounds(double zoom)
        {
            if (_bitmap is null) return default;
            var pixels = _bitmap.PixelSize;
            var scale = zoom / DisplayScaling;
            var width = pixels.Width * scale;
            var height = pixels.Height * scale;
            var roomX = Bounds.Width - width;
            var roomY = Bounds.Height - height;
            return new Rect(roomX * (roomX < 0 ? _x : 0.5), roomY * (roomY < 0 ? _y : 0.5), width, height);
        }
    }
}
