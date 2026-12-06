using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace ImageReducer.Batch.Files;

internal sealed record RecycleResult(bool Confirmed, string? Reason = null, bool Recycled = false);
internal enum RecycleAvailability { Available, Disabled, Unsupported }

internal sealed record DestinationRecycler(Func<string, RecycleAvailability> Availability, Func<string, FileSnapshot, Task<RecycleResult>> SendAsync)
{
    internal static readonly DestinationRecycler WindowsShell = new(WindowsRecycle.Availability, WindowsRecycle.SendAsync);
}

internal static class WindowsRecycle
{
    internal static RecycleAvailability Availability(string path)
    {
        if (!OperatingSystem.IsWindows() || path.StartsWith(@"\\", StringComparison.Ordinal))
            return RecycleAvailability.Unsupported;
        var volume = new StringBuilder(Math.Max(260, path.Length + 2));
        if (!GetVolumePathNameW(path, volume, (uint)volume.Capacity)) return RecycleAvailability.Unsupported;
        var root = volume.ToString();
        if (GetDriveTypeW(root) != 3) return RecycleAvailability.Unsupported; // DRIVE_FIXED
        return RecyclingDisabled(root) ? RecycleAvailability.Disabled : RecycleAvailability.Available;
    }

    internal static string? UnavailableReason(string path) => UnavailableReason(Availability(path));

    internal static string? UnavailableReason(RecycleAvailability availability) => availability switch
    {
        RecycleAvailability.Disabled => "The Recycle Bin is disabled for this drive in Windows.",
        RecycleAvailability.Unsupported => "Recycling requires a supported local Windows volume.",
        _ => null
    };

    [SupportedOSPlatform("windows")]
    private static bool RecyclingDisabled(string root)
    {
        // The Shell still has the final say. Use the user's drive preference to explain disabled choices up front.
        const string bitBucket = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket";
        const string volumePrefix = @"\\?\Volume";
        try
        {
            using var policy = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer");
            if (policy?.GetValue("NoRecycleFiles") is int policyValue && policyValue != 0) return true;
            using var preferences = Registry.CurrentUser.OpenSubKey(bitBucket);
            var volumeName = new StringBuilder(64);
            if (GetVolumeNameForVolumeMountPointW(root, volumeName, (uint)volumeName.Capacity))
            {
                var name = volumeName.ToString();
                if (name.StartsWith(volumePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    using var drive = preferences?.OpenSubKey(@"Volume\" + name[volumePrefix.Length..].TrimEnd('\\'));
                    if (drive?.GetValue("NukeOnDelete") is int disabled) return disabled != 0;
                }
            }
            return preferences?.GetValue("NukeOnDelete") is int allDisabled && allDisabled != 0;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }

    internal static Task<RecycleResult> SendAsync(string path, FileSnapshot approved) =>
        DeleteAsync(path, approved, recycleOnly: true);

    internal static Task<RecycleResult> DeleteAsync(string path, FileSnapshot approved) =>
        DeleteAsync(path, approved, recycleOnly: false);

    private static Task<RecycleResult> DeleteAsync(string path, FileSnapshot approved, bool recycleOnly)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(new RecycleResult(false, "Windows Shell deletion is unavailable."));
        var result = new TaskCompletionSource<RecycleResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { result.TrySetResult(OperatingSystem.IsWindows() ? Delete(path, approved, recycleOnly) : new RecycleResult(false, "Windows Shell deletion is unavailable.")); }
            catch (Exception ex) when (FilePaths.Recoverable(ex) || ex is COMException) { result.TrySetResult(new RecycleResult(false, ex.Message)); }
            catch (Exception ex) { result.TrySetException(ex); }
        }) { IsBackground = true, Name = "Image Reducer Shell deletion" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    [SupportedOSPlatform("windows")]
    private static RecycleResult Delete(string path, FileSnapshot approved, bool recycleOnly)
    {
        if (recycleOnly)
        {
            if (UnavailableReason(path) is { } reason) return new RecycleResult(false, reason);
            var info = new RecycleBinInfo { Size = Marshal.SizeOf<RecycleBinInfo>() };
            var query = SHQueryRecycleBinW(Path.GetPathRoot(path)!, ref info);
            if (query != 0) return ShellFailure("Querying the Recycle Bin", query);
        }
        var iid = typeof(IShellItem).GUID;
        var parsed = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var item);
        if (parsed != 0 || item is null) return ShellFailure("Resolving the file in the Windows Shell", parsed);
        IFileOperation? operation = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), throwOnError: true)!;
            operation = (IFileOperation)Activator.CreateInstance(type)!;
            const uint quiet = 0x0004, noErrorUi = 0x0400, earlyFailure = 0x00100000, recycle = 0x00080000, noConfirmation = 0x0010, allowUndo = 0x0040;
            // Allow undo when Windows supports it. Only explicit recycle-only requests force recycling.
            var flags = operation.SetOperationFlags(quiet | noErrorUi | earlyFailure | noConfirmation | allowUndo |
                (recycleOnly ? recycle : 0));
            if (flags != 0) return ShellFailure("Configuring the Windows Shell delete operation", flags);
            var sink = new DeleteSink(path, approved, recycleOnly);
            var queued = operation.DeleteItem(item, sink);
            if (queued != 0) return ShellFailure("Queueing the Windows Shell delete operation", queued);
            var performed = operation.PerformOperations();
            if (sink.Failure is not null) return new RecycleResult(false, sink.Failure);
            if (performed != 0) return ShellFailure("Performing the Windows Shell delete operation", performed);
            var abortCheck = operation.GetAnyOperationsAborted(out var aborted);
            if (abortCheck != 0) return ShellFailure("Checking Windows Shell delete completion", abortCheck);
            if (aborted || !sink.Confirmed) return new RecycleResult(false, "Windows did not confirm the source deletion.");
            return new RecycleResult(true, Recycled: sink.Recycled);
        }
        finally
        {
            if (operation is not null) Marshal.ReleaseComObject(operation);
            Marshal.ReleaseComObject(item);
        }
    }

    private static RecycleResult ShellFailure(string operation, int status) => new(false, $"{operation} returned 0x{status:X8}.");

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class DeleteSink(string path, FileSnapshot approved, bool recycleOnly) : IProgressSink
    {
        private const int Abort = unchecked((int)0x80004004);
        private bool validated;
        internal bool Confirmed { get; private set; }
        internal bool Recycled { get; private set; }
        internal string? Failure { get; private set; }

        public int PreDeleteItem(uint flags, IntPtr item)
        {
            const uint recycleIfPossible = 0x80;
            if (item == IntPtr.Zero || validated || (recycleOnly && (flags & recycleIfPossible) == 0))
            {
                Failure = $"The Windows Shell requested an unexpected deletion (0x{flags:X8}).";
                return Abort;
            }
            try
            {
                using var file = FilePaths.OpenRead(path, shareDelete: true);
                var actual = approved.ReadComparableAsync(file, path)
                    .GetAwaiter().GetResult();
                validated = approved.Matches(actual);
                if (!validated) Failure = "The file changed before the Windows Shell could delete it.";
                return validated ? 0 : Abort;
            }
            catch (Exception ex) when (FilePaths.Recoverable(ex)) { Failure = ex.Message; return Abort; }
        }

        public int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr newItem)
        {
            Recycled = newItem != IntPtr.Zero;
            Confirmed = validated && result >= 0 && item != IntPtr.Zero && (!recycleOnly || Recycled);
            if (!Confirmed) Failure ??= $"The Windows Shell returned 0x{result:X8} without confirming the source deletion.";
            return Confirmed ? 0 : Abort;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, IntPtr item, IntPtr name) => Abort;
        public int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr newItem) => Abort;
        public int PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) => Abort;
        public int PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr newItem) => Abort;
        public int PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) => Abort;
        public int PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr newItem) => Abort;
        public int PreNewItem(uint flags, IntPtr folder, IntPtr name) => Abort;
        public int PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr template, uint attributes, int result, IntPtr newItem) => Abort;
        public int UpdateProgress(uint total, uint done) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleBinInfo { internal int Size; internal long Bytes, Items; }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { }

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IntPtr sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOperationFlags(uint flags);
        [PreserveSig] int SetProgressMessage(IntPtr message);
        [PreserveSig] int SetProgressDialog(IntPtr dialog);
        [PreserveSig] int SetProperties(IntPtr properties);
        [PreserveSig] int SetOwnerWindow(IntPtr owner);
        [PreserveSig] int ApplyPropertiesToItem(IntPtr item);
        [PreserveSig] int ApplyPropertiesToItems(IntPtr items);
        [PreserveSig] int RenameItem(IntPtr item, IntPtr name, IntPtr sink);
        [PreserveSig] int RenameItems(IntPtr items, IntPtr name);
        [PreserveSig] int MoveItem(IntPtr item, IntPtr folder, IntPtr name, IntPtr sink);
        [PreserveSig] int MoveItems(IntPtr items, IntPtr folder);
        [PreserveSig] int CopyItem(IntPtr item, IntPtr folder, IntPtr name, IntPtr sink);
        [PreserveSig] int CopyItems(IntPtr items, IntPtr folder);
        [PreserveSig] int DeleteItem(IShellItem item, IProgressSink sink);
        [PreserveSig] int DeleteItems(IntPtr items);
        [PreserveSig] int NewItem(IntPtr folder, uint attributes, IntPtr name, IntPtr template, IntPtr sink);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComImport, Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, IntPtr item, IntPtr name);
        [PreserveSig] int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr newItem);
        [PreserveSig] int PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name);
        [PreserveSig] int PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr newItem);
        [PreserveSig] int PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name);
        [PreserveSig] int PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr newItem);
        [PreserveSig] int PreDeleteItem(uint flags, IntPtr item);
        [PreserveSig] int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr newItem);
        [PreserveSig] int PreNewItem(uint flags, IntPtr folder, IntPtr name);
        [PreserveSig] int PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr template, uint attributes, int result, IntPtr newItem);
        [PreserveSig] int UpdateProgress(uint total, uint done);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string root, ref RecycleBinInfo info);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(string path, StringBuilder volume, uint capacity);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string root);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string path, StringBuilder name, uint capacity);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid id, [MarshalAs(UnmanagedType.Interface)] out IShellItem? item);
}
