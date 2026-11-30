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

    private string? PreviewSource => !_inventoryLoading && !_recovering && _focusedSourceFile is { } file && IsConvertible(file) ? file.Path : null;

    private async Task PreviewSelectedOutputAsync()
    {
        if (_previewOpen || PreviewSource is not { } path) return;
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
        var window = NewDialog(title, 994, 779);
        var settings = CaptureSettings() with { Sources = [path], ExcludedPaths = [] };
        using var cancel = new CancellationTokenSource();
        var loading = true;
        var closed = false;
        Window closeTarget = window;
        var cancelButton = ActionButton(T("Cancel"), () => CloseAsync(window));
        var view = BuildSampleView(window, cancelButton);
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
                    if (samples.Items.Count == 0) view.ShowIssue(T("This file has no eligible output under the current rules."));
                    else view.Complete(samples.Items.Single());
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception exception)
            {
                if (!closed && !cancel.IsCancellationRequested) view.ShowIssue(F("Preview failed. {0}", exception.Message));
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

    private (Action<BatchProgress> Report, Action Cancel, Action<SampleItem> Complete, Action<string> ShowIssue, Action Release)
        BuildSampleView(Window window, Button cancel)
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
        var sourceTitle = Text(T("Original"), 15, FontWeight.SemiBold);
        var resultTitle = Text(T("Selected output"), 15, FontWeight.SemiBold);
        var sourceZoom = Text("", 13, FontWeight.SemiBold);
        var resultZoom = Text("", 13, FontWeight.SemiBold);
        foreach (var label in new[] { sourceZoom, resultZoom })
            ToolTip.SetTip(label, T("At 100%, one image pixel spans one screen pixel."));
        var sourceFacts = Text("—", 12, muted: true);
        var resultFacts = Text("—", 12, muted: true);
        var sourceStatus = Hint(T("Preview unavailable"));
        var resultStatus = Hint(T("Waiting for the original…"));
        var sourceStage = Hint(T("Scanning sources"));
        var resultStage = Hint(T("Processing output candidates"));
        var sourceBusy = PreviewActivity(sourceStage);
        var resultBusy = PreviewActivity(resultStage);
        sourceBusy.IsVisible = true;
        sourceStatus.IsVisible = false;
        resultBusy.IsVisible = false;
        var inspectLabel = T("Hold to inspect unresized encoded alternative");
        var inspectText = Text(inspectLabel, 12.5, FontWeight.SemiBold, wrap: true);
        inspectText.ClearValue(TextBlock.ForegroundProperty);
        var inspect = new HoldPreviewButton { Content = inspectText, HorizontalAlignment = HorizontalAlignment.Right, IsEnabled = false };
        StyleActionButton(inspect);
        AutomationProperties.SetName(inspect, inspectLabel);
        ToolTip.SetShowOnDisabled(inspect, true);
        var alternativeUnavailable = Hint("");
        alternativeUnavailable.IsVisible = false;
        alternativeUnavailable.TextAlignment = TextAlignment.Right;
        var zoom = SliderControl(T("Zoom"), 1, 20, 1);
        zoom.IsEnabled = false;
        zoom.MinWidth = 60;
        zoom.SmallChange = 0.25;
        zoom.LargeChange = 1;
        var zoomHelp = T("Magnification of the original image, from 1x to 20x.");
        ToolTip.SetTip(zoom, zoomHelp);
        AutomationProperties.SetHelpText(zoom, zoomHelp);
        var zoomDisplay = Text(F("{0:0.##}x", zoom.Value), 12, muted: true);
        zoomDisplay.MinWidth = 36;
        zoomDisplay.TextAlignment = TextAlignment.Right;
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

        Button ActualSizeButton(Action showActualSize, string description)
        {
            var button = ActionButton(T("1:1"), () =>
            {
                showActualSize();
                return Task.CompletedTask;
            });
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
            StyleActionButton(fit, active: fit.IsChecked == true);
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
            zoomDisplay.Text = fit.IsChecked == true ? "—" : F("{0:0.##}x", zoom.Value);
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

        void ShowResult(bool showAlternative)
        {
            if (item is null) return;
            resultTitle.Text = T(showAlternative ? "Unresized encoded alternative" : "Selected output");
            ToolTip.SetTip(resultTitle, resultTitle.Text);
            var bytes = showAlternative ? item.AlternativeBytes.GetValueOrDefault() : item.OutputBytes;
            if (bytes > 0)
                SetPreviewFacts(resultFacts, showAlternative ? item.AlternativeImage : item.OutputImage, bytes,
                    Difference(item.SourceBytes, bytes));
            else
            {
                resultFacts.Text = T("No eligible output");
                ToolTip.SetTip(resultFacts, resultFacts.Text);
            }
            var bitmap = showAlternative ? alternativeBitmap : outputBitmap;
            result.SetBitmap(bitmap);
            resultStatus.IsVisible = bitmap is null;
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
        resetZoom.MinHeight = 26;
        resetZoom.IsEnabled = false;
        resetZoom.Padding = new Thickness(6, 2);
        var resetHelp = T("Center both images and show the original at 100%.");
        ToolTip.SetTip(resetZoom, resetHelp);
        AutomationProperties.SetHelpText(resetZoom, resetHelp);
        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto"),
            ColumnSpacing = 7
        };
        Put(toolbar, Text(T("Zoom:"), 12, FontWeight.SemiBold), 0);
        Put(toolbar, zoom, 1);
        Put(toolbar, zoomDisplay, 2);
        Put(toolbar, resetZoom, 3);
        Put(toolbar, fit, 4);
        var toolbarViewport = new ScrollViewer
        {
            Content = toolbar, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var compare = Across(
            PreviewCard(sourceTitle, Row(6, sourceActual, sourceZoom), sourceFacts, source, sourceStatus, sourceBusy),
            PreviewCard(resultTitle, Row(6, resultActual, resultZoom), resultFacts, result, resultStatus, resultBusy), "*,*");
        compare.ColumnSpacing = 10;
        var details = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"), RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnSpacing = 10, RowSpacing = 5
        };
        details.ColumnDefinitions[1].MaxWidth = 255;
        Put(details, Text(T("Why this result?"), 13, FontWeight.SemiBold), 0);
        Put(details, inspect, 1);
        var note = Hint("");
        var notes = Scroll(note);
        notes.MaxHeight = 110;
        Put(details, notes, 0, 1);
        var close = ActionButton(T("Close"), () => CloseAsync(window), primary: true);
        close.IsVisible = false;
        var footerAction = new Grid { HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, close } };
        var inspectStatus = Across(alternativeUnavailable, footerAction);
        inspectStatus.ColumnSpacing = 8;
        inspectStatus.VerticalAlignment = VerticalAlignment.Top;
        Put(details, inspectStatus, 1, 1);
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 10, Margin = new Thickness(19, 13) };
        Put(body, toolbarViewport, 0);
        Put(body, compare, 0, 1);
        Put(body, details, 0, 2);
        inspect.HoldingChanged += ShowResult;
        window.ScalingChanged += ScalingChanged;
        window.Deactivated += StopInspection;
        window.Closing += CloseInspection;
        window.Content = body;
        UpdateZoom();
        return (Report, () => note.Text = T("Canceling…"), Complete, Finish, ReleasePreviews);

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
            resultStatus.IsVisible = false;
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

        void Finish(string message)
        {
            sourceBusy.IsVisible = resultBusy.IsVisible = false;
            sourceStatus.Text = resultStatus.Text = T("Preview unavailable");
            sourceStatus.IsVisible = sourceBitmap is null;
            resultStatus.IsVisible = outputBitmap is null;
            note.Text = message;
            cancel.IsVisible = false;
            close.IsVisible = true;
        }

        void Complete(SampleItem completed)
        {
            item = completed;
            SetOriginal(item.SourcePreview);
            SetPreviewFacts(sourceFacts, item.SourceImage, item.SourceBytes);
            outputBitmap = PathComparer.Equals(item.OutputPreview, item.SourcePreview) ? sourceBitmap : LoadPreview(item.OutputPreview);
            // Decode the alternative before enabling the hold button so pointer and key releases stay immediate.
            var hasAlternative = item.AlternativeBytes is > 0 && item.AlternativePreview is not null;
            if (hasAlternative) alternativeBitmap = LoadPreview(item.AlternativePreview);
            inspect.IsEnabled = alternativeBitmap is not null;
            alternativeUnavailable.IsVisible = !inspect.IsEnabled;
            if (!inspect.IsEnabled)
                alternativeUnavailable.Text = T(hasAlternative
                    ? "The unresized encoded alternative could not be displayed."
                    : "No unresized encoded alternative is available for this image and profile.");
            var help = inspect.IsEnabled
                ? T("Hold the mouse button, Space, or Enter to inspect. Release to return to the selected output.")
                : alternativeUnavailable.Text;
            ToolTip.SetTip(inspect, help);
            AutomationProperties.SetHelpText(inspect, help);

            ShowResult(false);
            Finish(item.Decision);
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
        return Stack(9, new ProgressBar { Height = 5, Width = 88, IsIndeterminate = true, Foreground = _colors.Accent }, caption);
    }

    private Control PreviewCard(TextBlock title, Control zoom, TextBlock facts, MatchedPreview visual, Control placeholder, Control activity)
    {
        var content = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 8 };
        Put(content, Stack(3, Across(title, zoom), facts), 0);
        var crop = new Grid { Children = { visual, placeholder, activity } };
        foreach (var overlay in new[] { placeholder, activity })
        {
            overlay.HorizontalAlignment = HorizontalAlignment.Center;
            overlay.VerticalAlignment = VerticalAlignment.Center;
            overlay.Margin = new Thickness(12);
            overlay.IsHitTestVisible = false;
        }
        Put(content, new Border { Child = crop, Background = _colors.Subtle, CornerRadius = new CornerRadius(5), ClipToBounds = true }, 0, 1);
        var card = Surface(content, new Thickness(11));
        card.VerticalAlignment = VerticalAlignment.Stretch;
        return card;
    }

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
