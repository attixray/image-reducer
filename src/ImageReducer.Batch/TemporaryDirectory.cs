using ImageReducer.Batch.Files;

namespace ImageReducer.Batch;

internal sealed class TemporaryDirectory : IDisposable
{
    private string? _path;
    public string Path => _path ??= Directory.CreateTempSubdirectory("ImageReducer-").FullName;
    private bool _disposed;
    public string NewAttempt()
    {
        var child = System.IO.Path.Combine(Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(child);
        return child;
    }

    public static string ResolveFile(string directory, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Worker returned an empty file name.");
        var root = System.IO.Path.GetFullPath(directory);
        var file = System.IO.Path.GetFullPath(value, root);
        // Worker outputs are regular direct children; an escaped or linked path is never a candidate.
        if (!string.Equals(System.IO.Path.GetDirectoryName(file), root, OperatingSystem.IsWindows() ?
            StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            System.IO.Path.GetFileName(file).Contains(':') || !File.Exists(file) ||
            (File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Worker referenced an invalid staging file.");
        return file;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_path is null) return;
        try { Directory.Delete(_path, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
