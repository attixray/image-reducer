using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private FocusedImagePane? _focusedImagePane;
    private CancellationTokenSource? _focusedImageRequest;

    private Control BuildFocusedImagePane()
    {
        var image = new Image { Stretch = Stretch.Uniform, IsVisible = false };
        var photo = new Canvas { ClipToBounds = true, Children = { image } };
        var backdrop = new Border
        {
            IsVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = RelativePoint.TopLeft,
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0, 20, 32, 24), 0),
                    new GradientStop(Color.FromArgb(228, 20, 32, 24), 1)
                }
            }
        };
        var label = Text(T("Focused image"), 11, FontWeight.SemiBold);
        var name = Text(null, 22, FontWeight.SemiBold);
        var facts = Text(null, 12);
        var status = Text(null, 12);
        foreach (var text in new[] { label, name, facts, status }) text.Foreground = Brushes.White;

        var compare = ActionButton(T("Compare output quality"), PreviewSelectedOutputAsync, icon: "compare");
        compare.HotKey = new KeyGesture(Key.P, KeyModifiers.Control);
        compare.Background = _colors.Band;
        compare.Foreground = _colors.OnBand;
        compare.BorderBrush = _colors.OnBand;
        compare.Resources["ButtonForegroundPointerOver"] = _colors.Text;
        compare.Resources["ButtonForegroundPressed"] = _colors.Text;
        compare.Resources["ButtonBackgroundDisabled"] = _colors.Band;
        compare.Resources["ButtonForegroundDisabled"] = _colors.BandMuted;
        compare.VerticalAlignment = VerticalAlignment.Bottom;
        _previewButton = compare;

        var caption = Across(Stack(2, label, name, facts, status), compare);
        caption.ColumnSpacing = 12;
        caption.Margin = new Thickness(14, 12);
        caption.VerticalAlignment = VerticalAlignment.Bottom;
        var host = new Border
        {
            Height = 156, Background = _colors.Band, CornerRadius = new CornerRadius(6), ClipToBounds = true,
            Child = new Grid { Children = { photo, backdrop, caption } }
        };
        var pane = new FocusedImagePane(photo, image, backdrop, name, facts, status);
        photo.SizeChanged += (_, _) => pane.PlaceImage();
        _focusedImagePane = pane;
        host.DetachedFromVisualTree += (_, _) =>
        {
            if (ReferenceEquals(_focusedImagePane, pane)) ClearFocusedImagePane();
        };
        return host;
    }

    private void ClearFocusedImagePane()
    {
        _focusedImageRequest?.Cancel();
        _focusedImageRequest = null;
        NotifySourcePreviewChanged();
        if (_focusedImagePane is not { } pane) return;
        _focusedImagePane = null;
        pane.ClearBitmap();
    }

    private void RefreshFocusedImage()
    {
        if (_focusedImagePane is not { } pane) return;
        _focusedImageRequest?.Cancel();
        _focusedImageRequest = null;
        NotifySourcePreviewChanged();
        pane.Initialized = true;
        pane.ClearBitmap();
        var file = _focusedSourceFile;
        pane.Name.Text = file is null ? T("No image selected") : DisplayName(file.Path);
        ToolTip.SetTip(pane.Name, file?.Path);
        pane.Facts.IsVisible = file is not null;
        if (file is not null) pane.SetFacts(file);
        pane.Status.IsVisible = file is not null;
        if (file is null) return;
        if (file.CanPreview == false || file.Bytes <= 0)
        {
            pane.Status.Text = T("Preview unavailable");
            return;
        }
        pane.Status.Text = T("Loading preview…");
        if (file.CanPreview == true) _ = LoadFocusedImageAsync(file, pane);
    }

    private async Task LoadFocusedImageAsync(SourceFile file, FocusedImagePane pane)
    {
        using var request = new CancellationTokenSource();
        _focusedImageRequest = request;
        var ct = request.Token;
        try
        {
            await Task.Delay(110, ct);
            var preview = await GetSourcePreviewAsync(file, focused: true, ct);
            if (!ReferenceEquals(_focusedImageRequest, request) || ct.IsCancellationRequested) return;
            if (preview is not null)
            {
                ApplySourceImageDetails(file, preview);
                pane.SetFacts(file);
            }
            if (preview?.Thumbnail is not { } bytes)
            {
                pane.Status.Text = T("Preview unavailable");
                return;
            }
            using var stream = new MemoryStream(bytes, writable: false);
            pane.Image.Source = new Bitmap(stream);
            pane.PlaceImage();
            pane.Image.IsVisible = true;
            pane.Backdrop.IsVisible = true;
            pane.Status.IsVisible = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or OperationCanceledException or Win32Exception)
        {
            if (ReferenceEquals(_focusedImageRequest, request)) pane.Status.Text = T("Preview unavailable");
        }
        finally
        {
            if (ReferenceEquals(_focusedImageRequest, request))
            {
                if (ct.IsCancellationRequested) pane.Status.Text = T("Preview unavailable");
                _focusedImageRequest = null;
                NotifySourcePreviewChanged();
            }
        }
    }

    private sealed record FocusedImagePane(Canvas Photo, Image Image, Border Backdrop, TextBlock Name, TextBlock Facts, TextBlock Status)
    {
        public bool Initialized { get; set; }

        public void SetFacts(SourceFile file)
        {
            var format = file.Format + "  ·  " + FormatBytes(file.Bytes);
            Facts.Text = file.Dimensions == "—" ? format : file.Dimensions + "  ·  " + format;
        }

        public void PlaceImage()
        {
            if (Image.Source is not Bitmap bitmap || Photo.Bounds.Width <= 0 || Photo.Bounds.Height <= 0) return;
            var frame = Photo.Bounds.Size;
            var scale = Math.Max(frame.Width / bitmap.Size.Width, frame.Height / bitmap.Size.Height);
            Image.Width = bitmap.Size.Width * scale;
            Image.Height = bitmap.Size.Height * scale;
            Canvas.SetLeft(Image, (frame.Width - Image.Width) / 2);
            Canvas.SetTop(Image, (frame.Height - Image.Height) / 3);
        }

        public void ClearBitmap()
        {
            if (Image.Source is Bitmap bitmap)
            {
                Image.Source = null;
                bitmap.Dispose();
            }
            Image.IsVisible = false;
            Backdrop.IsVisible = false;
        }
    }
}
