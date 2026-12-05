using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ImageReducer.Batch;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private readonly Dictionary<SourceFile, (SourcePreview? Preview, long ExpiresAt)> _sourcePreviewCache = [];
    private SourcePreviewWork? _sourcePreviewWork;
    private TaskCompletionSource _sourcePreviewChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _sourcePreviewGeneration;

    private sealed record SourcePreviewWork(SourceFile File, Task<SourcePreview?> Result, CancellationTokenSource Cancellation)
    {
        public int Waiters { get; set; }
        public bool Preempted { get; set; }
    }

    private void ClearSourcePreviews()
    {
        _sourcePreviewGeneration++;
        _sourcePreviewCache.Clear();
        _sourcePreviewWork?.Cancellation.Cancel();
    }

    private void NotifySourcePreviewChanged()
    {
        var signal = _sourcePreviewChanged;
        _sourcePreviewChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.TrySetResult();
    }

    private async Task<SourcePreview?> GetSourcePreviewAsync(SourceFile file, bool focused, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var changed = _sourcePreviewChanged.Task;
            long now = Environment.TickCount64;
            if (_sourcePreviewCache.TryGetValue(file, out var cached) && cached.ExpiresAt > now)
                return cached.Preview;

            var work = _sourcePreviewWork;
            if (work is null && (focused || _focusedImageRequest is null))
            {
                var job = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var maxCpuCores = _state.LimitCpuCores ? Math.Max(1, _state.MaxCpuCores ?? 1) : (int?)null;
                work = new(file, _engine.ReadSourcePreviewAsync(file.Path, maxCpuCores, job.Token), job);
                _sourcePreviewWork = work;
                _ = CacheSourcePreviewAsync(work, _sourcePreviewGeneration);
            }
            if (work is not null && ReferenceEquals(work.File, file) && !work.Cancellation.IsCancellationRequested)
            {
                work.Waiters++;
                try { return await work.Result.WaitAsync(ct); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (!work.Preempted) return null;
                }
                finally
                {
                    work.Waiters--;
                    if (work.Waiters == 0 && !work.Result.IsCompleted) work.Cancellation.Cancel();
                }
            }
            else if (work is not null && focused && !work.Cancellation.IsCancellationRequested)
            {
                work.Preempted = true;
                work.Cancellation.Cancel();
            }
            // Only a focused request may interrupt work. Visible rows wait outside the worker slot.
            await changed.WaitAsync(ct);
        }
    }

    private async Task CacheSourcePreviewAsync(SourcePreviewWork work, int generation)
    {
        try
        {
            var preview = await work.Result;
            if (generation != _sourcePreviewGeneration || work.Cancellation.IsCancellationRequested) return;
            if (_sourcePreviewCache.Count >= 48 && !_sourcePreviewCache.ContainsKey(work.File))
                _sourcePreviewCache.Remove(_sourcePreviewCache.MinBy(entry => entry.Value.ExpiresAt).Key);
            long lifetime = preview is null ? 15_000 : 120_000;
            _sourcePreviewCache[work.File] = (preview, Environment.TickCount64 + lifetime);
        }
        catch (OperationCanceledException) { }
        finally
        {
            _sourcePreviewWork = null;
            work.Cancellation.Dispose();
            NotifySourcePreviewChanged();
        }
    }

    private void ApplySourceImageDetails(SourceFile file, SourcePreview preview)
    {
        if (file.SetImageDetails(preview.Format, preview.Width, preview.Height) && file.Included)
            UpdateSourceResizeWarning();
    }

    private void AttachSourceRowPreview(Border icon, SourceFile file)
    {
        var placeholder = icon.Child;
        CancellationTokenSource? active = null;
        bool visible = false;

        async Task LoadAsync()
        {
            using var request = new CancellationTokenSource();
            active = request;
            try
            {
                await Task.Delay(120, request.Token);
                var preview = await GetSourcePreviewAsync(file, focused: false, request.Token);
                if (preview is null || active != request || request.IsCancellationRequested) return;
                ApplySourceImageDetails(file, preview);
                if (preview.Thumbnail is not { } pixels) return;
                using var input = new MemoryStream(pixels, writable: false);
                icon.Child = new Image { Source = new Bitmap(input), Stretch = Stretch.UniformToFill };
            }
            catch (Exception ex) when (ex is OperationCanceledException or ArgumentException or InvalidOperationException) { }
            finally { if (active == request) active = null; }
        }

        void Clear()
        {
            active?.Cancel();
            active = null;
            if (icon.Child is Image { Source: Bitmap bitmap })
            {
                icon.Child = placeholder;
                bitmap.Dispose();
            }
        }

        icon.ClipToBounds = true;
        icon.EffectiveViewportChanged += (_, args) =>
        {
            bool inViewport = args.EffectiveViewport.Width > 0 && args.EffectiveViewport.Height > 0 &&
                args.EffectiveViewport.Intersects(new Rect(icon.Bounds.Size));
            if (visible == inViewport) return;
            visible = inViewport;
            if (!visible) Clear();
            else if (file.CanPreview == true && file.Bytes > 0) _ = LoadAsync();
        };
        icon.DetachedFromVisualTree += (_, _) =>
        {
            visible = false;
            Clear();
        };
    }
}
