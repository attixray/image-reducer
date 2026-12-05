using ImageReducer.Batch.Files;

namespace ImageReducer.Batch;

internal sealed class CodecTempFiles(string parent, IDisposable parentGuard, int slots, Action<InventoryIssue> reportIssue) : IDisposable
{
    private readonly Dictionary<string, FileSnapshot> owned = new(StringComparer.Ordinal);
    private readonly List<FileStream> pins = [];
    internal string Parent { get; } = parent;

    internal string[] Reserve()
    {
        var names = new string[slots];
        for (var index = 0; index < names.Length; index++)
        {
            var name = $".ImgReduce-{Guid.NewGuid():N}.tmp";
            var path = Path.Combine(Parent, name);
            // Create exclusively and deny replacement while the worker has permission to write.
            var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            try
            {
                owned.Add(name, FilePaths.ReadStamp(file, path));
                pins.Add(file);
            }
            catch
            {
                file.Dispose();
                File.Delete(path);
                throw;
            }
            names[index] = name;
        }
        return names;
    }

    internal void ReleasePins()
    {
        foreach (var file in pins) file.Dispose();
        pins.Clear();
    }

    internal string Resolve(string name)
    {
        if (!owned.ContainsKey(name)) throw new InvalidDataException("The worker returned an unassigned temporary file.");
        var path = Path.Combine(Parent, name);
        FilePaths.CheckRegular(path);
        return path;
    }

    internal void ConfirmOwnership(string path, FileSnapshot snapshot)
    {
        if (!owned.TryGetValue(Path.GetFileName(path), out var reservation) || !SameFile(reservation, snapshot))
            throw new IOException("The temporary output no longer matches its reservation.");
    }

    internal void DiscardExcept(string? keep = null)
    {
        ReleasePins();
        foreach (var (name, reservation) in owned.ToArray())
        {
            var path = Path.Combine(Parent, name);
            if (path == keep) continue;
            owned.Remove(name);
            try
            {
                if (FilePaths.Attributes(path) is null) continue;
                using var file = FilePaths.OpenRead(path, allowDeleteByHandle: OperatingSystem.IsWindows());
                if (!SameFile(reservation, FilePaths.ReadStamp(file, path)))
                    throw new IOException("The temporary file was replaced.");
                if (OperatingSystem.IsWindows()) FilePaths.DeleteHandle(file.SafeFileHandle);
                else File.Delete(path);
            }
            catch (Exception ex) when (FilePaths.Recoverable(ex))
            {
                reportIssue(new(path, $"Could not remove a conversion temporary file: {ex.Message}"));
            }
        }
    }

    private static bool SameFile(FileSnapshot reserved, FileSnapshot current) =>
        reserved.Times.CreationUtc == current.Times.CreationUtc &&
        (reserved.Identity is null || current.Identity == reserved.Identity);

    internal static bool IsStageName(ReadOnlySpan<char> name) => name.Length == 47 &&
        name.StartsWith(".ImgReduce-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal) &&
        Guid.TryParseExact(name.Slice(11, 32), "N", out _);

    public void Dispose()
    {
        try { DiscardExcept(); }
        finally { parentGuard.Dispose(); }
    }
}
