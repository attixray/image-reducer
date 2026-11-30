using System.Runtime.InteropServices;

namespace ImageReducer.Batch;

internal sealed class SleepRequest : IDisposable
{
    private readonly ManualResetEventSlim? _stop;
    private readonly Thread? _thread;

    public SleepRequest(bool enabled)
    {
        if (!enabled || !OperatingSystem.IsWindows()) return;
        _stop = new();
        _thread = new Thread(() =>
        {
            SetThreadExecutionState(0x80000001);
            try { _stop.Wait(); }
            finally { SetThreadExecutionState(0x80000000); }
        }) { IsBackground = true, Name = "Image Reducer processing power request" };
        _thread.Start();
    }

    public void Dispose()
    {
        _stop?.Set();
        _thread?.Join();
        _stop?.Dispose();
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
