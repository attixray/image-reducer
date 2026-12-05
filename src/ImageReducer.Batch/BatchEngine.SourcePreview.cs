using System.Text.Json;
using ImageReducer.Batch.Files;

namespace ImageReducer.Batch;

public sealed record SourcePreview(string Format, int Width, int Height, byte[]? Thumbnail);

public sealed partial class BatchEngine
{
    /// <summary>Reads dimensions and, where supported, a bounded thumbnail from one source file.</summary>
    public Task<SourcePreview?> ReadSourcePreviewAsync(string sourcePath, int? maxCpuCores, CancellationToken ct) =>
        Task.Run(async () =>
        {
            try
            {
                var path = FilePaths.Normalize(sourcePath);
                using var guard = FilePaths.GuardParent(path);
                await using var source = FilePaths.OpenRead(path);
                var stamp = FilePaths.ReadStamp(source, path);
                if (stamp.Bytes == 0) return null;
                using var cpuLimit = WorkerCpuLimit.Create(maxCpuCores);
                await using var worker = new WorkerClient(background: true, cpuLimit: cpuLimit);
                var profile = new ProcessingProfile();

                ImageInspection? info = null;
                byte[]? bytes = null;
                if (stamp.Bytes <= 24 * 1024 * 1024)
                {
                    using var temp = new TemporaryDirectory();
                    try
                    {
                        var preview = await worker.RequestAsync("thumbnail", path, profile, temp, true,
                            (result, stage) => (
                                Info: result.TryGetProperty("sourceInfo", out var details)
                                    ? details.Deserialize<ImageInspection>(WorkerClient.Json) : null,
                                File: ResolveOptional(result, "sourcePreview", stage!)), ct).ConfigureAwait(false);
                        info = preview.Info;
                        if (preview.File is { } previewPath && new FileInfo(previewPath).Length <= 1024 * 1024)
                            bytes = await File.ReadAllBytesAsync(previewPath, ct).ConfigureAwait(false);
                    }
                    catch (InvalidDataException)
                    {
                        // Some supported containers expose dimensions but cannot produce a pixel preview.
                    }
                }
                info ??= await worker.RequestAsync("inspect", path, profile, null, false,
                    (result, _) => result.Deserialize<ImageInspection>(WorkerClient.Json), ct).ConfigureAwait(false);
                var current = FilePaths.ReadStamp(source, path);
                if (info is not { Width: > 0, Height: > 0, Format: "jpeg" or "jxl" or "png" or "webp" or "heif" or "avif" } ||
                    !stamp.MatchesStamp(current)) return null;

                return new SourcePreview(info.Format, info.Width, info.Height, bytes);
            }
            catch (Exception ex) when (FileError(ex) || ex is WorkerCpuLimitException) { return null; }
        }, ct);
}
