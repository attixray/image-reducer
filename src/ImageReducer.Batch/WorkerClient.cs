using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ImageReducer.Batch;

internal sealed class WorkerFailedException(string message) : IOException(message);
internal sealed record SavingsEstimateContext(bool OriginalAvailable, bool ProtectMetadata);

internal sealed class WorkerClient(bool background, IEnumerable<string>? previousRetries = null,
    WorkerCpuLimit? cpuLimit = null) : IAsyncDisposable
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private Process? _process;
    private Task? _stderr;
    private readonly Queue<string> _diagnostics = new();
    private readonly HashSet<string> _retried = new(previousRetries ?? [], StringComparer.Ordinal);
    internal string[] RetriedSources => _retried.ToArray();
    internal bool Retried(string source) => _retried.Contains(source);
    internal void RememberRetries(IEnumerable<string> sources) => _retried.UnionWith(sources);
    private int _startupFailures;

    private static string Executable()
    {
        var file = OperatingSystem.IsWindows() ? "ImageReducer.Worker.exe" : "ImageReducer.Worker";
        var configured = Environment.GetEnvironmentVariable("IMAGEREDUCER_WORKER");
        var path = string.IsNullOrEmpty(configured) ? Path.Combine(AppContext.BaseDirectory, file) : Path.GetFullPath(configured);
        if (!File.Exists(path)) throw new FileNotFoundException("The matching Image Reducer worker is missing.", path);
        return path;
    }

    internal async Task<T> RequestAsync<T>(string op, string source, ProcessingProfile profile,
        TemporaryDirectory? directory, bool preview, Func<JsonElement, string?, T> read, CancellationToken token, int codecThreads = 1,
        Action<string, string?>? reportPhase = null, CodecTempFiles? codecFiles = null,
        SavingsEstimateContext? savingsEstimateContext = null)
    {
        // The worker receives the active thresholds while profiles retain the entered percentages.
        var workerProfile = profile with { OriginalSavings = profile.EffectiveOriginalSavings, FullSavings = profile.EffectiveFullSavings };
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (_process is null) await StartAsync(token).ConfigureAwait(false);
            string id = Guid.NewGuid().ToString("N");
            string? stage = codecFiles?.Parent ?? directory?.NewAttempt();
            var stageFiles = codecFiles?.Reserve();
            var request = new { v = 1, id, op = codecFiles is null ? op : "processToFiles", source, stage, stageFiles,
                profile = workerProfile, renderPreview = preview, codecThreads, reportProgress = reportPhase is not null, savingsEstimateContext };
            try
            {
                var result = await ExchangeAsync(id, request, token, reportPhase is null ? null : (phase, file) =>
                    reportPhase(phase, file is not null && stage is not null ? TemporaryDirectory.ResolveFile(stage, file) : null)).ConfigureAwait(false);
                codecFiles?.ReleasePins();
                return read(result, stage);
            }
            catch (OperationCanceledException)
            {
                await CancelAndStopAsync(id).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (ex is WorkerFailedException or EndOfStreamException or JsonException || ex is IOException && ex is not InvalidDataException)
            {
                await StopAsync().ConfigureAwait(false);
                codecFiles?.DiscardExcept();
                token.ThrowIfCancellationRequested();
                if (!_retried.Add(source)) throw new WorkerFailedException($"Worker failed after an isolated retry: {ex.Message}");
            }
            finally { codecFiles?.ReleasePins(); }
        }
    }

    private async Task StartAsync(CancellationToken token)
    {
        if (_startupFailures >= 2) throw new InvalidOperationException("Worker startup repeatedly failed. Verify the installed worker and its libraries.");
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Executable()) {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false, CreateNoWindow = true
        };
        start.Environment.Remove("IMAGEREDUCER_GITHUB_TOKEN");
        try
        {
            _process = Process.Start(start) ?? throw new IOException("The image worker could not be started.");
            _stderr = DrainAsync(_process.StandardError);
            // The worker waits for input. Enforce the limit before sending its first request, including on retries.
            cpuLimit?.Attach(_process);
            if (background)
                try { _process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or PlatformNotSupportedException) { }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            string id = Guid.NewGuid().ToString("N");
            var hello = await ExchangeAsync(id, new { v = 1, id, op = "hello" }, timeout.Token).ConfigureAwait(false);
            if (!hello.TryGetProperty("codecs", out var codecs) || codecs.ValueKind != JsonValueKind.Array ||
                !new[] { "jpeg", "jxl", "webp" }.All(codec => codecs.EnumerateArray().Any(x => x.GetString() == codec))
                || !hello.TryGetProperty("build", out var build) || build.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("The worker does not advertise the required codecs and build identifier.");
            _startupFailures = 0;
        }
        catch (WorkerCpuLimitException)
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception e)
        {
            _startupFailures++;
            await StopAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"Worker handshake failed: {e.Message}", e);
        }
    }

    private async Task<JsonElement> ExchangeAsync(string id, object request, CancellationToken token, Action<string, string?>? reportPhase = null)
    {
        var process = _process ?? throw new InvalidOperationException("Missing worker.");
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, Json).AsMemory(), token).ConfigureAwait(false);
        await process.StandardInput.FlushAsync(token).ConfigureAwait(false);
        while (true)
        {
            string? line = await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false);
            if (line == null)
            {
                string detail;
                lock (_diagnostics) detail = string.Join(" ", _diagnostics);
                throw new WorkerFailedException($"Image worker exited unexpectedly. {detail}");
            }
            using var message = JsonDocument.Parse(line);
            var root = message.RootElement;
            if (!root.TryGetProperty("v", out var v) || v.GetInt32() != 1 ||
                !root.TryGetProperty("id", out var messageId) || messageId.GetString() != id)
                throw new WorkerFailedException("Received a mismatched worker reply.");
            if (!root.TryGetProperty("ok", out var ok) && root.TryGetProperty("progress", out var phase))
            {
                if (phase.ValueKind == JsonValueKind.String)
                {
                    var code = phase.GetString()!;
                    var file = code == "sourcePreviewReady" && root.TryGetProperty("sourcePreview", out var preview) &&
                        preview.ValueKind == JsonValueKind.String ? preview.GetString() : null;
                    reportPhase?.Invoke(code, file);
                }
                continue;
            }
            if (ok.ValueKind != JsonValueKind.True)
                throw new InvalidDataException(root.TryGetProperty("error", out var error) ? error.ToString() : "Worker rejected the source.");
            return root.Clone();
        }
    }

    private async Task DrainAsync(StreamReader reader)
    {
        lock (_diagnostics) _diagnostics.Clear();
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            lock (_diagnostics)
            {
                if (_diagnostics.Count == 8) _diagnostics.Dequeue();
                _diagnostics.Enqueue(line.Length > 500 ? line[..500] : line);
            }
        }
    }

    private async Task CancelAndStopAsync(string id)
    {
        if (_process is { HasExited: false } process)
        {
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { v = 1, id, op = "cancel" }).AsMemory(), grace.Token).ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException) { }
        }
        await StopAsync().ConfigureAwait(false);
    }

    private async Task StopAsync()
    {
        if (_process is not { } process) return;
        _process = null;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (_stderr != null) await _stderr.ConfigureAwait(false);
        _stderr = null;
        process.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
