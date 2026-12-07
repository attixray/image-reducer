using ImageReducer.Batch;

if (WorkerFaults.IsChild) { await WorkerFaults.Simulate(); return; }
var p = new ProcessingProfile { WidthLimit = 1920, HeightLimit = 1920, MegapixelLimit = null };
var image = new ImageInspection { Format = "jpeg", Width = 4000, Height = 3000 };
const long mb = 1_000_000;
Candidate Make(string kind, long bytes, string format = "jxl", bool loss = false) => new()
{
    Path = kind + "." + format, Format = format, Width = kind == "resized" ? 1920 : image.Width,
    Height = kind == "resized" ? 1440 : image.Height, Kind = kind, Verified = true, Bytes = bytes, MetadataLoss = loss,
    SecondarySafe = kind is "original" or "reversible"
};
int passed = 0;
void Expect(string label, string? expected, ImageInspection input, ProcessingProfile profile, params Candidate[] all)
{
    var result = Decisions.Select(input, mb, profile, "inplace", all);
    if (result.Winner?.Kind != expected) throw new Exception($"{label}: expected {expected ?? "skip"}, got {result.Winner?.Kind} ({result.Reason})");
    passed++;
}
var legacySavings = System.Text.Json.JsonSerializer.Deserialize<ProcessingProfile>("""{"OriginalSavings":15,"FullSavings":null}""")!;
if (legacySavings.EffectiveOriginalSavings != 15 || legacySavings.EffectiveFullSavings is not null)
    throw new Exception("Legacy profiles must keep their saved savings settings.");
if (legacySavings.EffectiveMinimumPixelReduction is not null || legacySavings.MinimumPixelReduction != 20)
    throw new Exception("Older profiles should start with the pixel threshold unchecked at 20%.");
var original = Make("original", mb, "jpeg");
Expect("10 percent equality", "resized", image, p, original, Make("resized", 900_000));
Expect("one byte over threshold", "original", image, p, original, Make("resized", 900_001));
Expect("smallest lossless", "reversible", image, p, original, Make("reversible", 780_000), Make("resized", 850_000));
Expect("secondary threshold", "reversible", image, p, original, Make("reversible", 820_000), Make("resized", 780_000));
Expect("disabled secondary threshold", "resized", image, p with { FullSavings = null }, original, Make("reversible", 820_000), Make("resized", 780_000));
Expect("disabled secondary threshold uses source alone", "resized", image, p with { FullSavings = null }, original, Make("reversible", 780_000), Make("resized", 850_000));
Expect("unchecked full-resolution goal ignores its stored setting", "resized", image, p with { FullSavingsEnabled = false },
    original, Make("reversible", 780_000), Make("resized", 850_000));
var noSavingsGoals = p with { OriginalSavingsEnabled = false, FullSavingsEnabled = false };
Expect("unchecked original goal allows a smaller resize", "resized", image, noSavingsGoals, original, Make("resized", 950_000));
Expect("unchecked original goal still caps an optional resize at the original size", "original", image, noSavingsGoals,
    original, Make("resized", 1_000_001));
Expect("enforce stricter of two thresholds", "original", image, p with { OriginalSavings = 5, FullSavings = 15 }, original, Make("resized", 880_000));
Expect("prefer JXL", "original", image, p with { Resolution = "keep" }, original, Make("pixelLossless", 1_100_000));
Expect("force JXL", "pixelLossless", image, p with { Resolution = "keep", ForceFormat = true }, original, Make("pixelLossless", 1_100_000));
Expect("mandatory size allows growth", "resized", image, p with { RequireLimits = true }, original, Make("resized", 1_100_000));
Expect("padded JPEG can be reconstructed exactly", "reversible", image with { JpegReversibleOnly = true }, p,
    original, Make("resized", 100), Make("reversible", 850_000));
Expect("padded JPEG with a mandatory resize is skipped", null, image with { JpegReversibleOnly = true },
    p with { RequireLimits = true }, original, Make("resized", 100));
Expect("animated hard limit", null, image with { Animated = true }, p with { RequireLimits = true }, original, Make("resized", 50_000));
Expect("animated optional", "original", image with { Animated = true }, p, original, Make("resized", 50_000));
Expect("reconsider verified full candidate", "reversible", image, p, original, Make("resized", 100_000, loss: true), Make("reversible", 800_000));
Expect("metadata + hard limit", null, image, p with { RequireLimits = true }, original, Make("resized", 100_000, loss: true), Make("reversible", 800_000));
Expect("warn permits replacement", "resized", image, p with { MetadataLoss = "warn" }, original, Make("resized", 100_000, loss: true));
Expect("motion photo default", "original", image with { Motion = true }, p, original, Make("reversible", 600_000));
Expect("motion photo archival", "reversible", image with { Motion = true }, p with { ArchiveMotion = true }, original, Make("reversible", 600_000));
Expect("motion photo incomplete reconstruction", "original", image with { Motion = true }, p with { ArchiveMotion = true }, original, Make("reversible", 600_000) with { SecondarySafe = false });
Expect("secondary content protected", "original", image with { Secondary = true }, p, original, Make("resized", 30_000));
Expect("privacy excludes reversible bytes", null, image, p with { Privacy = "all" }, original, Make("reversible", 500_000));
Expect("privacy authorized pixels", "pixelLossless", image, p with { Privacy = "all" }, original, Make("pixelLossless", 1_100_000) with { PrivacyClear = true });
Expect("full JXL lossy off", "pixelLossless", image, p with { Resolution = "keep" }, original, Make("pixelLossless", 800_000), Make("fullLossy", 540_000));
Expect("full JXL lossy opt in", "fullLossy", image, p with { Resolution = "keep", AllowLossyFullJxl = true }, original, Make("pixelLossless", 800_000), Make("fullLossy", 540_000));
Expect("full JXL lossy misses secondary", "pixelLossless", image, p with { Resolution = "keep", AllowLossyFullJxl = true }, original, Make("pixelLossless", 800_000), Make("fullLossy", 790_000));
var fullJxl = p with { Resolution = "keep", AllowLossyFullJxl = true };
Expect("JPEG with a lossless JXL only 5 percent larger", "reversible", image, fullJxl,
    original, Make("reversible", 840_000), Make("fullLossy", 800_000));
Expect("same JPEG with the extra savings goal disabled", "fullLossy", image, fullJxl with { FullSavings = null },
    original, Make("reversible", 840_000), Make("fullLossy", 800_000));
Expect("full JPEG required", "fullLossy", image with { Format = "webp" }, p with { Resolution = "keep", OutputFormat = "jpeg", ForceFormat = true },
    Make("original", mb, "webp"), Make("fullLossy", 1_100_000, "jpeg"));
Expect("restored JPEG", "restored", image with { Format = "jxl" }, p with { OutputFormat = "jpeg", ForceFormat = true }, Make("original", mb), Make("restored", 1_100_000, "jpeg"));
Expect("force respects alpha veto from worker", null, image with { Format = "webp", Alpha = true }, p with { OutputFormat = "jpeg", ForceFormat = true }, Make("original", mb, "webp"));
Expect("corrupt candidate", "original", image, p, original, Make("resized", 100) with { Verified = false });
Expect("unknown route", "original", image, p, original, Make("unknown", 2));
Expect("tie preserves original", "original", image, p, original, Make("reversible", mb));
var png = image with { Format = "png" };
var pngPolicy = p with { Resolution = "keep", AllowLossyPngJxl = true };
var pngOriginal = Make("original", mb, "png");
var pngLossless = Make("pixelLossless", 800_000);
var pngLossy = Make("fullLossy", 239_999);
Expect("PNG lossy strictly below 30 percent", "fullLossy", png, pngPolicy, pngOriginal, pngLossless, pngLossy);
Expect("PNG lossy exactly 30 percent", "pixelLossless", png, pngPolicy, pngOriginal, pngLossless, pngLossy with { Bytes = 240_000 });
Expect("PNG retains a smaller original on rejected lossy output", "original", png, pngPolicy,
    pngOriginal, pngLossless with { Bytes = 1_100_000 }, pngLossy with { Bytes = 400_000 });
Expect("PNG lossy requires a verified lossless alternative", "original", png, pngPolicy,
    pngOriginal, pngLossless with { Verified = false }, pngLossy);
Expect("PNG lossy opt-in is separate from JPEG XL at full resolution", "pixelLossless", png,
    fullJxl, pngOriginal, pngLossless, pngLossy);
Expect("protected PNG cannot resize or encode lossily", "pixelLossless", png with { PngLosslessOnly = true },
    p with { AllowLossyPngJxl = true }, pngOriginal, pngLossless, pngLossy, Make("resized", 20_000));
Expect("animation retains PNG", "original", png with { Animated = true }, pngPolicy, pngOriginal, pngLossless, pngLossy);
Expect("forcing JXL still needs the PNG lossy threshold", "pixelLossless", png, pngPolicy with { ForceFormat = true },
    pngOriginal, pngLossless with { Bytes = 1_100_000 }, pngLossy with { Bytes = 400_000 });
if (Decisions.Target(image, p) != (1920, 1440)) throw new Exception("Bounding box dimensions.");
if (Decisions.Target(image with { Width = 1, Height = 100_000 }, p) != (1, 1920)) throw new Exception("Extreme aspect ratio.");
var strip = image with { Width = 100, Height = 1 };
var pixelThreshold = p with { WidthLimit = 80, HeightLimit = null, MinimumPixelReductionEnabled = true };
if (Decisions.Target(strip, pixelThreshold) != (100, 1) ||
    Decisions.Target(strip, pixelThreshold with { WidthLimit = 79 }) != (79, 1) ||
    Decisions.Target(strip, pixelThreshold with { RequireLimits = true }) != (80, 1))
    throw new Exception("The pixel count threshold must be strict and yield to mandatory limits.");
var stripOriginal = Decisions.Original("strip.jpg", mb, strip);
var stripResize = Make("resized", 100_000) with { Width = 80, Height = 1 };
Expect("reject a resize exactly at a 20 percent pixel reduction", "original", strip, pixelThreshold, stripOriginal, stripResize);
Expect("required limits override an equal pixel reduction", "resized", strip,
    pixelThreshold with { RequireLimits = true }, stripOriginal, stripResize);
Console.WriteLine($"{passed + 3} decision and dimension checks passed.");
if (args.Length != 0 && args[0] == "--worker")
    await Integration.RunAsync(args.Contains("--cpu-limit") ? 2 : null, args.Contains("--exercise-recycle-bin"));
if (args.Length != 0 && args[0] == "--large") await Integration.ScanLargeAsync();
if (args.Length != 0 && args[0] == "--faults") await WorkerFaults.Verify();
if (args.Length == 3 && args[0] == "--heif") await HeifIntegration.RunAsync(args[1], args[2]);
