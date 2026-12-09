using System.Threading.Channels;

namespace ImageReducer.Batch;

public sealed class BatchReview
{
    internal const int InspectionBatchSize = 64;
    private readonly Channel<BatchPlan?> _ready = Channel.CreateUnbounded<BatchPlan?>(new() { SingleWriter = true, SingleReader = true });
    private readonly Channel<bool> _inspectNext = Channel.CreateBounded<bool>(1);
    private readonly object _lifetime = new();
    private CancellationTokenSource? _inspection;
    private int _remaining;

    internal BatchReview(BatchSettings settings, ProcessingProfile profile,
        Func<BatchReview, CancellationToken, Task<BatchPlan>> inspect, CancellationToken ct)
    {
        Settings = settings;
        Profile = profile;
        var inspection = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _inspection = inspection;
        Plan = Task.Run(async () =>
        {
            try { return await inspect(this, inspection.Token); }
            finally
            {
                _ready.Writer.TryComplete();
                lock (_lifetime)
                {
                    _inspection = null;
                    inspection.Dispose();
                }
            }
        });
    }

    public Task<BatchPlan> Plan { get; }
    public int SelectedFileCount => Settings.IncludedPaths!.Count;
    internal ChannelReader<BatchPlan?> Ready => _ready.Reader;
    internal BatchSettings Settings { get; }
    internal ProcessingProfile Profile { get; }
    internal int Consumed;

    internal async Task BeforeInspectionAsync(int files, CancellationToken ct)
    {
        if (Volatile.Read(ref Consumed) == 0) return;
        if (files > _remaining)
        {
            // End this inspection phase. Only the conversion scheduler can request another one.
            _ready.Writer.TryWrite(null);
            await _inspectNext.Reader.ReadAsync(ct);
            _remaining = InspectionBatchSize;
        }
        // A related name or companion group stays together even if it exceeds the budget.
        _remaining = Math.Max(0, _remaining - files);
    }

    internal void Deliver(BatchPlan plan) => _ready.Writer.TryWrite(plan);

    internal void InspectNextBatch() => _inspectNext.Writer.TryWrite(true);

    internal void CancelInspection()
    {
        lock (_lifetime) _inspection?.Cancel();
    }
}
