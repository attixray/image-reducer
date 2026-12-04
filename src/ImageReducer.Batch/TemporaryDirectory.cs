using ImageReducer.Batch.Files;

namespace ImageReducer.Batch;

internal sealed class TemporaryDirectory : IDisposable
{
    private string? _path;
    public string Path => _path ??= Directory.CreateTempSubdirectory("ImageReducer-").FullName;
    private bool _disposed;
    private IDisposable? _parentGuard;
    internal bool IsCreated => _path is not null;

    internal void CreateIn(string parent, IDisposable parentGuard)
    {
        var path = System.IO.Path.Combine(parent, ".image-reducer-work-" + Guid.NewGuid().ToString("N"));
        if (FilePaths.Attributes(path) is not null) throw new IOException("The codec workspace path is already occupied.");
        Directory.CreateDirectory(path);
        _path = path;
        if (OperatingSystem.IsWindows()) File.SetAttributes(path, FileAttributes.Hidden);
        _parentGuard = parentGuard;
    }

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

    public void DiscardUnusedFiles(IEnumerable<string?> candidates)
    {
        if (_path is null) return;
        var keep = candidates.OfType<string>().ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in Directory.EnumerateFiles(_path, "*", options))
                if (!keep.Contains(file)) File.Delete(file);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_path is null) return;
        try { Directory.Delete(_path, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally { _parentGuard?.Dispose(); }
    }
}
