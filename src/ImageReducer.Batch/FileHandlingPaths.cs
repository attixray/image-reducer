using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace ImageReducer.Batch.Files;

public sealed partial record FileSnapshot
{
    private const int SampleBytes = 4096;
    internal const int FullFingerprintLimit = 16 * 1024;
    public static Task<FileSnapshot> CaptureAsync(string path, CancellationToken ct = default) => CaptureAsync(path, ct, false);

    internal static async Task<FileSnapshot> CaptureAsync(string path, CancellationToken ct, bool streams,
        bool digest = true, bool fingerprint = true)
    {
        path = FilePaths.Normalize(path);
        using var guard = FilePaths.GuardParent(path);
        await using var file = FilePaths.OpenRead(path);
        return await CaptureAsync(file, path, digest, ct, fingerprint, streams).ConfigureAwait(false);
    }

    public bool Matches(FileSnapshot current) => SameFileAndTimes(current)
        && (Sha256 is not null ? Sha256 == current.Sha256 : SampleSha256 is not null ? SampleSha256 == current.SampleSha256
            : ChangeTime is null || ChangeTime == current.ChangeTime);

    internal bool HasStableStamp => Identity is not null && ChangeTime is not (null or 0);

    internal bool MatchesStamp(FileSnapshot current) => SameFileAndTimes(current) && (ChangeTime is null || ChangeTime == current.ChangeTime);

    private bool SameFileAndTimes(FileSnapshot current) => Bytes == current.Bytes && Times.CreationUtc == current.Times.CreationUtc
        && Times.ModifiedUtc == current.Times.ModifiedUtc && (Identity is null || Identity == current.Identity);

    internal bool SameContent(FileSnapshot current) => Bytes == current.Bytes && Sha256 is not null && Sha256 == current.Sha256;
    internal bool StreamsMatch(FileSnapshot current) => NamedStreams is null ||
        (current.NamedStreams is not null && NamedStreams.SequenceEqual(current.NamedStreams));

    internal static async Task<FileSnapshot> CaptureAsync(FileStream file, string path, bool digest, CancellationToken ct,
        bool fingerprint = true, bool streams = false)
    {
        var stamp = FilePaths.ReadStamp(file, path);
        string? sample = null;
        string? hash = null;
        if (fingerprint && stamp.Bytes > FullFingerprintLimit)
        {
            var windows = new byte[SampleBytes * 3];
            file.Position = 0;
            await file.ReadExactlyAsync(windows.AsMemory(0, SampleBytes), ct).ConfigureAwait(false);
            file.Position = stamp.Bytes / 2 - SampleBytes / 2;
            await file.ReadExactlyAsync(windows.AsMemory(SampleBytes, SampleBytes), ct).ConfigureAwait(false);
            file.Position = stamp.Bytes - SampleBytes;
            await file.ReadExactlyAsync(windows.AsMemory(SampleBytes * 2, SampleBytes), ct).ConfigureAwait(false);
            sample = Convert.ToHexString(SHA256.HashData(windows));
        }
        if (digest || fingerprint && (stamp.Bytes <= FullFingerprintLimit || stamp.Identity is null || stamp.ChangeTime is null))
        {
            file.Position = 0;
            hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
        }
        var named = streams ? await FilePaths.CaptureNamedStreamsAsync(file, path, ct).ConfigureAwait(false) : null;
        if (!stamp.Matches(FilePaths.ReadStamp(file, path))) throw new IOException("The file changed while being read.");
        file.Position = 0;
        return stamp with { Sha256 = hash, SampleSha256 = sample, NamedStreams = named };
    }
}

internal static class FilePaths
{
    private const uint ReadAttributes = 0x80;
    private const uint WriteAttributes = 0x100;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x10000;
    private const uint CreateNew = 1;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const uint Overlapped = 0x40000000;
    private const int FileBasicInfo = 0;
    private const int FileDispositionInfo = 4;
    private const int FileRenameInfo = 3;
    private const int FileDispositionInfoEx = 21;
    private const int FileIdInfo = 18;
    private const int FileCaseSensitiveInfo = 23;

    internal static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new IOException("Windows device paths are not accepted as user paths.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (OperatingSystem.IsWindows() && full[Path.GetPathRoot(full)!.Length..].Contains(':'))
            throw new IOException("Windows alternate streams are not accepted as file paths.");
        return full;
    }

    internal static string Combine(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) throw new IOException("Expected a relative file path.");
        foreach (var segment in relative.Replace('\\', '/').Split('/'))
        {
            if (segment is "" or "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.')
                || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || segment.Contains(':') || IsDosDevice(segment))
                throw new IOException("The relative path contains an unsafe component.");
        }
        var path = Normalize(Path.Combine(root, relative));
        if (!IsUnder(path, root)) throw new IOException("The relative path leaves the destination folder.");
        return path;
    }

    internal static bool IsUnder(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative is "." or ".." || Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
        if (!OperatingSystem.IsWindows()) return true;
        var parent = Path.GetDirectoryName(path);
        for (var i = 1; i < relative.Split(Path.DirectorySeparatorChar).Length; i++) parent = Path.GetDirectoryName(parent!);
        return parent is not null && SamePath(parent, root);
    }

    internal static bool SamePath(string left, string right)
    {
        if (StringComparer.Ordinal.Equals(left, right)) return true;
        if (!OperatingSystem.IsWindows() || !StringComparer.OrdinalIgnoreCase.Equals(left, right)) return false;
        var leftName = Path.GetFileName(left);
        var rightName = Path.GetFileName(right);
        var parent = Path.GetDirectoryName(left);
        var other = Path.GetDirectoryName(right);
        if (parent is null || other is null) return parent == other;
        return SamePath(parent, other) && GetNameComparer(parent).Equals(leftName, rightName);
    }

    internal static StringComparer GetNameComparer(string directory)
    {
        if (!OperatingSystem.IsWindows()) return StringComparer.Ordinal;
        for (var current = directory; current is not null; current = Path.GetDirectoryName(current))
        {
            if (!Directory.Exists(current)) continue;
            using var handle = OpenAttributes(current, isDirectory: true, share: FileShare.ReadWrite | FileShare.Delete);
            if (GetFileCaseInfo(handle, FileCaseSensitiveInfo, out uint flags, sizeof(uint)) && (flags & 1) != 0)
                return StringComparer.Ordinal;
            break;
        }
        return StringComparer.OrdinalIgnoreCase;
    }

    internal static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static FileStream OpenRead(string path, bool allowDeleteByHandle = false, bool shareDelete = false)
    {
        CheckRegular(path);
        FileStream file;
        if (OperatingSystem.IsWindows())
        {
            var share = shareDelete ? FileShare.Read | FileShare.Delete : FileShare.Read;
            var handle = OpenAttributes(path, false, share, GenericRead | (allowDeleteByHandle ? DeleteAccess : 0), Overlapped);
            try { file = new FileStream(handle, FileAccess.Read, 128 * 1024, isAsync: true); }
            catch { handle.Dispose(); throw; }
        }
        else
        {
            if (allowDeleteByHandle) throw new IOException("Verified file disposition requires Windows.");
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        try { _ = ReadStamp(file, path); }
        catch { file.Dispose(); throw; }
        return file;
    }

    internal static void CheckRegular(string path)
    {
        var attributes = Attributes(path) ?? throw new FileNotFoundException("The file does not exist.", path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new IOException("The path is not a regular file.");
    }

    internal static FileSnapshot ReadStamp(FileStream file, string path)
    {
        var handle = file.SafeFileHandle;
        if (OperatingSystem.IsWindows())
        {
            var basic = ReadBasic(handle);
            if ((basic.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new IOException("The path is not a regular file.");
            return new FileSnapshot(file.Length, Times(basic), ReadIdentity(handle), basic.Change, null);
        }
        var info = new FileInfo(path);
        return new FileSnapshot(file.Length, new FileTimes(info.CreationTimeUtc, info.LastWriteTimeUtc, info.LastAccessTimeUtc), null, null, null);
    }

    internal static DirectorySnapshot ReadDirectory(string path, string relative, bool isRoot)
    {
        if (OperatingSystem.IsWindows())
        {
            using var handle = OpenAttributes(path, isDirectory: true, share: FileShare.ReadWrite | FileShare.Delete);
            return new DirectorySnapshot(path, relative, Times(ReadBasic(handle)), ReadIdentity(handle), isRoot);
        }
        var info = new DirectoryInfo(path);
        return new DirectorySnapshot(path, relative, new FileTimes(info.CreationTimeUtc, info.LastWriteTimeUtc, info.LastAccessTimeUtc), null, isRoot);
    }

    internal static IDisposable GuardParent(string path) => GuardDirectory(Path.GetDirectoryName(path) ?? throw new IOException("Missing parent folder."));

    internal static IDisposable GuardDirectory(string path, bool create = false)
    {
        var pending = new Stack<string>();
        for (var current = path; current is not null; current = Path.GetDirectoryName(current)) pending.Push(current);
        var locks = new DirectoryLocks();
        try
        {
            foreach (var component in pending)
            {
                var attributes = Attributes(component);
                if (attributes is null && create)
                {
                    Directory.CreateDirectory(component);
                    attributes = Attributes(component);
                }
                if (attributes is null || !attributes.Value.HasFlag(FileAttributes.Directory) || attributes.Value.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"Folder is missing or is a reparse point: {component}");
                if (OperatingSystem.IsWindows()) locks.Add(OpenAttributes(component, isDirectory: true, share: FileShare.ReadWrite));
            }
            return locks;
        }
        catch { locks.Dispose(); throw; }
    }

    internal static void DeleteHandle(SafeFileHandle handle)
    {
        const int Delete = 0x1, IgnoreReadOnly = 0x10;
        var disposition = Delete | IgnoreReadOnly;
        if (SetFileInformationByHandle(handle, FileDispositionInfoEx, ref disposition, sizeof(int))) return;
        var marker = 1;
        if (!SetFileInformationByHandle(handle, FileDispositionInfo, ref marker, sizeof(int)))
            throw new IOException("Windows could not remove the verified file.", new Win32Exception());
    }

    internal static bool TryRemoveScannedEmptyDirectory(string path, FileIdentity approved)
    {
        using var handle = OpenAttributes(path, isDirectory: true, share: FileShare.ReadWrite, extraAccess: DeleteAccess);
        if (ReadIdentity(handle) != approved || Directory.EnumerateFileSystemEntries(path).Any()) return false;
        DeleteHandle(handle);
        return true;
    }

    internal static void CopyRecoveryFile(string source, string destination, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Copy(source, destination, overwrite: false);
            return;
        }
        // CopyFileEx preserves Windows streams and removes its incomplete file when the callback cancels.
        CopyProgress progress = (_, _, _, _, _, _, _, _, _) => ct.IsCancellationRequested ? 1u : 0u;
        var cancel = 0;
        if (CopyFileExW(Extended(source), Extended(destination), progress, IntPtr.Zero, ref cancel, 1)) return;
        ct.ThrowIfCancellationRequested();
        throw new IOException("Windows could not make the recovery copy.", new Win32Exception());
    }

    internal static async Task<NamedDataStream[]> CaptureNamedStreamsAsync(FileStream file, string path, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return [];
        var streams = new List<NamedDataStream>();
        foreach (var (name, bytes) in ReadStreamDirectory(file.SafeFileHandle))
        {
            ct.ThrowIfCancellationRequested();
            await using var stream = OpenNamedStream(path, name, writing: false);
            if (stream.Length != bytes) throw new IOException("A named data stream changed during verification.");
            var digest = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
            streams.Add(new NamedDataStream(name, bytes, Convert.ToHexString(digest)));
        }
        return streams.OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
    }

    internal static async Task CopyNamedStreamsAsync(string input, string output, NamedDataStream[] streams, CancellationToken ct)
    {
        foreach (var expected in streams)
        {
            ct.ThrowIfCancellationRequested();
            await using var source = OpenNamedStream(input, expected.Name, writing: false);
            await using var destination = OpenNamedStream(output, expected.Name, writing: true);
            await source.CopyToAsync(destination, ct).ConfigureAwait(false);
            await destination.FlushAsync(ct).ConfigureAwait(false);
            destination.Flush(flushToDisk: true);
        }
    }

    private static FileStream OpenNamedStream(string path, string name, bool writing)
    {
        var handle = CreateFileW(Extended(path) + name, writing ? GenericWrite : GenericRead,
            writing ? FileShare.None : FileShare.Read | FileShare.Delete, IntPtr.Zero,
            writing ? CreateNew : OpenExisting, OpenReparsePoint | Overlapped, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = new Win32Exception();
            handle.Dispose();
            throw new IOException("Could not open a named data stream for verified transfer.", error);
        }
        try { return new FileStream(handle, writing ? FileAccess.Write : FileAccess.Read, 128 * 1024, isAsync: true); }
        catch { handle.Dispose(); throw; }
    }

    private static List<(string Name, long Bytes)> ReadStreamDirectory(SafeFileHandle file)
    {
        const int fileStreamInfo = 7, endOfFile = 38, insufficientBuffer = 122, moreData = 234, header = 24;
        const uint namedStreams = 0x00040000;
        var list = new List<(string Name, long Bytes)>();
        for (var size = 4096; size <= 1024 * 1024; size *= 2)
        {
            var data = new byte[size];
            if (!GetFileStreamInfo(file, fileStreamInfo, data, data.Length))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == endOfFile) return list;
                if (error is insufficientBuffer or moreData) continue;
                if (GetVolumeInformationByHandleW(file, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out var flags, IntPtr.Zero, 0) &&
                    (flags & namedStreams) == 0) return list;
                throw new IOException("Could not enumerate named data streams.", new Win32Exception(error));
            }
            for (var offset = 0; ; )
            {
                if (data.Length - offset < header) throw new IOException("Invalid Windows data stream listing.");
                var next = BitConverter.ToInt32(data, offset);
                var length = BitConverter.ToInt32(data, offset + 4);
                var bytes = BitConverter.ToInt64(data, offset + 8);
                if (length < 0 || length > data.Length - offset - header || length % 2 != 0 || bytes < 0)
                    throw new IOException("Invalid Windows data stream listing.");
                var name = new string(MemoryMarshal.Cast<byte, char>(data.AsSpan(offset + header, length)));
                if (name.Length > 0 && name != "::$DATA")
                {
                    if (name.Length < 8 || name[0] != ':' || !name.EndsWith(":$DATA", StringComparison.Ordinal)
                        || name[1..^6].IndexOfAny([':', '\\', '/', '\0']) >= 0)
                        throw new IOException("An unsupported named data stream prevents verified transfer.");
                    list.Add((name, bytes));
                }
                if (next == 0) return list;
                if (next < header + length || next > data.Length - offset)
                    throw new IOException("Invalid Windows data stream offset.");
                offset += next;
            }
        }
        throw new IOException("The named data stream listing exceeds the verification limit.");
    }

    internal static bool TryLinkRecoveryFile(string original, string recovery)
    {
        if (!OperatingSystem.IsWindows() || original.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(original)!);
            return drive.DriveType == DriveType.Fixed && drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase)
                && CreateHardLinkW(Extended(recovery), Extended(original), IntPtr.Zero);
        }
        catch (Exception ex) when (Recoverable(ex)) { return false; }
    }

    internal static void SetVerifiedFileTimes(string path, FileSnapshot approved, FileTimes times, Action<string> report)
    {
        if (!OperatingSystem.IsWindows() || approved.Identity is null)
        {
            SetTimes(path, times, directory: false, report);
            return;
        }
        try
        {
            using var handle = OpenAttributes(path, isDirectory: false, share: FileShare.Read, extraAccess: WriteAttributes);
            var basic = ReadBasic(handle);
            if (ReadIdentity(handle) != approved.Identity || basic.Write != approved.Times.ModifiedUtc.ToFileTimeUtc())
            {
                report("The published path changed before its timestamps could be restored.");
                return;
            }
            var creation = times.CreationUtc.ToFileTimeUtc();
            var modified = times.ModifiedUtc.ToFileTimeUtc();
            var access = times.AccessUtc.ToFileTimeUtc();
            if (!SetFileTime(handle, ref creation, ref access, ref modified)) report("Could not restore file timestamps: " + new Win32Exception().Message);
        }
        catch (Exception ex) when (Recoverable(ex)) { report("Could not restore file timestamps: " + ex.Message); }
    }

    internal static void RenameHandle(SafeFileHandle handle, string destination)
    {
        var name = System.Text.Encoding.Unicode.GetBytes(Extended(destination));
        var rootOffset = IntPtr.Size == 8 ? 8 : 4;
        var nameLengthOffset = rootOffset + IntPtr.Size;
        var nameOffset = nameLengthOffset + sizeof(int);
        var data = new byte[nameOffset + name.Length];
        BitConverter.TryWriteBytes(data.AsSpan(nameLengthOffset, sizeof(int)), name.Length);
        name.CopyTo(data, nameOffset);
        // ReplaceIfExists and RootDirectory are zero. The handle selects the verified source file.
        if (!SetFileRenameInfo(handle, FileRenameInfo, data, data.Length))
            throw new IOException("Windows could not publish without overwriting an existing path.", new Win32Exception());
    }

    internal static bool Recoverable(Exception exception) => exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    internal static bool SetTimes(string path, FileTimes times, bool directory, Action<string> report)
    {
        var good = true;
        void Set(Action setter, string name, bool optional = false)
        {
            try { setter(); }
            catch (Exception ex) when (Recoverable(ex)) { if (!optional) good = false; report($"Could not restore {name}: {ex.Message}"); }
        }
        Set(() => { if (directory) Directory.SetCreationTimeUtc(path, times.CreationUtc); else File.SetCreationTimeUtc(path, times.CreationUtc); }, "creation time");
        Set(() => { if (directory) Directory.SetLastWriteTimeUtc(path, times.ModifiedUtc); else File.SetLastWriteTimeUtc(path, times.ModifiedUtc); }, "last-modified time");
        Set(() => { if (directory) Directory.SetLastAccessTimeUtc(path, times.AccessUtc); else File.SetLastAccessTimeUtc(path, times.AccessUtc); }, "last-access time", optional: true);
        return good;
    }

    private static bool IsDosDevice(string component)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var stem = component.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(stem[3]));
    }

    private static string Extended(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    private static SafeFileHandle OpenAttributes(string path, bool isDirectory, FileShare share, uint extraAccess = 0, uint extraFlags = 0)
    {
        var handle = CreateFileW(Extended(path), ReadAttributes | extraAccess, share, IntPtr.Zero, OpenExisting,
            OpenReparsePoint | (isDirectory ? BackupSemantics : 0) | extraFlags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = new Win32Exception();
            handle.Dispose();
            throw new IOException($"Could not pin the filesystem path: {path}", error);
        }
        try
        {
            var attributes = ReadBasic(handle).Attributes;
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != isDirectory)
                throw new IOException($"The filesystem path changed type: {path}");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static FileIdentity? ReadIdentity(SafeFileHandle handle)
    {
        if (GetFileIdInfo(handle, FileIdInfo, out var identity, Marshal.SizeOf<NativeIdentity>()))
            return new FileIdentity(identity.Volume, identity.High, identity.Low);
        return null;
    }

    private static NativeBasic ReadBasic(SafeFileHandle handle) => GetFileBasicInfo(handle, FileBasicInfo, out var info, Marshal.SizeOf<NativeBasic>())
        ? info : throw new IOException("Could not read native file timestamps.", new Win32Exception());

    private static FileTimes Times(NativeBasic info) => new(DateTime.FromFileTimeUtc(info.Creation), DateTime.FromFileTimeUtc(info.Write), DateTime.FromFileTimeUtc(info.Access));

    private sealed class DirectoryLocks : List<SafeFileHandle>, IDisposable
    {
        public void Dispose()
        {
            for (var i = Count - 1; i >= 0; i--) this[i].Dispose();
            Clear();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeIdentity { public ulong Volume, Low, High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBasic { public long Creation, Access, Write, Change; public FileAttributes Attributes; }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool GetFileBasicInfo(SafeFileHandle file, int informationClass, out NativeBasic info, int size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool GetFileIdInfo(SafeFileHandle file, int informationClass, out NativeIdentity info, int size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool GetFileCaseInfo(SafeFileHandle file, int informationClass, out uint info, int size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool GetFileStreamInfo(SafeFileHandle file, int informationClass, [Out] byte[] info, int size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, IntPtr volumeName, uint volumeNameSize,
        IntPtr serialNumber, IntPtr maximumComponentLength, out uint flags, IntPtr fileSystemName, uint fileSystemNameSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref int info, int size);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    private static extern bool SetFileRenameInfo(SafeFileHandle file, int informationClass, byte[] info, int size);

    private delegate uint CopyProgress(long fileBytes, long copiedBytes, long streamBytes, long streamCopied,
        uint streamNumber, uint callbackReason, IntPtr source, IntPtr destination, IntPtr data);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CopyFileExW(string source, string destination, CopyProgress progress, IntPtr data, ref int cancel, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr security);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileTime(SafeFileHandle file, ref long creation, ref long access, ref long modified);
}
