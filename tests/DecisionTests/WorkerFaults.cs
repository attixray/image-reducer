using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using ImageReducer.Batch;

internal static class WorkerFaults
{
    private const string Simulation = "IMAGEREDUCER_TEST_CHILD";
    internal static bool IsChild => Environment.GetEnvironmentVariable(Simulation) != null;
    internal static async Task Simulate()
    {
        var temp = Environment.GetEnvironmentVariable(Simulation)!;
        while (await Console.In.ReadLineAsync() is { } line)
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            var id = root.GetProperty("id").GetString();
            var op = root.GetProperty("op").GetString();
            if (op == "hello")
            {
                if (OperatingSystem.IsWindows()) LogWorkerScheduling(temp);
                Console.WriteLine(JsonSerializer.Serialize(new { v = 1, id, ok = true, build = "test", codecs = new[] { "jpeg", "webp", "jxl" } }));
                continue;
            }
            var source = root.GetProperty("source").GetString();
            if (op is ("process" or "processToFiles") && source is not null && File.Exists(source))
            {
                var name = Path.GetFileNameWithoutExtension(source);
                File.WriteAllText(Path.Combine(temp, $"threads-{name}.txt"), root.GetProperty("codecThreads").GetRawText());
                if (name.StartsWith("verify-", StringComparison.Ordinal))
                    File.WriteAllText(Path.Combine(temp, name + ".txt"), root.GetProperty("profile").GetProperty("fullVerification").GetRawText());
                if (op == "processToFiles" && name == "abort-file")
                {
                    var assigned = root.GetProperty("stageFiles")[0].GetString()!;
                    var path = Path.Combine(root.GetProperty("stage").GetString()!, assigned);
                    using var partial = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    partial.WriteByte(0xff);
                    partial.Flush(flushToDisk: true);
                    File.WriteAllText(Path.Combine(temp, "partial-file-written"), path);
                    await Task.Delay(TimeSpan.FromMinutes(2));
                }
                if (name is "photo-1" or "large-photo-1" && File.Exists(Path.Combine(temp, "hold-until-third")))
                    while (!File.Exists(Path.Combine(temp, $"threads-{name[..^1]}3.txt"))) await Task.Delay(20);
            }
            if (source == "stall")
            {
                if (op == "process" && root.GetProperty("reportProgress").GetBoolean())
                    Console.WriteLine(JsonSerializer.Serialize(new { v = 1, id, progress = "readSource" }));
                await Task.Delay(TimeSpan.FromMinutes(2));
            }
            if (source == "always-fails") Environment.Exit(19);
            if (source == "fails-once" && !File.Exists(Path.Combine(temp, "restarted")))
            {
                File.WriteAllText(Path.Combine(temp, "restarted"), "");
                Environment.Exit(17);
            }
            bool large = Path.GetFileName(source)?.StartsWith("large-photo-", StringComparison.Ordinal) == true;
            object response = source is not null && File.Exists(source)
                ? op == "inspect" ? new { v = 1, id, ok = true, format = "jpeg", width = large ? 6240 : 64, height = large ? 4160 : 48,
                        mandatoryResizeOnly = large && root.GetProperty("profile").GetProperty("requireLimits").GetBoolean() }
                    : new { v = 1, id, ok = true, candidates = Array.Empty<object>() }
                : new { v = 1, id, ok = true, value = 42 };
            Console.WriteLine(JsonSerializer.Serialize(response));
        }
    }

    internal static async Task Verify()
    {
        const long gib = 1L << 30;
        if (WorkerMemoryBudget.Calculate(16 * gib, null) != 4 * gib ||
            WorkerMemoryBudget.Calculate(16 * gib, 6UL << 30) != 5 * gib ||
            WorkerMemoryBudget.Calculate(15 * gib, 12UL << 30) != 5 * gib ||
            WorkerMemoryBudget.Calculate(32 * gib, 12UL << 30) != 8 * gib ||
            WorkerMemoryBudget.Calculate(2 * gib, 0) != 192L << 20)
            throw new Exception("Unexpected scheduler memory ceilings or system reserve.");

        var previous = Environment.GetEnvironmentVariable("IMAGEREDUCER_WORKER");
        using var owned = new TemporaryDirectory();
        var exe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "DecisionTests.exe" : "DecisionTests");
        Environment.SetEnvironmentVariable("IMAGEREDUCER_WORKER", exe);
        Environment.SetEnvironmentVariable(Simulation, owned.Path);
        try
        {
            await using var worker = new WorkerClient(false);
            Task<int> Request(string source, CancellationToken ct = default) => worker.RequestAsync("inspect", source, new(), null, false,
                (json, _) => json.GetProperty("value").GetInt32(), ct);
            if (await Request("fails-once") != 42 || worker.RetriedSources.Length != 1) throw new Exception("Isolated retry failed.");
            try { await Request("always-fails"); throw new Exception("Expected bounded worker failure."); }
            catch (WorkerFailedException) { }
            if (await Request("healthy") != 42) throw new Exception("Healthy file did not complete after a crash.");
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var phase = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = worker.RequestAsync("process", "stall", new(), null, true, (json, _) => json.GetProperty("value").GetInt32(),
                cancel.Token, reportPhase: (value, _) => phase.TrySetResult(value));
            if (await phase.Task.WaitAsync(cancel.Token) != "readSource") throw new Exception("Worker phase was not relayed before cancellation.");
            var timer = Stopwatch.StartNew();
            cancel.Cancel();
            try { await pending; throw new Exception("Unresponsive worker was not canceled."); }
            catch (OperationCanceledException) { }
            if (timer.Elapsed > TimeSpan.FromSeconds(5)) throw new Exception("Worker exceeded the cancellation bound.");
            if (await Request("healthy") != 42) throw new Exception("Worker could not restart after cancel.");
            Console.WriteLine($"Worker crash isolation, bounded retries, restart, and cancel passed ({timer.Elapsed.TotalSeconds:F1}s).");
            if (OperatingSystem.IsWindows()) await VerifyAffinity(owned.Path, worker);
            await VerifyTemporaryCleanupOnAbortAsync(owned.Path);
            await VerifyLiveVerificationAsync(owned.Path);
        }
        finally
        {
            Environment.SetEnvironmentVariable("IMAGEREDUCER_WORKER", previous);
            Environment.SetEnvironmentVariable(Simulation, null);
        }
    }

    private static async Task VerifyTemporaryCleanupOnAbortAsync(string root)
    {
        var source = Path.Combine(root, "abort-file.jpg");
        await File.WriteAllBytesAsync(source, [0xff, 0xd8, 0xff, 0xd9]);
        var target = Path.Combine(root, "abort-while-writing");
        var engine = new BatchEngine(Path.Combine(root, "abort-recovery"));
        var settings = new BatchSettings { Sources = [source], OutputFolder = target, Background = true, PreventSleep = false };
        var plan = await engine.ScanAsync(settings, new ProcessingProfile { ForceFormat = true }, null, default);
        using var cancel = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var running = engine.RunAsync(plan, true, null, cancel.Token);
        var written = Path.Combine(root, "partial-file-written");
        try
        {
            while (!File.Exists(written) && !running.IsCompleted) await Task.Delay(20, timeout.Token);
            if (!File.Exists(written) || !Directory.GetFiles(target, ".ImgReduce-*.tmp").Any(path => new FileInfo(path).Length == 1))
                throw new Exception("The test worker did not leave a partial output in the final folder.");
        }
        finally { cancel.Cancel(); }
        var report = await running.WaitAsync(timeout.Token);
        if (!report.Canceled || !File.Exists(source) || Directory.GetFiles(target).Length != 0)
            throw new Exception("Cancellation left a partially written candidate in the final folder.");
        Console.WriteLine("Abort stops the active writer before removing all of its reserved temporary files.");
    }

    private static async Task VerifyLiveVerificationAsync(string root)
    {
        var sources = Enumerable.Range(1, 3).Select(i => Path.Combine(root, $"verify-{i}.jpg")).ToArray();
        foreach (var source in sources) await File.WriteAllBytesAsync(source, [0xff, 0xd8, 0xff, 0xd9]);
        var engine = new BatchEngine(Path.Combine(root, "verify-recovery"));
        var settings = new BatchSettings
        {
            Sources = sources, IncludedPaths = sources, OutputFolder = Path.Combine(root, "verify-output"),
            Background = true, PreventSleep = false
        };
        var profile = new ProcessingProfile { FullVerification = false };
        var control = new BatchRunControl();
        var progress = new ProgressRecorder(update =>
        {
            if (update.FileActivity is not { State: "Processing" } file) return;
            if (file.Plan.Path == sources[0]) control.FullVerificationOverride = true;
            if (file.Plan.Path == sources[1]) control.FullVerificationOverride = false;
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var review = engine.BeginReview(settings, profile, null, timeout.Token);
        var report = await engine.RunAsync(review, true, progress, timeout.Token, control);
        for (int i = 0; i < sources.Length; i++)
        {
            var result = report.Rows.Single(row => row.Path == sources[i]);
            bool expected = i == 1;
            var workerValue = bool.Parse(File.ReadAllText(Path.Combine(root, $"verify-{i + 1}.txt")));
            bool verifiedCopy = result.Reason.Contains("published and verified", StringComparison.Ordinal);
            if (result.Outcome != "Published" || expected != workerValue || verifiedCopy != (expected || !OperatingSystem.IsWindows()))
                throw new Exception($"The actual worker and publisher verification did not match for {sources[i]}: {result.Reason}");
        }
        Console.WriteLine("Live verification changed the worker and publisher settings only for files that had not started.");
    }

    private sealed record Scheduling(ulong Mask, ProcessPriorityClass Priority);

    [SupportedOSPlatform("windows")]
    private static Scheduling CurrentScheduling()
    {
        using var process = Process.GetCurrentProcess();
        return new((ulong)(nuint)process.ProcessorAffinity, process.PriorityClass);
    }

    [SupportedOSPlatform("windows")]
    private static void LogWorkerScheduling(string directory) => File.WriteAllText(
        Path.Combine(directory, $"affinity-{Environment.ProcessId}.json"), JsonSerializer.Serialize(CurrentScheduling()));

    [SupportedOSPlatform("windows")]
    private static async Task VerifyAffinity(string directory, WorkerClient unrestricted)
    {
        const ulong sparse = 0x8000_0000_0000_0044;
        if (WorkerCpuLimit.SelectProcessors(sparse, 1) != 0x4 || WorkerCpuLimit.SelectProcessors(sparse, 2) != 0x44 ||
            WorkerCpuLimit.SelectProcessors(sparse, 3) != sparse || WorkerCpuLimit.SelectProcessors(sparse, int.MaxValue) != sparse)
            throw new Exception("Sparse affinity masks or processor counts were selected incorrectly.");
        var before = CurrentScheduling();
        int available = BatchEngine.AvailableCpuCores;
        int selected = Math.Min(available, 2);
        ulong expected = WorkerCpuLimit.SelectProcessors(before.Mask, selected);
        if (available == 0 || expected == 0) throw new Exception("Windows did not report available processors for this test.");

        Scheduling[] ReadWorkers()
        {
            var result = new List<Scheduling>();
            foreach (var path in Directory.GetFiles(directory, "affinity-*.json"))
            {
                result.Add(JsonSerializer.Deserialize<Scheduling>(File.ReadAllText(path))!);
                File.Delete(path);
            }
            return result.ToArray();
        }

        void ExpectWorkers(int count, ProcessPriorityClass? priority = null, ulong? mask = null)
        {
            var started = ReadWorkers();
            if (started.Length != count || started.Any(x => x.Mask != (mask ?? expected) || priority.HasValue && x.Priority != priority))
                throw new Exception($"Unexpected affinity or priority at worker startup: {string.Join(", ", started.AsEnumerable())}");
        }

        int[] ReadCodecThreads(IReadOnlyList<string> sources) => sources.Select(source =>
        {
            var name = Path.GetFileNameWithoutExtension(source);
            var path = Path.Combine(directory, $"threads-{name}.txt");
            int threads = int.Parse(File.ReadAllText(path));
            File.Delete(path);
            return threads;
        }).ToArray();

        Task<int> Request(WorkerClient client, string source = "healthy") => client.RequestAsync("inspect", source, new(), null, false,
            (json, _) => json.GetProperty("value").GetInt32(), default);

        if (ReadWorkers().Any(x => x.Mask != before.Mask)) throw new Exception("The disabled limit changed worker affinity.");
        using (var oversized = WorkerCpuLimit.Create(int.MaxValue))
            if (oversized!.CpuCount != available) throw new Exception("An oversized limit did not clamp to the number of allowed processors.");
        try { using var invalid = WorkerCpuLimit.Create(0); throw new Exception("A zero CPU limit was accepted."); }
        catch (ArgumentOutOfRangeException) { }

        using (var limit = WorkerCpuLimit.Create(selected))
        {
            await using var foreground = new WorkerClient(false, cpuLimit: limit);
            await using var background = new WorkerClient(true, cpuLimit: limit);
            await Task.WhenAll(Request(foreground), Request(background));
            var started = ReadWorkers();
            if (started.Length != 2 || started.Any(x => x.Mask != expected) ||
                !started.Select(x => x.Priority).Contains(ProcessPriorityClass.BelowNormal))
                throw new Exception("Concurrent workers did not share the same CPU cap with Background mode.");
            File.Delete(Path.Combine(directory, "restarted"));
            await Request(foreground, "fails-once");
            ExpectWorkers(1);
        }

        var settings = new BatchSettings
        {
            Sources = Enumerable.Range(1, 4).Select(i => Path.Combine(directory, $"photo-{i}.jpg")).ToArray(),
            OutputFolder = Path.Combine(directory, "output"), MaxCpuCores = selected, PreventSleep = false
        };
        foreach (var file in settings.Sources) File.WriteAllBytes(file, [0xff, 0xd8, 0xff, 0xd9]);
        var engine = new BatchEngine(Path.Combine(directory, "recovery"));
        var profile = new ProcessingProfile();
        var samplePlan = await engine.ScanForSampleAsync(settings with { OutputFolder = null, Background = true }, profile, null, default);
        ExpectWorkers(1, ProcessPriorityClass.BelowNormal);
        using (var sample = await engine.SampleAsync(samplePlan, [], null, default))
            if (sample.Items.Count != settings.Sources.Count) throw new Exception("The capped Quick Sample did not process every image.");
        ExpectWorkers(1, ProcessPriorityClass.BelowNormal);
        if (ReadCodecThreads(settings.Sources).Any(threads => threads != 1))
            throw new Exception("Background sampling requested more than one codec thread.");

        var foregroundSamplePlan = await engine.ScanForSampleAsync(settings with { OutputFolder = null }, profile, null, default);
        ExpectWorkers(1);
        var firstPhoto = settings.Sources.Take(1).ToArray();
        var progress = new ProgressRecorder();
        using (var sample = await engine.SampleAsync(foregroundSamplePlan, firstPhoto, progress, default))
            if (sample.Items.Count != 1) throw new Exception("Foreground Quick Sample did not process the selected image.");
        BatchProgress[] expectedProgress = [new("Sampling", 0, 1, firstPhoto[0]), new("Sampling", 1, 1, "")];
        if (!progress.Updates.SequenceEqual(expectedProgress)) throw new Exception("Quick Sample progress did not work with a worker lacking phase messages.");
        ExpectWorkers(1);
        if (ReadCodecThreads(firstPhoto)[0] != selected)
            throw new Exception("Foreground Quick Sample did not use the available capped codec threads.");

        var plan = await engine.ScanAsync(settings, profile, null, default);
        ExpectWorkers(1);
        long memoryBudget = WorkerMemoryBudget.Get(background: false);
        int workerCount = selected == 2 && memoryBudget >= (512L << 20) ? 2 : 1;
        // With two lanes, the third image has to start before the first one can finish.
        if (workerCount == 2) File.WriteAllText(Path.Combine(directory, "hold-until-third"), "");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var report = await engine.RunAsync(plan, true, null, deadline.Token);
        if (report.Rows.Count(r => r.Outcome == "Published") != settings.Sources.Count)
            throw new Exception("The capped conversion stalled or did not publish every image.");
        ExpectWorkers(workerCount);
        var threads = ReadCodecThreads(settings.Sources);
        if (threads.Any(count => count < 1 || count > selected) || workerCount == 2 && (threads[0] != 1 || threads[1] != 1))
            throw new Exception("Concurrent workers exceeded the shared codec thread budget.");
        if (!report.Rows.Select(row => row.Path).SequenceEqual(settings.Sources))
            throw new Exception("The rolling scheduler changed the report order.");
        if (workerCount == 2 && memoryBudget >= (2L << 30))
        {
            var largeJpegs = settings with
            {
                Sources = Enumerable.Range(1, 3).Select(i => Path.Combine(directory, $"large-photo-{i}.jpg")).ToArray(),
                OutputFolder = Path.Combine(directory, "large-output")
            };
            foreach (var path in largeJpegs.Sources)
            {
                using var file = File.Create(path);
                file.Write([0xff, 0xd8, 0xff, 0xd9]);
                file.SetLength(9L << 20);
            }
            var largePlan = await engine.ScanAsync(largeJpegs, Presets.All[2], null, default);
            ExpectWorkers(1);
            using var largeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var largeReport = await engine.RunAsync(largePlan, true, null, largeDeadline.Token);
            if (largeReport.Canceled || largeReport.Rows.Count != largeJpegs.Sources.Count)
                throw new Exception("The 26 MP JPEG resize budget stalled concurrent work.");
            ExpectWorkers(2);
            if (ReadCodecThreads(largeJpegs.Sources).Any(count => count != 1))
                throw new Exception("A JPEG-only resize requested more than one codec thread.");
        }
        if (CurrentScheduling() != before || await Request(unrestricted) != 42)
            throw new Exception("The CPU cap changed the scheduler settings of the parent process or an unrelated worker.");
        Console.WriteLine($"Worker CPU affinity passed for Scan, Quick Sample, Run and retry, with {selected} of {available} logical processors.");
    }
}
