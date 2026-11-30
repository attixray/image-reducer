using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ImageReducer.Batch;

internal sealed class WorkerCpuLimitException(string message, Exception? inner = null) : Exception(message, inner);

internal sealed class WorkerCpuLimit(SafeFileHandle job, ushort group, nuint mask) : IDisposable
{
    private const int JobObjectGroupInformationEx = 14;

    internal int CpuCount => BitOperations.PopCount((ulong)mask);

    internal static int AvailableCpuCores
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return 0;
            try { return BitOperations.PopCount((ulong)AllowedProcessors().Mask); }
            catch (WorkerCpuLimitException) { return 0; }
        }
    }

    internal static WorkerCpuLimit? Create(int? maxCpuCores)
    {
        if (maxCpuCores is not int count) return null;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count, nameof(maxCpuCores));
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The worker CPU limit requires Windows.");

        var allowed = AllowedProcessors();
        var affinity = new GroupAffinity { Group = allowed.Group, Mask = (nuint)SelectProcessors((ulong)allowed.Mask, count) };
        var job = CreateJobObjectW(0, 0);
        try
        {
            if (job.IsInvalid || !SetInformationJobObject(job, JobObjectGroupInformationEx, in affinity, Marshal.SizeOf<GroupAffinity>()))
                throw WindowsError("configure the worker job");
            return new(job, affinity.Group, affinity.Mask);
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    internal void Attach(Process process)
    {
        var handle = process.SafeHandle;
        if (!AssignProcessToJobObject(job, handle))
            throw WindowsError("attach the worker to the CPU-limited job");

        ushort groupCount = 1;
        if (!GetProcessGroupAffinity(handle, ref groupCount, out ushort workerGroup) ||
            !GetProcessAffinityMask(handle, out nuint workerMask, out _))
            throw WindowsError("verify the worker affinity");
        if (groupCount != 1 || workerGroup != group || workerMask == 0 || (workerMask & ~mask) != 0)
            throw new WorkerCpuLimitException("Windows reported a worker affinity outside the requested CPU limit.");
    }

    internal static ulong SelectProcessors(ulong allowed, int count)
    {
        ulong selected = 0;
        while (allowed != 0 && count > 0)
        {
            ulong remaining = allowed & (allowed - 1);
            selected |= allowed ^ remaining;
            allowed = remaining;
            count--;
        }
        return selected;
    }

    private static GroupAffinity AllowedProcessors()
    {
        // Stay in the calling thread's processor group. Windows reports the process and system masks for this group.
        // A single group and one shared job prevent workers from using separate sets of processors.
        if (!GetThreadGroupAffinity(GetCurrentThread(), out var affinity) ||
            !GetProcessAffinityMask(GetCurrentProcess(), out nuint processMask, out nuint systemMask))
            throw WindowsError("read the allowed processor affinity");
        // Windows can return two zero masks for a process with explicit affinities in multiple groups.
        // The successfully queried thread affinity still supplies the allowed processors in this group.
        if (processMask != 0 || systemMask != 0) affinity.Mask &= processMask & systemMask;
        if (affinity.Mask == 0)
            throw new WorkerCpuLimitException("Windows reported no allowed logical processors for the worker CPU limit.");
        return affinity;
    }

    private static WorkerCpuLimitException WindowsError(string action)
    {
        var error = new Win32Exception();
        return new($"Could not {action}. {error.Message}", error);
    }

    public void Dispose() => job.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct GroupAffinity
    {
        internal nuint Mask;
        internal ushort Group;
        private ushort Reserved1, Reserved2, Reserved3;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadGroupAffinity(nint thread, out GroupAffinity affinity);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(nint process, out nuint processMask, out nuint systemMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(SafeProcessHandle process, out nuint processMask, out nuint systemMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessGroupAffinity(SafeProcessHandle process, ref ushort groupCount, out ushort group);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, in GroupAffinity affinity, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
