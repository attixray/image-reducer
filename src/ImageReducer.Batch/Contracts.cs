using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using ImageReducer.Batch.Files;

namespace ImageReducer.Batch;

public sealed record ProcessingProfile
{
    public string Name { get; init; } = "Photo Library Optimization";
    public string Resolution { get; init; } = "resize";
    public string OutputFormat { get; init; } = "jxl";
    public bool ForceFormat { get; init; }
    public int? WidthLimit { get; init; } = 1920;
    public int? HeightLimit { get; init; } = 1920;
    public double? MegapixelLimit { get; init; } = 2;
    public bool RequireLimits { get; init; }
    public bool MinimumPixelReductionEnabled { get; init; }
    public int MinimumPixelReduction { get; init; } = 20;
    public bool AllowLossyFullJxl { get; init; }
    public bool AllowLossyPngJxl { get; init; }
    public int PngLossyJxlPercent { get; init; } = 30;
    public int JxlQuality { get; init; } = 90;
    public int JxlEffort { get; init; } = 7;
    public int JpegQuality { get; init; } = 92;
    public int WebpQuality { get; init; } = 90;
    public bool Progressive { get; init; }
    public bool OptimizeHuffman { get; init; } = true;
    public string Subsampling { get; init; } = "444";
    public string Filter { get; init; } = "lanczos3";
    public bool PreserveMetadata { get; init; } = true;
    public string Coverage { get; init; } = "strict";
    public string MetadataLoss { get; init; } = "protect";
    public string Privacy { get; init; } = "none";
    public bool PreserveThumbnail { get; init; } = true;
    public bool FullVerification { get; init; } = true;
    public bool ArchiveMotion { get; init; }
    public bool PreserveFileTimes { get; init; } = true;
    public bool PreserveFolderTimes { get; init; } = true;
    public double OriginalSavings { get; init; } = 10;
    public bool OriginalSavingsEnabled { get; init; } = true;
    public double? FullSavings { get; init; } = 10;
    public bool FullSavingsEnabled { get; init; } = true;
    public bool FastSavingsEstimate { get; init; }
    public double SavingsEstimateMargin { get; init; } = 15;
    public bool TransferOtherImages { get; init; } = true;
    public bool TransferOtherFiles { get; init; }

    public bool CanEncodeLossyFullResolutionJxl(string sourceFormat) =>
        sourceFormat != "png" && Resolution == "keep" && JxlQuality < 100 &&
        (OutputFormat == "jxl" || (OutputFormat == "original" && sourceFormat == "jxl"));

    internal bool CanCompareLossyPng(ImageInspection source) => source.Format == "png" &&
        AllowLossyPngJxl && OutputFormat == "jxl" && JxlQuality < 100 && !source.PngLosslessOnly &&
        !source.Animated && !source.Secondary && !source.Hdr &&
        (!RequireLimits || Decisions.Fits(source.Width, source.Height, this));

    public bool CanEstimateResizeSavings(string sourceFormat) => FastSavingsEstimate && Resolution == "resize" &&
        !RequireLimits && JxlEffort >= 6 && (OutputFormat == "jxl" || OutputFormat == "original" && sourceFormat == "jxl");

    internal void Validate()
    {
        if (Resolution is not ("keep" or "resize") || OutputFormat is not ("original" or "jpeg" or "jxl")
            || Coverage is not ("strict" or "standard") || MetadataLoss is not ("protect" or "warn" or "log")
            || Privacy is not ("none" or "gps" or "all") || Filter is not ("lanczos3" or "bilinear" or "box")
            || Subsampling is not ("420" or "444"))
            throw new ArgumentException("The profile contains an unknown processing option.");
        if (Resolution == "resize" && WidthLimit is null && HeightLimit is null && MegapixelLimit is null)
            throw new ArgumentException("Choose a bounding box or a megapixel limit.");
        if (WidthLimit is <= 0 || HeightLimit is <= 0 || MegapixelLimit is <= 0 || (MegapixelLimit.HasValue && !double.IsFinite(MegapixelLimit.Value)))
            throw new ArgumentException("Resize limits must be positive.");
        if (JxlQuality is < 0 or > 100 || JpegQuality is < 0 or > 100 || WebpQuality is < 0 or > 100 || JxlEffort is < 1 or > 9)
            throw new ArgumentException("Quality must be between 0 and 100 and effort between 1 and 9.");
        if (!ValidSavings(OriginalSavings) || (FullSavings.HasValue && !ValidSavings(FullSavings.Value)) || !ValidSavings(SavingsEstimateMargin))
            throw new ArgumentException("Savings must be a percentage from 0 to 100.");
        if (MinimumPixelReduction is < 0 or > 100)
            throw new ArgumentException("The pixel count reduction must be a percentage from 0 to 100.");
        if (PngLossyJxlPercent is < 1 or > 100)
            throw new ArgumentException("The PNG lossy output size threshold must be between 1 and 100 percent.");
    }

    [JsonIgnore]
    public int? EffectiveMinimumPixelReduction => Resolution == "resize" && !RequireLimits && MinimumPixelReductionEnabled
        ? MinimumPixelReduction : null;

    internal double EffectiveOriginalSavings => OriginalSavingsEnabled ? OriginalSavings : 0;
    internal double? EffectiveFullSavings => FullSavingsEnabled ? FullSavings : null;

    private static bool ValidSavings(double value) => double.IsFinite(value) && value >= 0 && value <= 100;
}

public static class Presets
{
    public static IReadOnlyList<ProcessingProfile> All { get; } = CreatePresets();

    private static IReadOnlyList<ProcessingProfile> CreatePresets()
    {
        var strict = new ProcessingProfile
        {
            Name = "Reduced JXL (3840 / 12MP / strict)", WidthLimit = 3840, HeightLimit = 3840, MegapixelLimit = 12,
            MetadataLoss = "warn", OriginalSavings = 20
        };
        var standard = strict with
        {
            Name = "Reduced JXL (3840 / 12MP / not strict)", AllowLossyFullJxl = true,
            Coverage = "standard", MetadataLoss = "log", PreserveThumbnail = false, FullVerification = false
        };
        return Array.AsReadOnly(new[]
        {
            new ProcessingProfile { AllowLossyPngJxl = true },
            new ProcessingProfile { Name = "Lossless JXL Archive", Resolution = "keep", JxlQuality = 100, ArchiveMotion = true },
            new ProcessingProfile { Name = "Web Sharing", OutputFormat = "jpeg", ForceFormat = true, Privacy = "all",
                PreserveMetadata = false, PreserveThumbnail = false, RequireLimits = true, TransferOtherImages = false },
            standard with { Name = "Reduced JXL (1920 / 3MP / not strict)", WidthLimit = 1920, HeightLimit = 1920, MegapixelLimit = 3 },
            standard,
            strict,
            standard with { Name = "Reduced JXL (2880 / 6.3MP / not strict)", WidthLimit = 2880, HeightLimit = 2880, MegapixelLimit = 6.3 }
        });
    }
}

public sealed record BatchSettings
{
    public required IReadOnlyList<string> Sources { get; init; }
    public IReadOnlyList<string> ExcludedPaths { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string>? IncludedPaths { get; init; }
    public string Mode { get; init; } = "copy";
    public string? OutputFolder { get; init; }
    public bool Recursive { get; init; } = true;
    public bool RecycleOtherFiles { get; init; }
    public bool PermanentDelete { get; init; }
    public bool RemoveEmptyFolders { get; init; }
    public bool FixMismatchedExtensions { get; init; }
    public bool Background { get; init; }
    public int? MaxCpuCores { get; init; }
    public bool PreventSleep { get; init; } = true;
}

public sealed record PlanRow(string Path, string RelativePath, string Kind, string Action, string Reason, long Bytes, int Width = 0, int Height = 0)
{
    public string? ProposedOutput { get; internal init; }
    public int PlannedWidth { get; internal init; }
    public int PlannedHeight { get; internal init; }
    public string? CorrectedOutput { get; internal init; }
    internal string? OriginalName { get; init; }
    internal string? ConvertedName { get; init; }
}
public sealed record BatchProgress(string Stage, int Done, int Total, string Path)
{
    public BatchSizeStatistics? Sizes { get; init; }
    public string? OriginalPreview { get; init; }
    public long? TotalInputBytes { get; init; }
    public bool ScanInProgress { get; init; }
    public int Skipped { get; init; }
    public BatchFileActivity? FileActivity { get; init; }
}
public sealed record BatchSizeStatistics(long ProcessedInputBytes, long OutputBytes, double? AverageRelativeOutputSize);
public sealed record BatchFileActivity(PlanRow Plan, string State, string? Reason = null)
{
    public long? OutputBytes { get; init; }
    public string? ReplacementPath { get; init; }
}
public sealed record PlanRiskGroup(string Title, IReadOnlyList<PlanRow> Rows);

public sealed class BatchRunControl
{
    private TaskCompletionSource? _resume;
    private int _fullVerificationOverride = -1;

    // Null uses the reviewed profile's setting.
    public bool? FullVerificationOverride
    {
        get => Volatile.Read(ref _fullVerificationOverride) switch { 0 => false, 1 => true, _ => null };
        set => Volatile.Write(ref _fullVerificationOverride, value switch { false => 0, true => 1, _ => -1 });
    }

    public bool IsPaused => ResumeSignal is not null;
    internal Task? ResumeSignal => Volatile.Read(ref _resume)?.Task;

    public void Pause() => Interlocked.CompareExchange(ref _resume, new(TaskCreationOptions.RunContinuationsAsynchronously), null);

    public void Resume() => Interlocked.Exchange(ref _resume, null)?.SetResult();
}

public sealed class BatchPlan
{
    public BatchSettings Settings { get; }
    public ProcessingProfile Profile { get; }
    public IReadOnlyList<PlanRow> Rows { get; }
    public long TotalInputBytes { get; }
    public IReadOnlyList<string> Risks { get; }
    public IReadOnlyList<PlanRiskGroup> RiskGroups { get; }
    internal InventorySnapshot Inventory { get; }
    internal IReadOnlyDictionary<string, ImageInspection> Images { get; }
    internal int Consumed;
    internal bool SampleOnly { get; set; }
    internal bool OwnedByReview { get; init; }
    internal string[] RetriedSources { get; init; } = [];

    internal BatchPlan(BatchSettings settings, ProcessingProfile profile, InventorySnapshot inventory,
        IReadOnlyDictionary<string, ImageInspection> images, List<PlanRow> rows, List<string> risks, bool buildRiskGroups = true)
    {
        Settings = settings; Profile = profile; Inventory = inventory; Images = images;
        Rows = rows.AsReadOnly(); Risks = risks.AsReadOnly();
        TotalInputBytes = rows.Where(row => row.Action is "Process" or "Transfer" or "Keep" or "Rename").Sum(row => row.Bytes);
        if (!buildRiskGroups)
        {
            RiskGroups = [];
            return;
        }
        var groups = new List<PlanRiskGroup>();
        void Add(string title, Func<PlanRow, bool> applies)
        {
            var items = rows.Where(applies).ToArray();
            if (items.Length != 0) groups.Add(new(title, Array.AsReadOnly(items)));
        }
        bool Resize(PlanRow row) => row.Action == "Process" && row.Width > 0 &&
            (row.Width != row.PlannedWidth || row.Height != row.PlannedHeight);
        Add("Possible resolution reduction", Resize);
        Add("Possible lossy encoding", r => MayEncodeLossy(r, profile, images));
        Add("Possible lossy full-resolution PNG", r => r.Action == "Process" && r.ConvertedName is not null &&
            images.TryGetValue(r.Path, out var png) && profile.CanCompareLossyPng(png));
        Add("Possible file extension correction", r => r.CorrectedOutput is not null);
        Add("Metadata changes or uncertain preservation", r => r.Action == "Process" &&
            (!profile.PreserveMetadata || !profile.PreserveThumbnail || profile.Privacy != "none" ||
                (images.TryGetValue(r.Path, out var image) && (image.MetadataPresent || image.HeaderLimited))));
        Add("Possible original removal", r => settings.Mode != "copy" &&
            (r.Action == "Process" || (r.Action == "Transfer" && settings.Mode == "move")));
        Add("Other files to recycle", r => r.Action == "Recycle");
        Add("Companion files", r => r.Kind == "companion");
        Add("Embedded secondary media", r => images.TryGetValue(r.Path, out var image) && (image.Motion || image.Secondary));
        RiskGroups = groups.AsReadOnly();
    }

    internal static bool MayEncodeLossy(PlanRow row, ProcessingProfile profile, IReadOnlyDictionary<string, ImageInspection> images)
    {
        if (row.Action != "Process" || !images.TryGetValue(row.Path, out var source)) return false;
        var target = profile.OutputFormat == "original" ? source.Format : profile.OutputFormat;
        bool resize = row.Width != row.PlannedWidth || row.Height != row.PlannedHeight;
        if (source.Format == "png")
            return profile.CanCompareLossyPng(source) || (target == "jxl" && resize && !source.PngLosslessOnly && profile.JxlQuality < 100);
        return (resize && (target != "jxl" || profile.JxlQuality < 100)) ||
            (profile.ForceFormat && profile.OutputFormat == "jpeg") ||
            (profile.AllowLossyFullJxl && profile.CanEncodeLossyFullResolutionJxl(source.Format));
    }
}

public sealed record ResultRow(string Path, string? Destination, string Outcome, string Reason, long SourceBytes, long OutputBytes, long RecycledBytes)
{
    public bool SourceDisposed { get; internal init; }
    public bool SourceRenamed { get; internal init; }
    public long DestinationRecycledBytes { get; internal init; }
    public long DestinationDeletedBytes { get; internal init; }
}
public sealed record VolumeResult(string Volume, long WrittenBytes, long RemovedBytes, long RecycledBytes)
{
    public long NetNow => RemovedBytes - RecycledBytes - WrittenBytes;
    public long NetAfterEmptying => RemovedBytes - WrittenBytes;
}
public sealed record BatchReport(IReadOnlyList<ResultRow> Rows, bool Canceled)
{
    public long LogicalSavings => Rows.Where(r => r.OutputBytes > 0 && r.Destination != null)
        .Sum(r => r.SourceBytes - r.OutputBytes);
    public IReadOnlyList<VolumeResult> Volumes
    {
        get
        {
            var totals = new Dictionary<string, VolumeResult>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            VolumeResult Current(string file)
            {
                string volume = System.IO.Path.GetPathRoot(file) ?? "";
                return totals.GetValueOrDefault(volume) ?? new(volume, 0, 0, 0);
            }
            foreach (var row in Rows)
            {
                if (row.SourceDisposed && !row.SourceRenamed || row.RecycledBytes != 0)
                {
                    var source = Current(row.Path);
                    totals[source.Volume] = source with { RemovedBytes = source.RemovedBytes + row.SourceBytes,
                        RecycledBytes = source.RecycledBytes + row.RecycledBytes };
                }
                if (row.Destination != null && row.OutputBytes > 0)
                {
                    var dest = Current(row.Destination);
                    totals[dest.Volume] = dest with { WrittenBytes = dest.WrittenBytes + (row.SourceRenamed ? 0 : row.OutputBytes),
                        RemovedBytes = dest.RemovedBytes + row.DestinationRecycledBytes + row.DestinationDeletedBytes,
                        RecycledBytes = dest.RecycledBytes + row.DestinationRecycledBytes };
                }
            }
            return totals.Values.ToArray();
        }
    }
    public void ExportCsv(string path)
    {
        using var writer = new StreamWriter(path, false, new UTF8Encoding(true));
        writer.WriteLine("Source,Destination,Outcome,Reason,Source bytes,Output bytes,Recycled bytes,Replaced destination recycled bytes,Replaced destination permanently deleted bytes");
        foreach (var row in Rows)
        {
            writer.WriteLine(string.Join(",", Csv(row.Path), Csv(row.Destination), Csv(row.Outcome), Csv(row.Reason),
                row.SourceBytes.ToString(CultureInfo.InvariantCulture), row.OutputBytes.ToString(CultureInfo.InvariantCulture),
                row.RecycledBytes.ToString(CultureInfo.InvariantCulture), row.DestinationRecycledBytes.ToString(CultureInfo.InvariantCulture),
                row.DestinationDeletedBytes.ToString(CultureInfo.InvariantCulture)));
        }
    }

    private static string Csv(string? value)
    {
        string text = value ?? "";
        if (text.Length > 0 && "=+-@\t\r\n".Contains(text[0])) text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}

public sealed record SampleItem(string Path, string? SourcePreview, string? OutputPreview, long SourceBytes,
    long OutputBytes, string Decision, string? AlternativePreview, long? AlternativeBytes)
{
    public SampleImageInfo? SourceImage { get; internal init; }
    public SampleImageInfo? OutputImage { get; internal init; }
    public SampleImageInfo? AlternativeImage { get; internal init; }
    public bool OutputIsLossless { get; internal init; }
    public bool AlternativeIsLossless { get; internal init; }
}

public sealed record SampleImageInfo(string Format, int Width, int Height);

public sealed class SampleSet : IDisposable
{
    private readonly TemporaryDirectory _owned;
    public IReadOnlyList<SampleItem> Items { get; }
    internal SampleSet(TemporaryDirectory owned, List<SampleItem> items) { _owned = owned; Items = items.AsReadOnly(); }
    public void Dispose() => _owned.Dispose();
}
