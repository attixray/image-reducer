using System.Runtime.InteropServices;

namespace ImageReducer.Batch;

internal static class WorkerMemoryBudget
{
    private const long Minimum = 192L << 20;
    private const long ConservativeCeiling = 4L << 30;
    private const long ForegroundCeiling = 8L << 30;
    private const long SystemReserve = 1L << 30;

    internal static long Get(bool background)
    {
        ulong? available = null;
        if (!background && OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Size = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (GlobalMemoryStatusEx(ref status))
                available = Math.Min(status.AvailablePhysical, status.AvailableCommit);
        }
        return Calculate(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, available);
    }

    internal static long Calculate(long totalMemory, ulong? available)
    {
        long share = totalMemory / 3;
        if (available is not ulong availableBytes) return Math.Clamp(share, Minimum, ConservativeCeiling);

        // Leave space for other processes and the file coordinator outside the codec estimate.
        long headroom = (long)Math.Min(availableBytes, (ulong)(ForegroundCeiling + SystemReserve)) - SystemReserve;
        return Math.Clamp(Math.Min(share, headroom), Minimum, ForegroundCeiling);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Size;
        private uint Load;
        private ulong TotalPhysical;
        internal ulong AvailablePhysical;
        private ulong CommitLimit;
        internal ulong AvailableCommit;
        private ulong AddressSpace, AvailableAddressSpace, Reserved;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
