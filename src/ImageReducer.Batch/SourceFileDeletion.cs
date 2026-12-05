namespace ImageReducer.Batch.Files;

public sealed class SourceFileDeletion
{
    private readonly string _path;
    private readonly FileSnapshot _snapshot;

    private SourceFileDeletion(string path, FileSnapshot snapshot, string? recycleUnavailable)
    {
        _path = path;
        _snapshot = snapshot;
        RecycleUnavailable = recycleUnavailable;
    }

    public string? RecycleUnavailable { get; }

    public static async Task<SourceFileDeletion> PrepareAsync(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new IOException("Verified file deletion requires Windows.");
        path = FilePaths.Normalize(path);
        var recycleUnavailable = WindowsRecycle.UnavailableReason(path);
        var snapshot = await FileSnapshot.CaptureAsync(path, CancellationToken.None, digest: false).ConfigureAwait(false);
        return new SourceFileDeletion(path, snapshot, recycleUnavailable);
    }

    public async Task DeleteAsync()
    {
        if (RecycleUnavailable is null)
        {
            var result = await WindowsRecycle.SendAsync(_path, _snapshot).ConfigureAwait(false);
            if (!result.Confirmed) throw new IOException(result.Reason ?? "The Windows Shell did not confirm recycling the file.");
            return;
        }

        using var guard = FilePaths.GuardParent(_path);
        using var file = FilePaths.OpenRead(_path, allowDeleteByHandle: true);
        var current = await _snapshot.ReadComparableAsync(file, _path).ConfigureAwait(false);
        if (!_snapshot.Matches(current)) throw new IOException("The source file changed after it was selected for deletion.");
        if (WindowsRecycle.UnavailableReason(_path) is null) throw new IOException("The Recycle Bin setting changed before deletion.");
        FilePaths.DeleteHandle(file.SafeFileHandle);
    }
}
