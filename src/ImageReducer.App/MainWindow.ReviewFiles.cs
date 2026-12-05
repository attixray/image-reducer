using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using ImageReducer.Batch;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private Control ReviewFileActions(Window owner, string path)
    {
        var open = new MenuItem { Header = T("Open source file") };
        open.Click += async (_, _) => await OpenReviewedFileAsync(owner, path, reveal: false);
        var reveal = new MenuItem
        {
            Header = T(OperatingSystem.IsWindows() ? "Reveal in File Explorer" : "Open containing folder")
        };
        reveal.Click += async (_, _) => await OpenReviewedFileAsync(owner, path, reveal: true);

        var label = T("Source file actions");
        var menu = new ContextMenu { Items = { open, reveal } };
        Button button = ActionButton(label, subtle: true);
        button.Content = LineIcon("more", size: 15, inheritForeground: true);
        button.MinHeight = 24;
        button.Padding = new Thickness(4);
        button.ContextMenu = menu;
        button.Click += (_, _) => menu.Open(button);
        SetHelp(button, label);
        return button;
    }

    private readonly SemaphoreSlim _visibleReviewThumbnailLimit = new(1);

    private void AttachVisibleReviewThumbnail(Border icon, PlanRow row)
    {
        var placeholder = icon.Child;
        CancellationTokenSource? active = null;
        icon.ClipToBounds = true;
        icon.AttachedToVisualTree += async (_, _) =>
        {
            if (active is not null) return;
            using var request = new CancellationTokenSource();
            active = request;
            try
            {
                await Task.Delay(180, request.Token);
                await _visibleReviewThumbnailLimit.WaitAsync(request.Token);
                try
                {
                    request.CancelAfter(TimeSpan.FromSeconds(4));
                    var bytes = await _engine.ReviewThumbnailAsync(row, request.Token);
                    if (bytes is null || active != request || request.IsCancellationRequested) return;
                    using var input = new MemoryStream(bytes, writable: false);
                    icon.Child = new Image { Source = new Bitmap(input), Stretch = Stretch.UniformToFill };
                }
                finally { _visibleReviewThumbnailLimit.Release(); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                InvalidOperationException or OperationCanceledException or Win32Exception) { }
            finally { if (active == request) active = null; }
        };
        icon.DetachedFromVisualTree += (_, _) =>
        {
            active?.Cancel();
            active = null;
            if (icon.Child is Image { Source: Bitmap image })
            {
                icon.Child = placeholder;
                image.Dispose();
            }
        };
    }

    private async Task OpenReviewedFileAsync(Window owner, string path, bool reveal)
    {
        try
        {
            if (await Task.Run(() => File.Exists(path)))
            {
                if (!reveal && await owner.Launcher.LaunchFileInfoAsync(new FileInfo(path))) return;
                if (reveal && OperatingSystem.IsWindows())
                {
                    var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                    using var process = Process.Start(new ProcessStartInfo(explorer, $"/select,\"{path}\"") { UseShellExecute = false });
                    if (process is not null) return;
                }
                else if (reveal && Path.GetDirectoryName(path) is { } folder &&
                    await owner.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder))) return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException) { }
        if (owner.IsVisible)
            await ShowMessageAsync(T("Image Reducer"), T(reveal ? "The source file could not be revealed." : "The source file could not be opened."), owner);
    }

    private void AttachReviewThumbnail(Control file, PlanRow row)
    {
        if (!BatchEngine.CanPreviewReviewFile(row))
        {
            ToolTip.SetTip(file, row.Path);
            return;
        }

        var image = new Image { MaxWidth = 320, MaxHeight = 240, Stretch = Stretch.Uniform, IsVisible = false };
        var status = Hint(T("Loading preview…"));
        var name = Text(row.Path, 12, wrap: true);
        name.MaxWidth = 320;
        ToolTip.SetTip(file, Stack(5, image, status, name));
        ToolTip.SetShowDelay(file, 550);
        CancellationTokenSource? active = null;

        void ClearPreview()
        {
            var request = active;
            active = null;
            request?.Cancel();
            if (image.Source is Bitmap bitmap)
            {
                image.Source = null;
                bitmap.Dispose();
            }
            image.IsVisible = false;
        }

        file.PropertyChanged += async (_, change) =>
        {
            if (change.Property != ToolTip.IsOpenProperty) return;
            ClearPreview();
            if (!ToolTip.GetIsOpen(file)) return;
            status.Text = T("Loading preview…");
            status.IsVisible = true;
            using var request = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            active = request;
            try
            {
                var bytes = await _engine.ReviewThumbnailAsync(row, request.Token);
                if (active != request || request.IsCancellationRequested) return;
                if (bytes is null)
                {
                    status.Text = T("Preview unavailable");
                    return;
                }
                using var input = new MemoryStream(bytes, writable: false);
                image.Source = new Bitmap(input);
                image.IsVisible = true;
                status.IsVisible = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                InvalidOperationException or OperationCanceledException or Win32Exception)
            {
                if (active == request) status.Text = T("Preview unavailable");
            }
            finally { if (active == request) active = null; }
        };
        file.DetachedFromVisualTree += (_, _) => ClearPreview();
    }
}
